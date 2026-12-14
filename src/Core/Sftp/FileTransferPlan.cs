namespace Resesh.Core.Sftp;

/// <summary>Resolve destinations before the first transfer so the view can confirm
/// overwrites once and report stable file counts throughout the operation.</summary>
public static class FileTransferPlan
{
    public static (List<(string Local, string Remote, long Size)> Files, List<string> Directories) Upload(
        IReadOnlyList<string> localPaths, string target, CancellationToken token)
    {
        var plannedFiles = new List<(string Local, string Remote, long Size)>();
        var plannedDirectories = new List<string>();
        foreach (var local in localPaths)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(local));
            if (Directory.Exists(local))
                PlanLocalDirectory(local, RemotePath.Join(target, name), plannedFiles, plannedDirectories, token);
            else if (File.Exists(local))
                plannedFiles.Add((local, RemotePath.Join(target, name), new FileInfo(local).Length));
        }
        RemotePath.ValidateUploadTargets(plannedDirectories.Concat(plannedFiles.Select(file => file.Remote)));
        return (plannedFiles, plannedDirectories);
    }

    private static void PlanLocalDirectory(
        string localDir, string remoteDir, List<(string, string, long)> files, List<string> directories, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        directories.Add(remoteDir);
        foreach (var dir in Directory.EnumerateDirectories(localDir))
            PlanLocalDirectory(dir, RemotePath.Join(remoteDir, Path.GetFileName(dir)), files, directories, token);
        foreach (var file in Directory.EnumerateFiles(localDir))
        {
            token.ThrowIfCancellationRequested();
            files.Add((file, RemotePath.Join(remoteDir, Path.GetFileName(file)), new FileInfo(file).Length));
        }
    }

    public static (List<(RemoteFileEntry Entry, string Local)> Files, List<string> Targets) Download(
        IReadOnlyList<RemoteFileEntry> entries, string targetDir,
        Func<string, IReadOnlyList<RemoteFileEntry>> listDirectory, CancellationToken token)
    {
        var files = new List<(RemoteFileEntry, string)>();
        var targets = new List<string>();
        Visit(entries, targetDir, topLevel: true);
        return (files, targets);

        void Visit(IReadOnlyList<RemoteFileEntry> siblings, string directory, bool topLevel)
        {
            var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in siblings)
            {
                token.ThrowIfCancellationRequested();
                var localName = RemotePath.UniqueName(WindowsDownloadPath.ValidateName(entry.Name), name =>
                {
                    var candidate = WindowsDownloadPath.Combine(targetDir, directory, name);
                    return planned.Contains(candidate) || File.Exists(candidate) || Directory.Exists(candidate);
                });
                var path = WindowsDownloadPath.Combine(targetDir, directory, localName);
                planned.Add(path);
                if (entry.IsDirectory && !entry.IsSymlink)
                {
                    Directory.CreateDirectory(path);
                    Visit(listDirectory(entry.FullPath), path, topLevel: false);
                }
                else
                    files.Add((entry, path));
                if (topLevel)
                    targets.Add(path);
            }
        }
    }
}
