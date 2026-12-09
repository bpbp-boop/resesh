using Microsoft.Data.Sqlite;
using Resesh.Core.History;
using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.Core.Tests;

public sealed class StoreEventLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"resesh-store-lock-{Guid.NewGuid():N}");

    public StoreEventLockTests()
    {
        Directory.CreateDirectory(_dir);
    }

    [Fact]
    public void SessionStore_RaisesChangedOutsideLock()
    {
        var store = new SessionStore(Path.Combine(_dir, "sessions.json"));
        store.Load();
        var observedCount = 0;
        store.Changed += () =>
        {
            // A subscriber blocking on another thread that reads the store deadlocks if _gate is still held.
            var readTask = Task.Run(() => store.Sessions.Count);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "SessionStore.Changed fired while holding its lock.");
            observedCount = readTask.Result;
        };

        store.Add(new Session { Name = "alpha", Host = "10.0.0.1", Username = "ops" });
        Assert.Equal(1, observedCount);
    }

    [Fact]
    public void WorkspaceStore_RaisesChangedOutsideLock()
    {
        var store = new WorkspaceStore(Path.Combine(_dir, "workspaces.json"));
        store.Load();
        var observedCount = 0;
        store.Changed += () =>
        {
            var readTask = Task.Run(() => store.Workspaces.Count);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "WorkspaceStore.Changed fired while holding its lock.");
            observedCount = readTask.Result;
        };

        store.SaveAs("Ops", new WorkspaceLayout());
        Assert.Equal(1, observedCount);
    }

    [Fact]
    public void HighlightsStore_RaisesChangedOutsideLock()
    {
        var store = new HighlightsStore(Path.Combine(_dir, "highlights.json"));
        store.Load();
        var observedCount = 0;
        store.Changed += () =>
        {
            var readTask = Task.Run(() => store.AllRules.Count);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "HighlightsStore.Changed fired while holding its lock.");
            observedCount = readTask.Result;
        };

        store.SaveCustom(new HighlightRule
        {
            Id = "custom-lock-test",
            Name = "Lock Test",
            Pattern = "ERROR",
            Color = "#FF0000",
        });
        Assert.True(observedCount > 0);
    }

    [Fact]
    public void IdentityStore_RaisesChangedOutsideLock()
    {
        var store = new IdentityStore(Path.Combine(_dir, "identities.json"));
        store.Load();
        var observedCount = 0;
        store.Changed += () =>
        {
            var readTask = Task.Run(() => store.Identities.Count);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "IdentityStore.Changed fired while holding its lock.");
            observedCount = readTask.Result;
        };

        store.Add(new Identity { Name = "ops", Username = "ops" });
        Assert.Equal(1, observedCount);
    }

    [Fact]
    public void SettingsStore_RaisesChangedOutsideLock()
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        store.Load();
        var observed = false;
        store.Changed += (_, _) =>
        {
            var readTask = Task.Run(() => store.Current.FontSize);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "SettingsStore.Changed fired while holding its lock.");
            observed = readTask.Result == 16;
        };

        store.Save(store.Current with { FontSize = 16 });
        Assert.True(observed);
    }

    [Fact]
    public void SshKeyStore_RaisesChangedOutsideLock()
    {
        var store = new SshKeyStore(Path.Combine(_dir, "ssh-keys.json"));
        store.Load();
        var observedCount = 0;
        store.Changed += () =>
        {
            var readTask = Task.Run(() => store.Keys.Count);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "SshKeyStore.Changed fired while holding its lock.");
            observedCount = readTask.Result;
        };

        store.RegisterExternal(Path.Combine(_dir, "id_ed25519"), "Test Key", allowMissing: true);
        Assert.Equal(1, observedCount);
    }

    [Fact]
    public void CommandHistoryStore_RaisesChangedOutsideLock()
    {
        var store = new CommandHistoryStore(Path.Combine(_dir, "history"));
        var observedCount = 0;
        store.Changed += () =>
        {
            var readTask = Task.Run(() => store.Summary().Count);
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(5)), "CommandHistoryStore.Changed fired while holding its lock.");
            observedCount = readTask.Result;
        };

        store.Append(new CommandHistoryEntry { Command = "ls -la", SessionName = "alpha", Target = "10.0.0.1" });
        Assert.Equal(1, observedCount);
    }

    [Fact]
    public void EveryCoreStoreWithChangedEvent_IsCoveredHere()
    {
        var storesWithChanged = typeof(SessionStore).Assembly
            .GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false }
                && type.Name.EndsWith("Store", StringComparison.Ordinal)
                && type.GetEvent("Changed") is not null)
            .Select(type => type.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        string[] covered =
        [
            nameof(CommandHistoryStore),
            nameof(HighlightsStore),
            nameof(IdentityStore),
            nameof(SessionStore),
            nameof(SettingsStore),
            nameof(SshKeyStore),
            nameof(WorkspaceStore),
        ];
        Assert.Equal(covered, storesWithChanged);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
