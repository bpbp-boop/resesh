using System.Text;

namespace Resesh.App;

/// <summary>Appends structured entries to crash.log and rotates the log once it reaches its cap.</summary>
internal static class CrashLog
{
    public const string FileName = "crash.log";
    public const string RotatedFileName = "crash.log.1";
    public const long DefaultMaxBytes = 1024 * 1024;

    private static readonly object Gate = new();

    public static void Write(
        string directory,
        string severity,
        Exception? exception,
        string? buildSummary = null,
        long maxBytes = DefaultMaxBytes)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var header = string.IsNullOrWhiteSpace(buildSummary)
                ? $"[{DateTimeOffset.Now:O}] [{severity}]"
                : $"[{DateTimeOffset.Now:O}] [{severity}] {buildSummary}";
            var bytes = Encoding.UTF8.GetBytes($"{header}\n{exception}\n\n");
            var path = Path.Combine(directory, FileName);
            lock (Gate)
            {
                RotateIfNeeded(path, maxBytes);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                stream.Write(bytes);
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }

    private static void RotateIfNeeded(string path, long maxBytes)
    {
        if (maxBytes <= 0 || !File.Exists(path))
            return;
        if (new FileInfo(path).Length < maxBytes)
            return;
        var rotated = Path.Combine(Path.GetDirectoryName(path)!, RotatedFileName);
        File.Move(path, rotated, overwrite: true);
    }
}
