using Resesh.App;

namespace Resesh.AppLogic.Tests;

public sealed class CrashLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("crash-log-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Write_IncludesSeverityBuildSummaryAndException()
    {
        CrashLog.Write(_dir, "FATAL", new InvalidOperationException("boom"), "resesh 0.32.2 (abc1234) | x64");

        var text = File.ReadAllText(Path.Combine(_dir, CrashLog.FileName));
        Assert.Contains("[FATAL] resesh 0.32.2 (abc1234) | x64", text);
        Assert.Contains("InvalidOperationException: boom", text);
    }

    [Fact]
    public void Write_RotatesOnceFileReachesMaxBytes()
    {
        CrashLog.Write(_dir, "RECOVERABLE", new InvalidOperationException(new string('a', 128)), "build-1", maxBytes: 100);
        CrashLog.Write(_dir, "FATAL", new InvalidOperationException("second"), "build-2", maxBytes: 100);

        var current = File.ReadAllText(Path.Combine(_dir, CrashLog.FileName));
        var rotated = File.ReadAllText(Path.Combine(_dir, CrashLog.RotatedFileName));
        Assert.Contains("[FATAL] build-2", current);
        Assert.Contains("second", current);
        Assert.Contains("[RECOVERABLE] build-1", rotated);
    }
}
