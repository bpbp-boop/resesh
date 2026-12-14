using System.Text;
using System.IO.Compression;
using Resesh.Core.Backup;
using Resesh.Core.Layout;
using Resesh.Core.Credentials;
using Resesh.Core.Models;
using Resesh.Core.Ssh;
using Resesh.Core.Storage;

namespace Resesh.Core.Tests;

public sealed class SessionsBackupTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("sessions-backup-test");

    [Fact]
    public void ExportRead_FolderScopeIncludesOnlyThatSubtreeWithoutGlobalSettingsOrWorkspaces()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "source"));
        var selected = Ssh("Selected", "selected.example", "Ops/Prod") with { Icon = "lab.svg" };
        source.Sessions.Add(selected);
        source.Sessions.Add(Ssh("Other", "other.example", "Personal") with { Icon = "unused.svg" });
        source.Sessions.CreateFolder("Ops/Empty");
        source.Sessions.Add(new Session
        {
            Name = "PowerShell",
            Kind = SessionKind.Local,
            FolderPath = "Shells",
            Local = new LocalTarget { Executable = "pwsh.exe" },
        });
        source.Settings.Save(new AppSettings { Appearance = ThemeAppearances.Light, LightTheme = "solarized-light", FontSize = 17 });
        source.KnownHosts.Accept("selected.example", 22, "ssh-ed25519", "fingerprint");
        Directory.CreateDirectory(Path.Combine(source.Directory, "icons"));
        File.WriteAllText(Path.Combine(source.Directory, "icons", "lab.svg"), "<svg/>");
        File.WriteAllText(Path.Combine(source.Directory, "icons", "unused.svg"), "<svg unused/>");
        File.WriteAllText(Path.Combine(source.Directory, "recording.cast"), "must not be exported");
        var sourceWorkspaces = new WorkspaceStore(Path.Combine(source.Directory, "workspaces.json"));
        sourceWorkspaces.Load();
        sourceWorkspaces.SaveAs("Ops", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });

        var path = Path.Combine(_dir.FullName, "filtered.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { Scope = new BackupScope(SessionKind.Ssh, "Ops") });

        Assert.False(SessionsBackup.IsEncrypted(path));
        var package = SessionsBackup.Read(path);
        Assert.Equal(SessionsBackup.CurrentSchemaVersion, package.Manifest.SchemaVersion);
        Assert.Equal("Ssh:Ops", package.Manifest.Scope);
        Assert.Equal(selected.Id, Assert.Single(package.Sessions).Id);
        // Ops and Ops/Prod exist through the selected session, which brings them back on import.
        Assert.Equal(["Ops/Empty"], package.Folders);
        Assert.Empty(package.LocalFolders);
        Assert.Single(package.KnownHosts);
        Assert.Equal(["lab.svg"], package.Icons.Keys);
        Assert.Equal("<svg/>", Encoding.UTF8.GetString(package.Icons["lab.svg"]));
        Assert.Null(package.Workspaces);
        using var archive = ZipFile.OpenRead(path);
        Assert.Null(archive.GetEntry("settings.json"));
        Assert.Null(archive.GetEntry("workspaces.json"));
        Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains("recording", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Import_ScopedBackupPreservesTargetSettingsAndWorkspaces()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "scoped-import-source"));
        source.Sessions.Add(Ssh("Router", "r1.example", "Ops"));
        source.Settings.Save(new AppSettings { FontSize = 21 });
        var path = Path.Combine(_dir.FullName, "scoped-import.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { Scope = new BackupScope(SessionKind.Ssh, "Ops") });

        // Simulate an older scoped archive that still carried settings and workspaces.
        var package = SessionsBackup.Read(path) with
        {
            Settings = new AppSettings { FontSize = 21 },
            Workspaces = Encoding.UTF8.GetBytes("{\"workspaces\":[]}"),
        };

        var target = CreateStores(Path.Combine(_dir.FullName, "scoped-import-target"));
        target.Settings.Save(new AppSettings { FontSize = 14, Appearance = ThemeAppearances.Dark });
        var targetWorkspaces = new WorkspaceStore(Path.Combine(target.Directory, "workspaces.json"));
        targetWorkspaces.Load();
        var keptWorkspace = targetWorkspaces.SaveAs("Keep me", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>(), workspaceStore: targetWorkspaces);

        Assert.Single(target.Sessions.Sessions, s => s.Name == "Router");
        Assert.Equal(14, target.Settings.Current.FontSize);
        Assert.Equal(ThemeAppearances.Dark, target.Settings.Current.Appearance);
        Assert.Equal(keptWorkspace.Id, Assert.Single(targetWorkspaces.Workspaces).Id);
    }

    [Fact]
    public void BoundedReadStream_RejectsPerEntryAndArchiveDecompressionOverruns()
    {
        var budget = new SessionsBackup.ArchiveReadBudget(maxBytes: 12);
        using (var exact = new SessionsBackup.BoundedReadStream(new MemoryStream(new byte[8]), maxEntryBytes: 8, budget))
        {
            using var dest = new MemoryStream();
            exact.CopyTo(dest);
            Assert.Equal(8, dest.Length);
        }

        // Exceeds per-entry cap (9 > 8) even though it would fit if uncapped.
        using (var overEntry = new SessionsBackup.BoundedReadStream(new MemoryStream(new byte[9]), maxEntryBytes: 8, new SessionsBackup.ArchiveReadBudget(100)))
        {
            Assert.Throws<InvalidDataException>(() => overEntry.CopyTo(Stream.Null));
        }

        // Fits per-entry cap (5 <= 8) but exceeds remaining cumulative archive budget (8 + 5 > 12).
        using (var overArchive = new SessionsBackup.BoundedReadStream(new MemoryStream(new byte[5]), maxEntryBytes: 8, budget))
        {
            Assert.Throws<InvalidDataException>(() => overArchive.CopyTo(Stream.Null));
        }
    }

    [Fact]
    public void Read_RejectsOversizedEncryptedBackupBeforeReadingIt()
    {
        var path = Path.Combine(_dir.FullName, "oversized-encrypted.reseshbackup");
        using (var stream = File.Create(path))
        {
            stream.Write("SESSBKP1"u8);
            stream.SetLength((200L * 1024 * 1024) + 1);
        }

        Assert.True(SessionsBackup.IsEncrypted(path));
        Assert.Throws<InvalidDataException>(() => SessionsBackup.Read(path, "any passphrase"));
    }

    [Fact]
    public void ExportRead_WithSecretsEncryptsCompleteArchiveAndRejectsWrongPassphrase()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "secret-source"));
        var session = Ssh("Secret", "secret.example", "");
        source.Sessions.Add(session);
        source.Credentials.Write(session.Id, "correct horse battery staple");
        var path = Path.Combine(_dir.FullName, "secret.reseshbackup");

        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "long test passphrase" });

        Assert.True(SessionsBackup.IsEncrypted(path));
        Assert.DoesNotContain("correct horse battery staple", File.ReadAllText(path, Encoding.Latin1));
        var error = Assert.Throws<InvalidDataException>(() => SessionsBackup.Read(path, "wrong passphrase"));
        Assert.Contains("incorrect", error.Message, StringComparison.OrdinalIgnoreCase);
        var package = SessionsBackup.Read(path, "long test passphrase");
        Assert.True(package.Manifest.IncludesSecrets);
        Assert.Equal("correct horse battery staple", package.Secrets[session.Id]);
    }

    [Fact]
    public void ExportImport_TelnetSessionsRoundTripInTheSshScope_AndMatchByHostAndPort()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "telnet-source"));
        var console = new Session
        {
            Name = "ts1 line 3",
            Kind = SessionKind.Telnet,
            FolderPath = "Lab/Consoles",
            Host = "ts1.lab",
            Port = 2003,
            AuthMethod = AuthMethod.None,
        };
        source.Sessions.Add(console);
        source.Sessions.Add(Ssh("Outside", "outside.example", "Personal"));

        var path = Path.Combine(_dir.FullName, "telnet.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { Scope = new BackupScope(SessionKind.Ssh, "Lab") });
        var package = SessionsBackup.Read(path);
        var exported = Assert.Single(package.Sessions);
        Assert.Equal((SessionKind.Telnet, "ts1.lab", 2003), (exported.Kind, exported.Host, exported.Port));

        var target = CreateStores(Path.Combine(_dir.FullName, "telnet-target"));
        target.Sessions.Add(new Session { Name = "same port", Kind = SessionKind.Telnet, Host = "TS1.lab", Port = 2003 });
        target.Sessions.Add(new Session { Name = "other port", Kind = SessionKind.Telnet, Host = "ts1.lab", Port = 2004 });
        var conflict = Assert.Single(SessionsBackup.FindConflicts(target.Sessions, package));
        Assert.Equal(BackupConflictMatch.Endpoint, conflict.Match);
        Assert.Equal("same port", conflict.Existing.Name);

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution> { [console.Id] = BackupConflictResolution.Duplicate });
        var imported = Assert.Single(target.Sessions.Sessions, s => s.Name == "ts1 line 3");
        Assert.Equal((SessionKind.Telnet, "Lab/Consoles", 2003), (imported.Kind, imported.FolderPath, imported.Port));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Import_EndpointMatchesAreOneToOneAndExactIdsWin(bool exact)
    {
        var target = CreateStores(Path.Combine(_dir.FullName, "same-endpoint"));
        var existing = Ssh("Existing", "EDGE", "");
        target.Sessions.Add(existing);
        var first = Ssh("First", "edge", "Primary");
        var second = Ssh("Second", "edge", "Backup") with { Id = exact ? existing.Id : Guid.NewGuid() };
        var package = EmptyPackage() with { Sessions = [first, second] };
        var conflict = Assert.Single(SessionsBackup.FindConflicts(target.Sessions, package));
        Assert.Equal(exact ? second.Id : first.Id, conflict.Imported.Id);
        var result = SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution> { [conflict.Imported.Id] = BackupConflictResolution.Replace });
        Assert.Equal((1, 1), (result.Imported, result.Replaced));
        Assert.Equal(["First", "Second"], target.Sessions.Sessions.Select(s => s.Name).Order());
    }

    [Fact]
    public void MissingSerialPortNameDoesNotBlockUnrelatedImportPreview()
    {
        var target = CreateStores(Path.Combine(_dir.FullName, "serial"));
        target.Sessions.Add(new Session { Kind = SessionKind.Serial, Serial = new() { PortName = null! } });
        var package = EmptyPackage() with { Sessions = [Ssh("Edge", "edge.example", "")] };
        Assert.Empty(SessionsBackup.FindConflicts(target.Sessions, package));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedExportPreservesAvailableHopsAndBrokenReferences(bool cycle)
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "broken"));
        var device = Ssh("Edge", "edge.example", "Ops");
        var hop = Ssh("Hop", "hop.example", "Shared") with { JumpHostId = cycle ? device.Id : Guid.NewGuid() };
        source.Sessions.Add(device with { JumpHostId = hop.Id });
        source.Sessions.Add(hop);
        source.Sessions.Add(Ssh("Other", "other.example", "Shared"));

        var path = Path.Combine(_dir.FullName, "broken.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings, source.KnownHosts,
            source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { Scope = new BackupScope(SessionKind.Ssh, "Ops") });
        var package = SessionsBackup.Read(path);
        Assert.Equal(2, package.Sessions.Count);
        var target = CreateStores(Path.Combine(_dir.FullName, "restore"));
        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings, target.KnownHosts,
            target.Highlights, target.SshKeys, target.Credentials, new Dictionary<Guid, BackupConflictResolution>());
        Assert.Equal(hop.Id, target.Sessions.Find(device.Id)!.JumpHostId);
        Assert.Equal(hop.JumpHostId, target.Sessions.Find(hop.Id)!.JumpHostId);
        Assert.Throws<SshSessionException>(() => JumpRoute.Resolve(target.Sessions.Find(device.Id)!, target.Sessions.Find));
    }

    [Fact]
    public void ScopedExportIncludesOnlyRequiredHopsAndTrustWhileFullExportIncludesUnusedKeys()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "routes"));
        var outer = Ssh("First", "first.example", "Shared") with { Port = 2222 };
        var inner = Ssh("Second", "second.example", "Shared") with { JumpHostId = outer.Id, Port = 0 };
        var device = Ssh("Edge", "edge.example", "Ops") with { JumpHostId = inner.Id };
        foreach (var session in new[] { device, outer, inner, Ssh("Other", "other.example", "Shared") })
        {
            source.Sessions.Add(session);
            source.KnownHosts.Accept(session.Host, SessionEndpoint.EffectivePort(session), "ssh-ed25519", "example");
        }
        var unused = source.SshKeys.RegisterExternal(Path.Combine(source.Directory, "unused"), allowMissing: true);
        var path = Path.Combine(_dir.FullName, "routes.reseshbackup");
        BackupPackage Export(BackupScope? scope)
        {
            SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings, source.KnownHosts,
                source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions { Scope = scope });
            return SessionsBackup.Read(path);
        }
        var scoped = Export(new BackupScope(SessionKind.Ssh, "Ops"));
        Assert.Equal(3, scoped.Sessions.Count);
        Assert.Equal(3, scoped.KnownHosts.Count);
        Assert.Contains("first.example:2222", scoped.KnownHosts.Keys);
        Assert.DoesNotContain("other.example:22", scoped.KnownHosts.Keys);
        Assert.Empty(scoped.SshKeys);
        var target = CreateStores(Path.Combine(_dir.FullName, "route-restore"));
        SessionsBackup.Import(scoped, target.Directory, target.Sessions, target.Settings, target.KnownHosts,
            target.Highlights, target.SshKeys, target.Credentials, new Dictionary<Guid, BackupConflictResolution>());
        Assert.Equal("example", target.KnownHosts.Lookup(inner.Host, 22)?.Sha256);
        Assert.Equal([outer.Id, inner.Id], JumpRoute.Resolve(target.Sessions.Find(device.Id)!, target.Sessions.Find).Select(s => s.Id));
        Assert.Equal(unused.Id, Assert.Single(Export(null).SshKeys).Id);
    }

    [Fact]
    public void Import_JumpHostsFollowTheSessionTheyWereMergedInto()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "jump-source"));
        var keptBastion = Ssh("Bastion", "bastion.example", "");
        var copiedBastion = Ssh("Edge", "edge.example", "");
        source.Sessions.Add(keptBastion);
        source.Sessions.Add(copiedBastion);
        source.Sessions.Add(Ssh("Behind kept", "db.example", "") with { JumpHostId = keptBastion.Id });
        source.Sessions.Add(Ssh("Behind copy", "web.example", "") with { JumpHostId = copiedBastion.Id });
        var path = Path.Combine(_dir.FullName, "jump.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions());
        var package = SessionsBackup.Read(path);

        var target = CreateStores(Path.Combine(_dir.FullName, "jump-target"));
        var existingBastion = Ssh("My bastion", "bastion.example", "");
        target.Sessions.Add(existingBastion);
        target.Sessions.Add(Ssh("My edge", "edge.example", ""));

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>
            {
                [keptBastion.Id] = BackupConflictResolution.Keep,
                [copiedBastion.Id] = BackupConflictResolution.Duplicate,
            });

        var duplicate = Assert.Single(target.Sessions.Sessions, s => s.Name == "Edge");
        Assert.Equal(existingBastion.Id, Assert.Single(target.Sessions.Sessions, s => s.Name == "Behind kept").JumpHostId);
        Assert.Equal(duplicate.Id, Assert.Single(target.Sessions.Sessions, s => s.Name == "Behind copy").JumpHostId);
    }

    [Fact]
    public void Import_ResolvesIdAndEndpointConflictsAndMapsSecretsAndPinnedIds()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "merge-source"));
        var replacement = Ssh("Replacement", "id.example", "") with { Id = Guid.NewGuid() };
        var endpointMatch = Ssh("Endpoint import", "same.example", "") with { Username = "alice" };
        var fresh = Ssh("Fresh", "fresh.example", "");
        source.Sessions.Add(replacement);
        source.Sessions.Add(endpointMatch);
        source.Sessions.Add(fresh);
        source.Settings.Save(new AppSettings { PinnedSessionIds = [endpointMatch.Id], FontSize = 19 });
        source.Credentials.Write(replacement.Id, "replacement secret");
        source.Credentials.Write(endpointMatch.Id, "duplicate secret");
        source.KnownHosts.Accept("same.example", 22, "ssh-ed25519", "imported-key");

        var path = Path.Combine(_dir.FullName, "merge.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "merge passphrase" });
        var package = SessionsBackup.Read(path, "merge passphrase");

        var target = CreateStores(Path.Combine(_dir.FullName, "merge-target"));
        target.Sessions.Add(Ssh("Old id record", "old.example", "") with { Id = replacement.Id });
        var existingEndpoint = Ssh("Existing endpoint", "same.example", "") with { Username = "alice" };
        target.Sessions.Add(existingEndpoint);
        target.Credentials.Write(replacement.Id, "old secret");
        target.KnownHosts.Accept("same.example", 22, "ssh-rsa", "existing-key");

        var conflicts = SessionsBackup.FindConflicts(target.Sessions, package);
        Assert.Equal(2, conflicts.Count);
        Assert.Contains(conflicts, c => c.Imported.Id == replacement.Id && c.Match == BackupConflictMatch.SessionId);
        Assert.Contains(conflicts, c => c.Imported.Id == endpointMatch.Id && c.Match == BackupConflictMatch.Endpoint);

        var result = SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>
            {
                [replacement.Id] = BackupConflictResolution.Replace,
                [endpointMatch.Id] = BackupConflictResolution.Duplicate,
            });

        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Replaced);
        Assert.Equal(1, result.Duplicated);
        Assert.Equal(4, target.Sessions.Sessions.Count);
        Assert.Equal("Replacement", target.Sessions.Find(replacement.Id)?.Name);
        Assert.Equal("replacement secret", target.Credentials.Read(replacement.Id));
        var duplicate = Assert.Single(target.Sessions.Sessions, s => s.Name == "Endpoint import");
        Assert.NotEqual(endpointMatch.Id, duplicate.Id);
        Assert.Equal("duplicate secret", target.Credentials.Read(duplicate.Id));
        Assert.Equal([duplicate.Id], target.Settings.Current.PinnedSessionIds);
        Assert.Equal(19, target.Settings.Current.FontSize);
        Assert.Equal("existing-key", target.KnownHosts.Lookup("same.example", 22)?.Sha256);
    }

    [Fact]
    public void ExportImport_PreservesReferencedKeyMetadataAndEncryptedKeyPassphrase()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "key-source"));
        var key = new SshKeyReference
        {
            Name = "Operations",
            Path = @"C:\Users\operator\.ssh\id_ed25519",
            Algorithm = "ssh-ed25519",
            Fingerprint = "SHA256:key-fingerprint",
            IsEncrypted = true,
        };
        source.SshKeys.MergeImport([key]);
        var session = Ssh("Key session", "key.example", "") with
        {
            AuthMethod = AuthMethod.PrivateKey,
            PrivateKeyId = key.Id,
        };
        source.Sessions.Add(session);
        source.Credentials.WriteKey(key.Id, "key passphrase");
        var path = Path.Combine(_dir.FullName, "key.reseshbackup");

        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "backup passphrase" });

        var package = SessionsBackup.Read(path, "backup passphrase");
        Assert.Equal(key.Id, Assert.Single(package.SshKeys).Id);
        Assert.Equal("key passphrase", package.KeySecrets[key.Id]);

        var target = CreateStores(Path.Combine(_dir.FullName, "key-target"));
        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>());

        var importedKey = Assert.Single(target.SshKeys.Keys);
        Assert.Equal("SHA256:key-fingerprint", importedKey.Fingerprint);
        Assert.Equal(importedKey.Id, Assert.Single(target.Sessions.Sessions).PrivateKeyId);
        Assert.Equal("key passphrase", target.Credentials.ReadKey(importedKey.Id));
    }

    [Fact]
    public void Import_WorkspacesReplaceAndRemapEveryConflictOutcome()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "workspace-source"));
        var replace = Ssh("Imported replacement", "replace.example", "");
        var keep = Ssh("Imported kept", "keep.example", "") with { Username = "alice" };
        var duplicate = Ssh("Imported duplicate", "duplicate.example", "") with { Username = "bob" };
        var fresh = Ssh("Fresh layout tab", "fresh-layout.example", "");
        foreach (var session in new[] { replace, keep, duplicate, fresh })
            source.Sessions.Add(session);

        var targetOnly = Ssh("Target only", "target-only.example", "");
        var unresolvedId = Guid.NewGuid();
        var importedWorkspaceStore = new WorkspaceStore(Path.Combine(source.Directory, "workspaces.json"));
        importedWorkspaceStore.Load();
        var importedWorkspace = importedWorkspaceStore.SaveAs("Imported workspace", new WorkspaceLayout
        {
            Groups =
            [
                new WorkspaceGroup
                {
                    Tabs =
                    [
                        new WorkspaceTabReference { SessionId = unresolvedId },
                        new WorkspaceTabReference { SessionId = replace.Id, Pinned = true },
                        new WorkspaceTabReference { SessionId = keep.Id },
                        new WorkspaceTabReference { SessionId = duplicate.Id, Pinned = true },
                        new WorkspaceTabReference { SessionId = targetOnly.Id },
                    ],
                    ActiveTabIndex = 3,
                },
                new WorkspaceGroup
                {
                    Tabs = [new WorkspaceTabReference { SessionId = fresh.Id }],
                    ActiveTabIndex = 0,
                },
            ],
            Layout = new WorkspaceLayoutNode
            {
                Orientation = SplitOrientation.Rows,
                Children =
                [
                    new WorkspaceLayoutNode { GroupIndex = 0 },
                    new WorkspaceLayoutNode { GroupIndex = 1 },
                ],
            },
        });
        importedWorkspaceStore.SaveLastLayout(new WorkspaceLayout
        {
            Groups =
            [
                new WorkspaceGroup
                {
                    Tabs = [new WorkspaceTabReference { SessionId = duplicate.Id }],
                    ActiveTabIndex = 0,
                },
            ],
        });

        var backupPath = Path.Combine(_dir.FullName, "workspace-remap.reseshbackup");
        SessionsBackup.Export(backupPath, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions());
        var package = SessionsBackup.Read(backupPath);

        var target = CreateStores(Path.Combine(_dir.FullName, "workspace-target"));
        target.Sessions.Add(Ssh("Existing replaced", "old-replace.example", "") with { Id = replace.Id });
        var keptTarget = Ssh("Existing kept", keep.Host, "") with { Username = keep.Username };
        target.Sessions.Add(keptTarget);
        var duplicateTarget = Ssh("Existing duplicate endpoint", duplicate.Host, "") with { Username = duplicate.Username };
        target.Sessions.Add(duplicateTarget);
        target.Sessions.Add(targetOnly);
        var oldWorkspaceStore = new WorkspaceStore(Path.Combine(target.Directory, "workspaces.json"));
        oldWorkspaceStore.Load();
        oldWorkspaceStore.SaveAs("Must be replaced", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>
            {
                [replace.Id] = BackupConflictResolution.Replace,
                [keep.Id] = BackupConflictResolution.Keep,
                [duplicate.Id] = BackupConflictResolution.Duplicate,
            });

        var duplicatedSession = Assert.Single(target.Sessions.Sessions, session => session.Name == duplicate.Name);
        var loaded = new WorkspaceStore(Path.Combine(target.Directory, "workspaces.json"));
        loaded.Load();
        var workspace = Assert.Single(loaded.Workspaces);
        Assert.Equal(importedWorkspace.Id, workspace.Id);
        Assert.Equal("Imported workspace", workspace.Name);
        Assert.Equal(
            [replace.Id, keptTarget.Id, duplicatedSession.Id, targetOnly.Id],
            workspace.Groups[0].Tabs.Select(tab => tab.SessionId));
        Assert.Equal([true, false, true, false], workspace.Groups[0].Tabs.Select(tab => tab.Pinned));
        Assert.Equal(2, workspace.Groups[0].ActiveTabIndex);
        Assert.Equal(fresh.Id, Assert.Single(workspace.Groups[1].Tabs).SessionId);
        Assert.Equal(SplitOrientation.Rows, workspace.Layout!.Orientation);
        Assert.Equal(duplicatedSession.Id, Assert.Single(loaded.LastLayout!.Groups[0].Tabs).SessionId);
        Assert.True(File.Exists(Path.Combine(target.Directory, "workspaces.json.bak")));
    }

    [Theory]
    [InlineData("{ malformed")]
    [InlineData("{\"workspaces\":[null]}")]
    [InlineData("{\"workspaces\":[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"Bad\",\"groups\":[null]}]}")]
    [InlineData("{\"workspaces\":[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"Bad\",\"groups\":[{\"tabs\":[null],\"activeTabIndex\":0}]}]}")]
    public void Import_InvalidWorkspaceStructureFailsBeforeMutationAndDoesNotOverwrite(string payload)
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "malformed-workspace-source"));
        var imported = Ssh("Would import", "would-import.example", "");
        source.Sessions.Add(imported);
        var package = new BackupPackage
        {
            Manifest = new BackupManifest { SchemaVersion = SessionsBackup.CurrentSchemaVersion },
            Sessions = [imported],
            Folders = [],
            LocalFolders = [],
            Settings = new AppSettings(),
            KnownHosts = new Dictionary<string, KnownHostEntry>(),
            Highlights = new HighlightBackupData(),
            Icons = new Dictionary<string, byte[]>(),
            Secrets = new Dictionary<Guid, string>(),
            SshKeys = [],
            KeySecrets = new Dictionary<Guid, string>(),
            Workspaces = Encoding.UTF8.GetBytes(payload),
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "malformed-workspace-target"));
        var workspacePath = Path.Combine(target.Directory, "workspaces.json");
        var workspaceStore = new WorkspaceStore(workspacePath);
        workspaceStore.Load();
        workspaceStore.SaveAs("Existing", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });
        var before = File.ReadAllBytes(workspacePath);

        Assert.Throws<InvalidDataException>(() => SessionsBackup.Import(
            package, target.Directory, target.Sessions, target.Settings, target.KnownHosts,
            target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>()));

        Assert.Empty(target.Sessions.Sessions);
        Assert.Equal(before, File.ReadAllBytes(workspacePath));
    }

    [Fact]
    public void Import_AbsentWorkspacePayloadPreservesExistingFile()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "no-workspace-source"));
        var package = new BackupPackage
        {
            Manifest = new BackupManifest { SchemaVersion = SessionsBackup.CurrentSchemaVersion },
            Sessions = [],
            Folders = [],
            LocalFolders = [],
            Settings = new AppSettings(),
            KnownHosts = new Dictionary<string, KnownHostEntry>(),
            Highlights = new HighlightBackupData(),
            Icons = new Dictionary<string, byte[]>(),
            Secrets = new Dictionary<Guid, string>(),
            SshKeys = [],
            KeySecrets = new Dictionary<Guid, string>(),
            Workspaces = null,
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "no-workspace-target"));
        var workspacePath = Path.Combine(target.Directory, "workspaces.json");
        var workspaceStore = new WorkspaceStore(workspacePath);
        workspaceStore.Load();
        workspaceStore.SaveAs("Existing", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });
        var before = File.ReadAllBytes(workspacePath);

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>());

        Assert.Equal(before, File.ReadAllBytes(workspacePath));
    }

    [Fact]
    public void ExportImport_CarriesIdentitiesFolderSettingsAndIdentityPasswords()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "identity-source"));
        var sourceIdentities = new IdentityStore(Path.Combine(source.Directory, "identities.json"));
        sourceIdentities.Load();
        var tacacs = sourceIdentities.Add(new Identity { Name = "TACACS", Username = "ops" });
        var asked = sourceIdentities.Add(new Identity { Name = "Asked", Username = "lab", Proof = IdentityProof.Ask });
        source.Credentials.WriteIdentity(tacacs.Id, "tacacs-secret");
        source.Sessions.SetFolderIdentity("Branch", tacacs.Id);
        source.Sessions.SetFolderIdentity("", asked.Id);
        var inheriting = Ssh("r1", "10.0.0.1", "Branch") with { Username = "", InheritLogin = true };
        var chooser = Ssh("lab1", "10.9.0.1", "Lab") with { Username = "", IdentityId = asked.Id };
        source.Sessions.Add(inheriting);
        source.Sessions.Add(chooser);

        var path = Path.Combine(_dir.FullName, "identities.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "backup pass" }, sourceIdentities);
        var package = SessionsBackup.Read(path, "backup pass");
        Assert.Equal(2, package.Identities.Count);
        Assert.Equal("tacacs-secret", Assert.Single(package.IdentitySecrets).Value);
        Assert.Equal(2, package.FolderSettings.Count);

        var target = CreateStores(Path.Combine(_dir.FullName, "identity-target"));
        var targetIdentities = new IdentityStore(Path.Combine(target.Directory, "identities.json"));
        targetIdentities.Load();
        var result = SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>(), targetIdentities);

        Assert.Equal(2, targetIdentities.Identities.Count);
        Assert.Equal("tacacs-secret", target.Credentials.ReadIdentity(tacacs.Id));
        Assert.Equal(tacacs.Id, target.Sessions.FolderIdentity("Branch"));
        Assert.Equal(asked.Id, target.Sessions.FolderIdentity(""));
        Assert.Equal(asked.Id, target.Sessions.Find(chooser.Id)!.IdentityId);
        Assert.True(target.Sessions.Find(inheriting.Id)!.InheritLogin);
        Assert.Equal(1, result.SecretsImported);
    }

    [Fact]
    public void Import_KeepsLocalIdentityPasswordsAndFolderSettings()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "keep-source"));
        var sourceIdentities = new IdentityStore(Path.Combine(source.Directory, "identities.json"));
        sourceIdentities.Load();
        var shared = sourceIdentities.Add(new Identity { Name = "Shared", Username = "ops" });
        var other = sourceIdentities.Add(new Identity { Name = "Other", Username = "other" });
        source.Credentials.WriteIdentity(shared.Id, "old-secret");
        source.Sessions.SetFolderIdentity("Branch", other.Id);
        var path = Path.Combine(_dir.FullName, "keep.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "backup pass" }, sourceIdentities);

        var target = CreateStores(Path.Combine(_dir.FullName, "keep-target"));
        var targetIdentities = new IdentityStore(Path.Combine(target.Directory, "identities.json"));
        targetIdentities.Load();
        targetIdentities.MergeImport([shared]);
        target.Credentials.WriteIdentity(shared.Id, "rotated-secret");
        target.Sessions.SetFolderIdentity("Branch", shared.Id);

        SessionsBackup.Import(SessionsBackup.Read(path, "backup pass"), target.Directory, target.Sessions,
            target.Settings, target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>(), targetIdentities);

        Assert.Equal("rotated-secret", target.Credentials.ReadIdentity(shared.Id));
        Assert.Equal(shared.Id, target.Sessions.FolderIdentity("Branch"));
        Assert.Equal(2, targetIdentities.Identities.Count);
    }

    [Fact]
    public void ScopedExport_CarriesOnlyReferencedIdentitiesAndFolderSettingsInScope()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "scope-source"));
        var identities = new IdentityStore(Path.Combine(source.Directory, "identities.json"));
        identities.Load();
        var inScope = identities.Add(new Identity { Name = "In", Username = "in" });
        var chosen = identities.Add(new Identity { Name = "Chosen", Username = "chosen" });
        var outOfScope = identities.Add(new Identity { Name = "Out", Username = "out" });
        source.Sessions.SetFolderIdentity("Ops/Prod", inScope.Id);
        source.Sessions.SetFolderIdentity("Personal", outOfScope.Id);
        source.Sessions.SetFolderIdentity("", outOfScope.Id);
        source.Sessions.Add(Ssh("a", "a", "Ops") with { IdentityId = chosen.Id });

        var path = Path.Combine(_dir.FullName, "scoped-identities.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { Scope = new BackupScope(SessionKind.Ssh, "Ops") }, identities);
        var package = SessionsBackup.Read(path);

        Assert.Equal(["Chosen", "In"], package.Identities.Select(i => i.Name).Order().ToArray());
        Assert.Equal("Ops/Prod", Assert.Single(package.FolderSettings).Path);
        Assert.Empty(package.IdentitySecrets);
    }

    [Fact]
    public void ExportImport_FoldersImpliedBySessionsStayImplied()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "implied-source"));
        var session = Ssh("web", "web.example", "Prod/Web");
        source.Sessions.Add(session);
        source.Sessions.CreateFolder("Staging");
        var path = Path.Combine(_dir.FullName, "implied.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions());

        var target = CreateStores(Path.Combine(_dir.FullName, "implied-target"));
        SessionsBackup.Import(SessionsBackup.Read(path), target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>());

        Assert.Equal(["Prod", "Prod/Web", "Staging"], target.Sessions.Folders);
        // Moving the session away empties Prod, which goes as it would have before the backup.
        target.Sessions.MoveToFolder(session.Id, "");
        Assert.Equal(["Staging"], target.Sessions.Folders);
    }

    [Fact]
    public void ExportImport_ProxyPasswordsFollowTheSessionTheyBelongTo()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "proxy-source"));
        var proxy = new ProxySettings { Host = "proxy.example", Port = 1080, Username = "bob" };
        var behind = Ssh("Behind proxy", "inner.example", "") with { Proxy = proxy };
        var fresh = Ssh("Fresh", "fresh.example", "") with { Proxy = proxy };
        source.Sessions.Add(behind);
        source.Sessions.Add(fresh);
        ICredentialService sourceCredentials = source.Credentials;
        sourceCredentials.WriteProxy(behind.Id, "proxy secret");
        sourceCredentials.WriteProxy(fresh.Id, "fresh proxy secret");
        var path = Path.Combine(_dir.FullName, "proxy.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "proxy passphrase" });
        var package = SessionsBackup.Read(path, "proxy passphrase");
        Assert.Equal("proxy secret", package.ProxySecrets[behind.Id]);

        var target = CreateStores(Path.Combine(_dir.FullName, "proxy-target"));
        target.Sessions.Add(Ssh("Mine", behind.Host, ""));
        var result = SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution> { [behind.Id] = BackupConflictResolution.Duplicate });

        ICredentialService targetCredentials = target.Credentials;
        var copy = Assert.Single(target.Sessions.Sessions, s => s.Name == "Behind proxy");
        Assert.NotEqual(behind.Id, copy.Id);
        Assert.Equal("proxy secret", targetCredentials.ReadProxy(copy.Id));
        Assert.Equal("fresh proxy secret", targetCredentials.ReadProxy(fresh.Id));
        Assert.Null(targetCredentials.ReadProxy(behind.Id));
        Assert.Equal(2, result.SecretsImported);
    }

    [Fact]
    public void Read_BackupWithoutProxyPasswords_ImportsWithNone()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "no-proxy-source"));
        var session = Ssh("Plain", "plain.example", "");
        source.Sessions.Add(session);
        source.Credentials.Write(session.Id, "password");
        var path = Path.Combine(_dir.FullName, "no-proxy.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions { IncludeSecrets = true, Passphrase = "plain passphrase" });

        var package = SessionsBackup.Read(path, "plain passphrase");

        Assert.Empty(package.ProxySecrets);
        Assert.Equal("password", package.Secrets[session.Id]);
    }

    [Fact]
    public void Import_RecentSessionsAreRemappedLikePinnedOnes()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "recent-source"));
        var duplicated = Ssh("Edge", "edge.example", "");
        var fresh = Ssh("Fresh", "fresh.example", "");
        source.Sessions.Add(duplicated);
        source.Sessions.Add(fresh);
        var gone = Guid.NewGuid();
        source.Settings.Save(new AppSettings { RecentSessionIds = [duplicated.Id, gone, fresh.Id] });
        var path = Path.Combine(_dir.FullName, "recent.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions());

        var target = CreateStores(Path.Combine(_dir.FullName, "recent-target"));
        target.Sessions.Add(Ssh("Mine", duplicated.Host, ""));
        SessionsBackup.Import(SessionsBackup.Read(path), target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution> { [duplicated.Id] = BackupConflictResolution.Duplicate });

        var copy = Assert.Single(target.Sessions.Sessions, s => s.Name == "Edge");
        Assert.Equal([copy.Id, fresh.Id], target.Settings.Current.RecentSessionIds);
    }

    /// <summary>Fails when a setting that holds session ids is added without being mapped in
    /// <see cref="AppSettings.WithSessionIds"/>, which a backup restore relies on.</summary>
    [Fact]
    public void WithSessionIds_MapsEverySettingThatHoldsAnId()
    {
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        var settings = new AppSettings();
        var idProperties = typeof(AppSettings).GetProperties()
            .Where(property => property.PropertyType == typeof(Guid) || property.PropertyType == typeof(Guid?)
                || typeof(IEnumerable<Guid>).IsAssignableFrom(property.PropertyType))
            .ToList();
        Assert.NotEmpty(idProperties);
        foreach (var property in idProperties)
        {
            var value = typeof(IEnumerable<Guid>).IsAssignableFrom(property.PropertyType) ? (object)new List<Guid> { before } : before;
            property.SetValue(settings, value);
        }

        var mapped = settings.WithSessionIds(id => id == before ? after : null);

        foreach (var property in idProperties)
        {
            var value = property.GetValue(mapped);
            var ids = value as IEnumerable<Guid> ?? new[] { (Guid)value! };
            Assert.True(ids.SequenceEqual([after]), $"{property.Name} is not mapped by WithSessionIds.");
        }
        Assert.Null(settings.WithSessionIds(_ => null).DefaultLocalProfileId);
        Assert.Empty(settings.WithSessionIds(_ => null).RecentSessionIds);
    }

    [Fact]
    public void Import_ReplaceThatStopsUsingItsOwnPassword_DropsTheOldOne()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "drop-source"));
        var identityLogin = Ssh("Now an identity", "identity.example", "") with { IdentityId = Guid.NewGuid() };
        var stillPassword = Ssh("Still a password", "password.example", "");
        source.Sessions.Add(identityLogin);
        source.Sessions.Add(stillPassword);
        var path = Path.Combine(_dir.FullName, "drop.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions());

        var target = CreateStores(Path.Combine(_dir.FullName, "drop-target"));
        target.Sessions.Add(identityLogin with { IdentityId = null });
        target.Sessions.Add(stillPassword);
        target.Credentials.Write(identityLogin.Id, "old password");
        target.Credentials.Write(stillPassword.Id, "kept password");

        SessionsBackup.Import(SessionsBackup.Read(path), target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>
            {
                [identityLogin.Id] = BackupConflictResolution.Replace,
                [stillPassword.Id] = BackupConflictResolution.Replace,
            });

        Assert.Equal(SessionLogin.Identity, target.Sessions.Find(identityLogin.Id)!.Login);
        Assert.Null(target.Credentials.Read(identityLogin.Id));
        Assert.Equal("kept password", target.Credentials.Read(stillPassword.Id));
    }

    [Fact]
    public void Import_LegacyKeySessionsAreMigratedAndConnectWithoutARestart()
    {
        var keyPath = Path.Combine(_dir.FullName, "legacy-key");
        var legacy = Ssh("Legacy key", "legacy.example", "") with
        {
            AuthMethod = AuthMethod.PrivateKey,
            PrivateKeyPath = keyPath,
            PassphraseRequired = true,
        };
        var package = EmptyPackage(schemaVersion: 1) with
        {
            Manifest = new BackupManifest { SchemaVersion = 1, IncludesSecrets = true },
            Sessions = [legacy],
            Secrets = new Dictionary<Guid, string> { [legacy.Id] = "key passphrase" },
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "legacy-target"));

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>());

        var imported = target.Sessions.Find(legacy.Id)!;
        var key = Assert.Single(target.SshKeys.Keys);
        Assert.Equal(key.Id, imported.PrivateKeyId);
        Assert.Null(imported.PrivateKeyPath);
        Assert.Equal(Path.GetFullPath(keyPath), key.Path);
        Assert.Equal("key passphrase", target.Credentials.ReadKey(key.Id));
        Assert.Null(target.Credentials.Read(legacy.Id));
    }

    [Fact]
    public void Import_WorkspacesGoThroughTheLiveStore()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Imported", Groups = [new WorkspaceGroup()] };
        var package = EmptyPackage() with
        {
            Workspaces = Encoding.UTF8.GetBytes(
                $"{{\"workspaces\":[{{\"id\":\"{workspace.Id}\",\"name\":\"Imported\",\"groups\":[{{\"tabs\":[],\"activeTabIndex\":0}}]}}]}}"),
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "live-workspace-target"));
        var live = new WorkspaceStore(Path.Combine(target.Directory, "workspaces.json"));
        live.Load();
        live.SaveAs("Existing", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>(), workspaceStore: live);

        Assert.Equal(workspace.Id, Assert.Single(live.Workspaces).Id);
    }

    [Fact]
    public void Import_UnreadableWorkspacesAreRefusedBeforeAnythingChanges()
    {
        var imported = Ssh("Would import", "would-import.example", "");
        var package = EmptyPackage() with
        {
            Sessions = [imported],
            Workspaces = Encoding.UTF8.GetBytes("{\"workspaces\":[]}"),
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "unreadable-workspace-target"));
        var workspacePath = Path.Combine(target.Directory, "workspaces.json");
        var seeded = new WorkspaceStore(workspacePath);
        seeded.Load();
        seeded.SaveAs("Existing", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });
        var before = File.ReadAllBytes(workspacePath);
        var live = new WorkspaceStore(workspacePath);
        using (new FileStream(workspacePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            live.Load();
        Assert.Equal(StoreLoadState.Unreadable, live.LoadState);

        Assert.Throws<StoreReadOnlyException>(() => SessionsBackup.Import(package, target.Directory,
            target.Sessions, target.Settings, target.KnownHosts, target.Highlights, target.SshKeys,
            target.Credentials, new Dictionary<Guid, BackupConflictResolution>(), workspaceStore: live));

        Assert.Empty(target.Sessions.Sessions);
        Assert.Equal(before, File.ReadAllBytes(workspacePath));
    }

    [Fact]
    public void Export_TakesWorkspacesFromTheStoreNotTheFile()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "workspace-memory-source"));
        var workspacePath = Path.Combine(source.Directory, "workspaces.json");
        var live = new WorkspaceStore(workspacePath);
        live.Load();
        var saved = live.SaveAs("Live", new WorkspaceLayout { Groups = [new WorkspaceGroup()] });
        // Damaged on disk after loading: a raw copy would make every backup unrestorable.
        File.WriteAllText(workspacePath, "{ damaged");

        var path = Path.Combine(_dir.FullName, "workspace-memory.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions(), workspaces: live);

        var package = SessionsBackup.Read(path);
        Assert.Equal(saved.Id, Assert.Single(WorkspaceStore.ParsePayload(package.Workspaces!).Workspaces!).Id);
    }

    [Fact]
    public void Export_EmptyWorkspaceStoreLeavesWorkspacesOutOfTheBackup()
    {
        var source = CreateStores(Path.Combine(_dir.FullName, "workspace-empty-source"));
        var live = new WorkspaceStore(Path.Combine(source.Directory, "workspaces.json"));
        live.Load();
        var path = Path.Combine(_dir.FullName, "workspace-empty.reseshbackup");
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials,
            new BackupExportOptions(), workspaces: live);

        Assert.Null(SessionsBackup.Read(path).Workspaces);
    }

    [Theory]
    [InlineData("settings.json", "{\"pinnedSessionIds\":null}")]
    [InlineData("known_hosts.json", "{\"host:22\":null}")]
    [InlineData("highlights.json", "{\"customRules\":[null]}")]
    [InlineData("identities.json", "[null]")]
    [InlineData("identities.json", "[{\"id\":\"6f1c1c1e-6d47-4b8e-9a53-7d41f1f3a001\",\"name\":null}]")]
    [InlineData("ssh-keys.json", "[{\"id\":\"6f1c1c1e-6d47-4b8e-9a53-7d41f1f3a002\",\"name\":\"k\",\"path\":null}]")]
    [InlineData("workspaces.json", "{\"workspaces\":[null]}")]
    public void Read_RejectsDataItsStoreWouldRefuseToLoad(string entry, string json)
    {
        var path = Path.Combine(_dir.FullName, "invalid-" + Guid.NewGuid().ToString("N") + ".reseshbackup");
        var source = CreateStores(Path.Combine(_dir.FullName, "invalid-source-" + Guid.NewGuid().ToString("N")));
        SessionsBackup.Export(path, source.Directory, source.Sessions, source.Settings,
            source.KnownHosts, source.Highlights, source.SshKeys, source.Credentials, new BackupExportOptions());
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            archive.GetEntry(entry)?.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
            writer.Write(json);
        }

        Assert.Throws<InvalidDataException>(() => SessionsBackup.Read(path));
    }

    [Fact]
    public void Import_ReadOnlyStoreIsRefusedBeforeAnythingChanges()
    {
        var imported = Ssh("Would import", "would-import.example", "");
        var package = EmptyPackage() with
        {
            Sessions = [imported],
            KnownHosts = new Dictionary<string, KnownHostEntry> { ["would-import.example:22"] = new("ssh-ed25519", "abc") },
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "readonly-highlights-target"));
        var highlightsPath = Path.Combine(target.Directory, "highlights.json");
        target.Highlights.MergeBackup(new HighlightBackupData { DisabledRules = ["seed"] });
        var highlights = new HighlightsStore(highlightsPath);
        using (new FileStream(highlightsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            highlights.Load();
        Assert.Equal(StoreLoadState.Unreadable, highlights.LoadState);

        Assert.Throws<StoreReadOnlyException>(() => SessionsBackup.Import(package, target.Directory,
            target.Sessions, target.Settings, target.KnownHosts, highlights, target.SshKeys,
            target.Credentials, new Dictionary<Guid, BackupConflictResolution>()));

        Assert.Empty(target.Sessions.Sessions);
        Assert.Empty(target.KnownHosts.Entries);
    }

    [Fact]
    public void Import_TooLongSecretIsRefusedBeforeAnythingChanges()
    {
        var imported = Ssh("Would import", "would-import.example", "");
        var package = EmptyPackage() with
        {
            Sessions = [imported],
            Secrets = new Dictionary<Guid, string> { [imported.Id] = new('x', CredentialStoreException.MaxSecretLength + 1) },
        };
        var target = CreateStores(Path.Combine(_dir.FullName, "long-secret-target"));

        Assert.Throws<CredentialStoreException>(() => SessionsBackup.Import(package, target.Directory,
            target.Sessions, target.Settings, target.KnownHosts, target.Highlights, target.SshKeys,
            target.Credentials, new Dictionary<Guid, BackupConflictResolution>()));

        Assert.Empty(target.Sessions.Sessions);
    }

    [Fact]
    public void Import_IconsLeaveNoTemporaryOrBackupFiles()
    {
        var target = CreateStores(Path.Combine(_dir.FullName, "icon-target"));
        var icons = Path.Combine(target.Directory, "icons");
        Directory.CreateDirectory(icons);
        File.WriteAllText(Path.Combine(icons, "lab.svg"), "<svg old/>");
        var package = EmptyPackage() with
        {
            Icons = new Dictionary<string, byte[]> { ["lab.svg"] = Encoding.UTF8.GetBytes("<svg new/>") },
        };

        SessionsBackup.Import(package, target.Directory, target.Sessions, target.Settings,
            target.KnownHosts, target.Highlights, target.SshKeys, target.Credentials,
            new Dictionary<Guid, BackupConflictResolution>());

        Assert.Equal("<svg new/>", File.ReadAllText(Path.Combine(icons, "lab.svg")));
        Assert.Equal(["lab.svg"], Directory.GetFiles(icons).Select(Path.GetFileName));
    }

    private static BackupPackage EmptyPackage(int schemaVersion = SessionsBackup.CurrentSchemaVersion) => new()
    {
        Manifest = new BackupManifest { SchemaVersion = schemaVersion },
        Sessions = [],
        Folders = [],
        LocalFolders = [],
        Settings = new AppSettings(),
        KnownHosts = new Dictionary<string, KnownHostEntry>(),
        Highlights = new HighlightBackupData(),
        Icons = new Dictionary<string, byte[]>(),
        Secrets = new Dictionary<Guid, string>(),
        SshKeys = [],
        KeySecrets = new Dictionary<Guid, string>(),
    };

    public void Dispose() => _dir.Delete(recursive: true);

    private static Session Ssh(string name, string host, string folder) => new()
    {
        Name = name,
        Host = host,
        Username = "root",
        FolderPath = folder,
    };

    private static TestStores CreateStores(string directory)
    {
        Directory.CreateDirectory(directory);
        var sessions = new SessionStore(Path.Combine(directory, "sessions.json"));
        sessions.Load();
        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        settings.Load();
        var knownHosts = new KnownHostsStore(Path.Combine(directory, "known_hosts.json"));
        knownHosts.Load();
        var highlights = new HighlightsStore(Path.Combine(directory, "highlights.json"));
        highlights.Load();
        var sshKeys = new SshKeyStore(Path.Combine(directory, "ssh-keys.json"));
        sshKeys.Load();
        return new TestStores(directory, sessions, settings, knownHosts, highlights, sshKeys, new FakeCredentials());
    }

    private sealed record TestStores(
        string Directory,
        SessionStore Sessions,
        SettingsStore Settings,
        KnownHostsStore KnownHosts,
        HighlightsStore Highlights,
        SshKeyStore SshKeys,
        FakeCredentials Credentials);

    private sealed class FakeCredentials : ICredentialService
    {
        private readonly Dictionary<Guid, string> _secrets = [];
        private readonly Dictionary<Guid, string> _keySecrets = [];
        public string? Read(Guid sessionId) => _secrets.GetValueOrDefault(sessionId);
        public void Write(Guid sessionId, string secret) => _secrets[sessionId] = secret;
        public void Delete(Guid sessionId) => _secrets.Remove(sessionId);
        public string? ReadKey(Guid keyId) => _keySecrets.GetValueOrDefault(keyId);
        public void WriteKey(Guid keyId, string secret) => _keySecrets[keyId] = secret;
        public void DeleteKey(Guid keyId) => _keySecrets.Remove(keyId);
        public string? ReadIdentity(Guid identityId) => _secrets.GetValueOrDefault(identityId);
        public void WriteIdentity(Guid identityId, string secret) => _secrets[identityId] = secret;
    }
}
