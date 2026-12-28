using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace Resesh.App;

/// <summary>
/// Opt-in startup phase timings for <c>tools/terminal-bench/app/launchbench.py</c>.
/// Off unless <c>RESESH_LAUNCH_STATS</c> names an output JSON file; when off, every
/// hook is a single static bool check. Set <c>RESESH_EXIT_AFTER_FIRST_FRAME=1</c> to
/// exit cleanly right after the <c>interactive</c> mark is flushed.
/// </summary>
internal static class LaunchStats
{
    private static readonly string? OutputPath = NormalizePath(Environment.GetEnvironmentVariable("RESESH_LAUNCH_STATS"));
    public static readonly bool Enabled = OutputPath is not null;
    private static readonly bool ExitAfterFirstFrame =
        Enabled && string.Equals(Environment.GetEnvironmentVariable("RESESH_EXIT_AFTER_FIRST_FRAME"), "1", StringComparison.Ordinal);

    private static readonly object Gate = new();
    private static readonly List<(string Name, double Ms)> Marks = new(8);
    private static long s_mainTicks;
    private static long s_mainEpochMs;
    private static int s_armed;

    private static string? NormalizePath(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static void MarkMain()
    {
        if (!Enabled) return;
        s_mainTicks = Stopwatch.GetTimestamp();
        s_mainEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public static void Mark(string name)
    {
        if (!Enabled) return;
        var ms = (Stopwatch.GetTimestamp() - s_mainTicks) * 1000.0 / Stopwatch.Frequency;
        lock (Gate)
            Marks.Add((name, ms));
    }

    public static void ArmFirstFrame(DispatcherQueue queue)
    {
        if (!Enabled || Interlocked.Exchange(ref s_armed, 1) == 1)
            return;

        EventHandler<object>? onRendering = null;
        onRendering = (_, _) =>
        {
            CompositionTarget.Rendering -= onRendering;
            Mark("first_frame");
            queue.TryPost(DispatcherQueuePriority.Low, () =>
            {
                Mark("interactive");
                Flush();
                if (ExitAfterFirstFrame)
                    Environment.Exit(0);
            });
        };
        CompositionTarget.Rendering += onRendering;
    }

    private static void Flush()
    {
        if (OutputPath is null) return;
        try
        {
            var dir = Path.GetDirectoryName(OutputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            using var stream = File.Create(OutputPath);
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteNumber("main_epoch_ms", s_mainEpochMs);
            lock (Gate)
            {
                foreach (var (name, ms) in Marks)
                    writer.WriteNumber(name, Math.Round(ms, 2));
            }
            writer.WriteEndObject();
            writer.Flush();
        }
        catch
        {
            // Benchmark output must never affect the app.
        }
    }
}
