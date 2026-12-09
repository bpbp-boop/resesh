using System.Text;

namespace Resesh.App;

/// <summary>
/// Bounded in-memory diagnostic ring buffer plus opt-in rotating trace.log file writer.
/// Enabled automatically in Debug builds, or in Release builds when launched with --trace
/// or RESESH_TRACE=1. Never logs terminal payloads in Release.
/// </summary>
internal static class AppTrace
{
    public const string FileName = "trace.log";
    public const string RotatedFileName = "trace.log.1";
    public const long DefaultMaxBytes = 2 * 1024 * 1024;
    private const int RingCapacity = 64;

    private static readonly object Gate = new();
    private static readonly Queue<string> Ring = new(RingCapacity);
    private static string? s_directory;
    private static long s_maxBytes = DefaultMaxBytes;
    private static bool s_fileEnabled;

    public static bool FileLoggingEnabled => Volatile.Read(ref s_fileEnabled);

    public static void Configure(string directory, bool fileLoggingEnabled, long maxBytes = DefaultMaxBytes)
    {
        lock (Gate)
        {
            s_directory = directory;
            s_maxBytes = maxBytes;
            Volatile.Write(ref s_fileEnabled, fileLoggingEnabled);
        }
    }

    public static void Write(string message)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}";
        string? directory;
        long maxBytes;
        bool writeToFile;
        lock (Gate)
        {
            if (Ring.Count >= RingCapacity)
                Ring.Dequeue();
            Ring.Enqueue(line);
            directory = s_directory;
            maxBytes = s_maxBytes;
            writeToFile = s_fileEnabled;
        }

        if (!writeToFile || string.IsNullOrEmpty(directory))
            return;

        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, FileName);
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            lock (Gate)
            {
                if (maxBytes > 0 && File.Exists(path) && new FileInfo(path).Length >= maxBytes)
                {
                    var rotated = Path.Combine(directory, RotatedFileName);
                    File.Move(path, rotated, overwrite: true);
                }
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                stream.Write(bytes);
            }
        }
        catch
        {
            // Tracing must never affect the app.
        }
    }

    public static IReadOnlyList<string> RecentEntries()
    {
        lock (Gate)
            return [.. Ring];
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Ring.Clear();
            s_directory = null;
            s_maxBytes = DefaultMaxBytes;
            Volatile.Write(ref s_fileEnabled, false);
        }
    }
}
