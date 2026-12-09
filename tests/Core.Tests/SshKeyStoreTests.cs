using System.Security.Cryptography;
using Resesh.Core.Credentials;
using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.Core.Tests;

public sealed class SshKeyStoreTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ssh-key-store-test");

    [Fact]
    public void MergeImport_RoundTripsMetadataAndDeduplicatesFingerprint()
    {
        var path = Path.Combine(_dir.FullName, "ssh-keys.json");
        var store = new SshKeyStore(path);
        store.Load();
        var first = new SshKeyReference
        {
            Name = "Operations",
            Path = Path.Combine(_dir.FullName, "id_ed25519"),
            Algorithm = "ssh-ed25519",
            Fingerprint = "SHA256:test",
            IsEncrypted = true,
        };
        var duplicate = first with { Id = Guid.NewGuid(), Name = "Duplicate", Path = Path.Combine(_dir.FullName, "other") };

        var map = store.MergeImport([first, duplicate]);

        Assert.Equal(first.Id, map[first.Id]);
        Assert.Equal(first.Id, map[duplicate.Id]);
        Assert.Single(store.Keys);

        var reloaded = new SshKeyStore(path);
        reloaded.Load();
        var key = Assert.Single(reloaded.Keys);
        Assert.Equal("Operations", key.Name);
        Assert.Equal("SHA256:test", key.Fingerprint);
    }

    [Fact]
    public void MigrateLegacySessions_RegistersExternalPathAndCopiesPassphrase()
    {
        var sessions = new SessionStore(Path.Combine(_dir.FullName, "sessions.json"));
        sessions.Load();
        var legacy = new Session
        {
            Name = "Legacy",
            Host = "host.example",
            Username = "alice",
            AuthMethod = AuthMethod.PrivateKey,
            PrivateKeyPath = Path.Combine(_dir.FullName, "missing-key"),
            PassphraseRequired = true,
        };
        sessions.Add(legacy);
        var credentials = new FakeCredentials();
        credentials.Write(legacy.Id, "key passphrase");
        var keys = new SshKeyStore(Path.Combine(_dir.FullName, "ssh-keys.json"));
        keys.Load();

        Assert.Equal(1, keys.MigrateLegacySessions(sessions, credentials));

        var migrated = sessions.Find(legacy.Id)!;
        Assert.NotNull(migrated.PrivateKeyId);
        Assert.Null(migrated.PrivateKeyPath);
        Assert.False(migrated.PassphraseRequired);
        var key = Assert.Single(keys.Keys);
        Assert.Equal(Path.GetFullPath(legacy.PrivateKeyPath!), key.Path);
        Assert.Equal("key passphrase", credentials.ReadKey(key.Id));
        Assert.False(key.IsAvailable);
        // The passphrase lives with the key only; exports with secrets stop carrying it twice.
        Assert.Null(credentials.Read(legacy.Id));
    }

    [Fact]
    public void MigrateLegacySessions_KeyWithItsOwnPassphrase_DropsTheSessionsStaleCopies()
    {
        var sessions = new SessionStore(Path.Combine(_dir.FullName, "sessions.json"));
        sessions.Load();
        var keyPath = Path.Combine(_dir.FullName, "shared-key");
        var keys = new SshKeyStore(Path.Combine(_dir.FullName, "ssh-keys.json"));
        keys.Load();
        var key = keys.RegisterExternal(keyPath, allowMissing: true);
        var credentials = new FakeCredentials();
        credentials.WriteKey(key.Id, "current passphrase");
        var first = new Session { Name = "a", Host = "a", AuthMethod = AuthMethod.PrivateKey, PrivateKeyPath = keyPath };
        var second = new Session { Name = "b", Host = "b", AuthMethod = AuthMethod.PrivateKey, PrivateKeyPath = keyPath };
        sessions.AddMany([first, second]);
        credentials.Write(first.Id, "old passphrase");

        Assert.Equal(2, keys.MigrateLegacySessions(sessions, credentials));

        Assert.All(sessions.Sessions, session => Assert.Equal(key.Id, session.PrivateKeyId));
        Assert.Equal("current passphrase", credentials.ReadKey(key.Id));
        Assert.Null(credentials.Read(first.Id));
    }

    [Fact]
    public void MigrateLegacySessions_NoPassphraseAnywhere_LeavesCredentialsAlone()
    {
        var sessions = new SessionStore(Path.Combine(_dir.FullName, "sessions.json"));
        sessions.Load();
        var legacy = new Session
        {
            Name = "Plain",
            Host = "plain",
            AuthMethod = AuthMethod.PrivateKey,
            PrivateKeyPath = Path.Combine(_dir.FullName, "plain-key"),
        };
        sessions.Add(legacy);
        var keys = new SshKeyStore(Path.Combine(_dir.FullName, "ssh-keys.json"));
        keys.Load();
        var credentials = new FakeCredentials();

        Assert.Equal(1, keys.MigrateLegacySessions(sessions, credentials));
        Assert.Null(credentials.ReadKey(Assert.Single(keys.Keys).Id));
        Assert.Equal(0, keys.MigrateLegacySessions(sessions, credentials));
    }

    [Theory]
    [InlineData("register")]
    [InlineData("rename")]
    [InlineData("relocate")]
    [InlineData("validate")]
    [InlineData("remove")]
    [InlineData("merge")]
    public void FailedSave_DoesNotPublishOrLeakIntoNextSave(string mutation)
    {
        var path = Path.Combine(_dir.FullName, "ssh-keys.json");
        var keyPath = Path.Combine(_dir.FullName, "original-key");
        using var rsa = RSA.Create(2048);
        File.WriteAllText(keyPath, rsa.ExportRSAPrivateKeyPem());
        var relocatedPath = Path.Combine(_dir.FullName, "relocated-key");
        File.Copy(keyPath, relocatedPath);
        var store = new SshKeyStore(path);
        store.Load();
        SshKeyReference original;
        if (mutation == "validate")
        {
            original = new SshKeyReference { Name = "Original", Path = keyPath };
            store.MergeImport([original]);
        }
        else
            original = store.RegisterExternal(keyPath, "Original");
        var newPath = Path.Combine(_dir.FullName, "new-key");
        var rejected = new SshKeyReference { Name = "New", Path = newPath, Fingerprint = "SHA256:rejected" };
        var snapshot = store.Keys.ToArray();
        var saved = File.ReadAllText(path);
        Exception? failure;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failure = Record.Exception(() =>
            {
                switch (mutation)
                {
                    case "register": store.RegisterExternal(newPath, "New", allowMissing: true); break;
                    case "rename": store.Rename(original.Id, "Changed"); break;
                    case "relocate": store.Relocate(original.Id, relocatedPath); break;
                    case "validate": store.Validate(original.Id, null); break;
                    case "remove": store.Remove(original.Id); break;
                    case "merge":
                        store.MergeImport([rejected, new SshKeyReference
                        {
                            Name = "New",
                            Path = Path.Combine(_dir.FullName, "another-key"),
                            Fingerprint = "SHA256:also-rejected",
                        }]);
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(mutation));
                }
            });
        }

        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        Assert.Equal(snapshot, store.Keys.ToArray());
        Assert.Equal(original, store.Find(original.Id));
        Assert.Null(store.Find(rejected.Id));
        Assert.Equal(saved, File.ReadAllText(path));

        var intended = store.RegisterExternal(newPath, "New", allowMissing: true);
        Assert.Equal("New", intended.Name);
        Assert.Null(intended.Fingerprint);
        var reloaded = new SshKeyStore(path);
        reloaded.Load();
        Assert.Equal(new[] { intended, original }, reloaded.Keys.ToArray());
        Assert.Null(reloaded.Find(rejected.Id));
    }

    [Fact]
    public void FailedSave_AfterRecoveryPreservesBackupUntilSuccessfulSave()
    {
        var path = Path.Combine(_dir.FullName, "ssh-keys.json");
        var originalStore = new SshKeyStore(path);
        originalStore.Load();
        var original = originalStore.RegisterExternal(Path.Combine(_dir.FullName, "original-key"), "Original", allowMissing: true);
        originalStore.RegisterExternal(Path.Combine(_dir.FullName, "discarded-key"), "Discarded", allowMissing: true);
        var backup = File.ReadAllText(path + ".bak");
        File.WriteAllText(path, "{ unreadable");
        var store = new SshKeyStore(path);
        store.Load();
        Assert.NotNull(store.LoadWarning);
        Exception? failure;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            failure = Record.Exception(() => store.Rename(original.Id, "Rejected"));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        Assert.Equal(original, Assert.Single(store.Keys));
        Assert.Equal(backup, File.ReadAllText(path + ".bak"));

        store.Rename(original.Id, "Intended");
        Assert.Equal(backup, File.ReadAllText(path + ".bak"));
        var firstSuccessfulSave = File.ReadAllText(path);
        store.Rename(original.Id, "Next successful save");
        Assert.Equal(firstSuccessfulSave, File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public void ReturnedKeys_AreClonedSoCallerMutationsDoNotCorruptStore()
    {
        var path = Path.Combine(_dir.FullName, "clone-keys.json");
        var store = new SshKeyStore(path);
        store.Load();
        var registered = store.RegisterExternal(Path.Combine(_dir.FullName, "id_ed25519"), "Prod Key", allowMissing: true);

        registered.Name = "Tampered";
        var fromList = Assert.Single(store.Keys);
        Assert.Equal("Prod Key", fromList.Name);
        fromList.Name = "TamperedAgain";
        Assert.Equal("Prod Key", store.Find(registered.Id)!.Name);
    }

    [Theory]
    [InlineData("{\"keys\":[null]}")]
    [InlineData("{\"keys\":[{\"id\":\"6f1c1c1e-6d47-4b8e-9a53-7d41f1f3a002\",\"name\":null,\"path\":\"C:\\\\k\"}]}")]
    [InlineData("{\"keys\":[{\"id\":\"6f1c1c1e-6d47-4b8e-9a53-7d41f1f3a002\",\"name\":\"k\",\"path\":null}]}")]
    public void Load_InvalidKeyRecoversFromBackup(string invalid)
    {
        var path = Path.Combine(_dir.FullName, "ssh-keys.json");
        var good = new SshKeyStore(path);
        good.Load();
        var kept = good.RegisterExternal(Path.Combine(_dir.FullName, "first"), allowMissing: true);
        good.RegisterExternal(Path.Combine(_dir.FullName, "second"), allowMissing: true);
        File.WriteAllText(path, invalid);

        var store = new SshKeyStore(path);
        store.Load();

        Assert.Equal(StoreLoadState.RecoveredFromBackup, store.LoadState);
        Assert.Equal(kept.Id, Assert.Single(store.Keys).Id);
    }

    [Fact]
    public void Changes_AreAnnouncedAfterTheyAreSaved()
    {
        var path = Path.Combine(_dir.FullName, "ssh-keys.json");
        var store = new SshKeyStore(path);
        store.Load();
        var changes = 0;
        store.Changed += () =>
        {
            changes++;
            var reloaded = new SshKeyStore(path);
            reloaded.Load();
            Assert.Equal(store.Keys.ToArray(), reloaded.Keys.ToArray());
        };

        var key = store.RegisterExternal(Path.Combine(_dir.FullName, "id_ed25519"), allowMissing: true);
        store.RegisterExternal(key.Path, allowMissing: true); // already registered: no change
        store.Rename(key.Id, "Renamed");
        store.MergeImport([new SshKeyReference { Name = "Imported", Path = Path.Combine(_dir.FullName, "imported") }]);
        store.MergeImport([]); // nothing new: no change
        Assert.True(store.Remove(key.Id));
        Assert.False(store.Remove(key.Id));

        Assert.Equal(4, changes);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class FakeCredentials : ICredentialService
    {
        private readonly Dictionary<Guid, string> _sessions = [];
        private readonly Dictionary<Guid, string> _keys = [];
        public string? Read(Guid sessionId) => _sessions.GetValueOrDefault(sessionId);
        public void Write(Guid sessionId, string secret) => _sessions[sessionId] = secret;
        public void Delete(Guid sessionId) => _sessions.Remove(sessionId);
        public string? ReadKey(Guid keyId) => _keys.GetValueOrDefault(keyId);
        public void WriteKey(Guid keyId, string secret) => _keys[keyId] = secret;
        public void DeleteKey(Guid keyId) => _keys.Remove(keyId);
    }
}
