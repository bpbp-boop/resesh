using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Resesh.Terminal.Native;

/// <summary>
/// Per-frame renderer timings for benchmarks. Off unless the <c>RESESH_FRAME_STATS</c>
/// environment variable names a folder; then the process writes <c>frames-&lt;pid&gt;.csv</c>
/// (CPU side, one row per drawn frame) and <c>gpu-&lt;pid&gt;.csv</c> (GPU time from timestamp
/// queries, read back a few frames later) there. <c>tools/terminal-bench/framestats.py</c>
/// summarizes them. When off, every hook is a single static bool check.
/// </summary>
internal static partial class FrameStats
{
    public static readonly bool Enabled;

    private const string FrameHeader =
        "surface,frame,t_ms,interval_ms,cols,rows,rows_drawn,full,buf_w,buf_h," +
        "read_us,prep_us,record_us,enddraw_us,copy_us,present_us,total_us,parsed_bytes,parse_us," +
        "annotations_us,keyframe_us,gc_pause_us,gc0,gc1,gc2,alloc_kb";

    private static readonly object Gate = new();
    private static readonly StringBuilder Frames = new();
    private static readonly StringBuilder Gpu = new();
    private static readonly StringBuilder Ui = new();
    private static readonly StringBuilder Input = new();
    private static string? s_uiPath;
    private static string? s_inputPath;
    private static readonly long Start = Stopwatch.GetTimestamp();
    private static string? s_framesPath;
    private static string? s_gpuPath;
    private static Timer? s_flushTimer;
    private static int s_nextSurface;

    static FrameStats()
    {
        var dir = Environment.GetEnvironmentVariable("RESESH_FRAME_STATS");
        if (string.IsNullOrWhiteSpace(dir))
            return;
        try
        {
            Directory.CreateDirectory(dir);
            var pid = Environment.ProcessId;
            s_framesPath = Path.Combine(dir, $"frames-{pid}.csv");
            s_gpuPath = Path.Combine(dir, $"gpu-{pid}.csv");
            File.WriteAllText(s_framesPath, FrameHeader + "\n");
            File.WriteAllText(s_gpuPath, "surface,frame,gpu_us\n");
            s_uiPath = Path.Combine(dir, $"ui-{pid}.csv");
            File.WriteAllText(s_uiPath, "t_ms,lag_us\n");
            s_inputPath = Path.Combine(dir, $"input-{pid}.csv");
            File.WriteAllText(s_inputPath, "surface,frame,t_ms,latency_us\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        Enabled = true;
        // Benchmarks stop the app by killing it, so flush often rather than only at exit.
        s_flushTimer = new Timer(_ => Flush(), null, 250, 250);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            s_flushTimer?.Dispose();
            Flush();
        };
    }

    /// <summary>A line of run context (adapter, display) in <c>info-&lt;pid&gt;.txt</c>.</summary>
    public static void Info(string line)
    {
        if (!Enabled)
            return;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(s_framesPath)!, $"info-{Environment.ProcessId}.txt"), line + "\n");
        }
        catch (IOException)
        {
        }
    }

    public static int NextSurfaceId() => Interlocked.Increment(ref s_nextSurface);

    public static long Now() => Stopwatch.GetTimestamp();

    public static double Microseconds(long from, long to) => (to - from) * 1_000_000.0 / Stopwatch.Frequency;

    private static TimeSpan s_lastPause;
    private static int s_lastGen0, s_lastGen1, s_lastGen2;
    private static long s_lastAllocated;

    /// <summary>Process-wide GC activity since the previous frame of any surface.</summary>
    private static (double PauseUs, int Gen0, int Gen1, int Gen2, long AllocatedKb) GcSincePrevious()
    {
        var pause = GC.GetTotalPauseDuration();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        var allocated = GC.GetTotalAllocatedBytes(false);
        var result = ((pause - s_lastPause).TotalMicroseconds, gen0 - s_lastGen0, gen1 - s_lastGen1, gen2 - s_lastGen2,
            (allocated - s_lastAllocated) / 1024);
        (s_lastPause, s_lastGen0, s_lastGen1, s_lastGen2, s_lastAllocated) = (pause, gen0, gen1, gen2, allocated);
        return result;
    }

    public static void Frame(in FrameRecord r)
    {
        // Render threads of several surfaces report concurrently.
        (double PauseUs, int Gen0, int Gen1, int Gen2, long AllocatedKb) gc;
        lock (Gate)
            gc = GcSincePrevious();
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{r.Surface},{r.Frame},{Microseconds(Start, r.Started) / 1000:F3},{r.IntervalMs:F3},{r.Columns},{r.Rows},{r.RowsDrawn},{(r.Full ? 1 : 0)},{r.BufferWidth},{r.BufferHeight}," +
            $"{r.ReadUs:F1},{r.PrepUs:F1},{r.RecordUs:F1},{r.EndDrawUs:F1},{r.CopyUs:F1},{r.PresentUs:F1},{r.TotalUs:F1},{r.ParsedBytes},{r.ParseUs:F1}," +
            $"{r.AnnotationsUs:F1},{r.KeyframeUs:F1},{gc.PauseUs:F1},{gc.Gen0},{gc.Gen1},{gc.Gen2},{gc.AllocatedKb}\n");
        lock (Gate)
            Frames.Append(line);
    }

    public static void GpuTime(int surface, long frame, double microseconds)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"{surface},{frame},{microseconds:F1}\n");
        lock (Gate)
            Gpu.Append(line);
    }

    /// <summary>Keystroke-to-present latency from user input dispatch to the first frame
    /// that drew subsequent parsed output.</summary>
    public static void InputLatency(int surface, long frame, long inputTicks, long presentTicks)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{surface},{frame},{Microseconds(Start, inputTicks) / 1000:F3},{Microseconds(inputTicks, presentTicks):F1}\n");
        lock (Gate)
            Input.Append(line);
    }

    private static void Flush()
    {
        string frames, gpu, ui, input;
        lock (Gate)
        {
            if (Frames.Length == 0 && Gpu.Length == 0 && Ui.Length == 0 && Input.Length == 0)
                return;
            frames = Frames.ToString();
            gpu = Gpu.ToString();
            ui = Ui.ToString();
            input = Input.ToString();
            Frames.Clear();
            Gpu.Clear();
            Ui.Clear();
            Input.Clear();
        }
        try
        {
            if (frames.Length > 0) File.AppendAllText(s_framesPath!, frames);
            if (gpu.Length > 0) File.AppendAllText(s_gpuPath!, gpu);
            if (ui.Length > 0) File.AppendAllText(s_uiPath!, ui);
            if (input.Length > 0) File.AppendAllText(s_inputPath!, input);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>One drawn frame. Times are microseconds of UI-thread wall time unless named
/// otherwise; parse figures cover the output parsed since the surface's previous frame.</summary>
internal struct FrameRecord
{
    public int Surface { get; set; }
    public long Frame { get; set; }
    public long Started { get; set; }
    public double IntervalMs { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }
    public int RowsDrawn { get; set; }
    public bool Full { get; set; }
    public int BufferWidth { get; set; }
    public int BufferHeight { get; set; }
    public double ReadUs { get; set; }
    public double PrepUs { get; set; }
    public double RecordUs { get; set; }
    public double EndDrawUs { get; set; }
    public double CopyUs { get; set; }
    public double PresentUs { get; set; }
    public double TotalUs { get; set; }
    public long ParsedBytes { get; set; }
    public double ParseUs { get; set; }
    public double AnnotationsUs { get; set; }
    public double KeyframeUs { get; set; }
}
