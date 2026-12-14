using Resesh.Core.Sftp;

namespace Resesh.Core.Tests;

public sealed class FileTransferPlanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("resesh-plan-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void UploadPreservesEmptyFoldersAndMeasuresEachFile()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "logs")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "empty"));
        File.WriteAllBytes(Path.Combine(folder, "log"), [1, 2, 3]);
        var plan = FileTransferPlan.Upload([folder], "/tmp", CancellationToken.None);
        Assert.Equal(["/tmp/logs", "/tmp/logs/empty"], plan.Directories);
        var file = Assert.Single(plan.Files);
        Assert.Equal("/tmp/logs/log", file.Remote);
        Assert.Equal(3, file.Size);
    }

    [Fact]
    public void DownloadReservesNamesAcrossSiblingsAndDoesNotFollowDirectoryLinks()
    {
        var folder = new RemoteFileEntry("logs", "/logs", true, false, 0, default, 755);
        var link = new RemoteFileEntry("link", "/logs/link", true, true, 0, default, 755);
        var file = new RemoteFileEntry("a", "/logs/a", false, false, 1, default, 644);
        var plan = FileTransferPlan.Download([folder], _root, path =>
        {
            Assert.Equal("/logs", path);
            return [file, file with { Name = "A", FullPath = "/logs/A" }, link];
        }, CancellationToken.None);
        Assert.Equal(["a", "A (2)", "link"], plan.Files.Select(f => Path.GetFileName(f.Local)));
        Assert.Equal(Path.Combine(_root, "logs"), Assert.Single(plan.Targets));
    }
}
