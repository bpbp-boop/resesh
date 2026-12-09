using System.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Resesh.Core.Local;
using Resesh.Core.Models;
using Resesh.Core.Search;
using Resesh.Core.Storage;

// The suite only runs on Windows (ConPTY, registry); silences CA1416 for the Windows-only APIs.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace Resesh.Core.Tests;

public class LocalShellDiscoveryTests
{
    [Fact]
    public void StableId_IsDeterministic_AndCaseInsensitive()
    {
        Assert.Equal(LocalShellDiscovery.StableId("pwsh"), LocalShellDiscovery.StableId("pwsh"));
        Assert.Equal(LocalShellDiscovery.StableId("PWSH"), LocalShellDiscovery.StableId("pwsh"));
        Assert.NotEqual(LocalShellDiscovery.StableId("pwsh"), LocalShellDiscovery.StableId("cmd"));
    }

    [Fact]
    public void Discover_FindsCommandPrompt_WithStableId()
    {
        // cmd.exe ships with Windows; its profile must always be discovered.
        var shells = LocalShellDiscovery.Discover();
        var cmd = shells.FirstOrDefault(s => s.Id == LocalShellDiscovery.StableId("cmd"));
        Assert.NotNull(cmd);
        Assert.Equal("Command Prompt", cmd.Name);
        Assert.EndsWith("cmd.exe", cmd.Target.Executable, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SyncBuiltIns_RenamesLegacyPowerShellLabel_AndPreservesUserEdit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sessions-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SessionStore(path);
            store.Load();
            var id = LocalShellDiscovery.StableId("powershell");
            store.Add(new Session
            {
                Id = id,
                Kind = SessionKind.Local,
                BuiltIn = true,
                Name = "Windows PowerShell",
                Local = new LocalTarget { Executable = "powershell.exe" },
            });

            LocalShellDiscovery.SyncBuiltIns(store);
            Assert.Equal("PowerShell 5.1", store.Find(id)!.Name);

            store.Update(store.Find(id)! with { Name = "My Legacy Shell" });
            LocalShellDiscovery.SyncBuiltIns(store);
            Assert.Equal("My Legacy Shell", store.Find(id)!.Name);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    [Fact]
    public void SyncBuiltIns_AddsOnce_AndPreservesUserEdits()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sessions-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SessionStore(path);
            store.Load();
            var available = LocalShellDiscovery.SyncBuiltIns(store);
            Assert.Contains(LocalShellDiscovery.StableId("cmd"), available);
            var count = store.Sessions.Count;

            // A user edit survives a re-sync (existing records are never overwritten).
            var cmd = store.Find(LocalShellDiscovery.StableId("cmd"))!;
            store.Update(cmd with { Name = "My Prompt" });
            LocalShellDiscovery.SyncBuiltIns(store);
            Assert.Equal(count, store.Sessions.Count);
            Assert.Equal("My Prompt", store.Find(cmd.Id)!.Name);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }
}

public class LocalTargetModelTests
{
    [Fact]
    public void PreV61Record_WithNoKind_LoadsAsSsh()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sessions-test-{Guid.NewGuid():N}.json");
        try
        {
            // Shape written by v1..v6.0: no kind, no local target.
            File.WriteAllText(path, """
                {
                  "sessions": [
                    {
                      "id": "11111111-1111-1111-1111-111111111111",
                      "name": "web-01",
                      "folderPath": "Prod",
                      "host": "web01.example.com",
                      "port": 22,
                      "username": "ops",
                      "authMethod": "password"
                    }
                  ],
                  "folders": [ "Prod" ]
                }
                """, Encoding.UTF8);
            var store = new SessionStore(path);
            store.Load();

            var session = Assert.Single(store.Sessions);
            Assert.Equal(SessionKind.Ssh, session.Kind);
            Assert.False(session.IsLocal);
            Assert.Null(session.Local);
            Assert.Equal("web01.example.com", session.Host);
            Assert.Equal(["Prod"], store.FoldersOf(SessionKind.Ssh));
            Assert.Empty(store.FoldersOf(SessionKind.Local));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    [Fact]
    public void LocalProfile_RoundTrips_ThroughTheStore()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sessions-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SessionStore(path);
            store.Load();
            var profile = new Session
            {
                Kind = SessionKind.Local,
                Name = "Dev Shell",
                FolderPath = "Tools",
                Local = new LocalTarget
                {
                    Executable = @"C:\Program Files\PowerShell\7\pwsh.exe",
                    Arguments = ["-NoLogo", "-WorkingDirectory", @"C:\repos"],
                    StartingDirectory = @"C:\repos",
                    Environment = new Dictionary<string, string> { ["FOO"] = "bar" },
                },
            };
            store.Add(profile);

            var reloaded = new SessionStore(path);
            reloaded.Load();
            var read = reloaded.Find(profile.Id)!;
            Assert.Equal(SessionKind.Local, read.Kind);
            Assert.True(read.IsLocal);
            Assert.Equal(profile.Local.Executable, read.Local!.Executable);
            Assert.Equal(profile.Local.Arguments, read.Local.Arguments);
            Assert.Equal(@"C:\repos", read.Local.StartingDirectory);
            Assert.Equal("bar", read.Local.Environment!["FOO"]);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    [Fact]
    public void LocalAndSshFolders_AreSeparateNamespaces()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sessions-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SessionStore(path);
            store.Load();
            store.CreateFolder("Tools", SessionKind.Ssh);
            store.CreateFolder("Tools", SessionKind.Local);
            store.Add(new Session { Kind = SessionKind.Local, Name = "P", FolderPath = "Tools" });
            store.Add(new Session { Kind = SessionKind.Ssh, Name = "S", FolderPath = "Tools", Host = "h" });

            // Renaming the local folder moves only the local profile.
            store.RenameFolder("Tools", "Shells", SessionKind.Local);
            Assert.Equal("Shells", store.Sessions.Single(s => s.IsLocal).FolderPath);
            Assert.Equal("Tools", store.Sessions.Single(s => !s.IsLocal).FolderPath);
            Assert.Contains("Shells", store.FoldersOf(SessionKind.Local));
            Assert.Contains("Tools", store.FoldersOf(SessionKind.Ssh));

            // Deleting the SSH folder removes only the SSH session.
            var removed = store.DeleteFolder("Tools", SessionKind.Ssh);
            Assert.Single(removed);
            Assert.False(removed[0].IsLocal);
            Assert.Single(store.Sessions);
            Assert.True(store.Sessions[0].IsLocal);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    [Fact]
    public void Search_MatchesLocalExecutable()
    {
        var profile = new Session
        {
            Kind = SessionKind.Local,
            Name = "Shell",
            Local = new LocalTarget { Executable = @"C:\Program Files\PowerShell\7\pwsh.exe" },
        };
        Assert.True(SessionSearch.Matches(profile, "pwsh"));
        Assert.False(SessionSearch.Matches(profile, "cmd"));
    }

    [Fact]
    public void Capabilities_FollowTargetKind()
    {
        var ssh = SessionCapabilities.For(new Session { Host = "h" });
        Assert.True(ssh.FilePane);
        Assert.True(ssh.RemoteFiles);
        Assert.True(ssh.HostKeys);
        Assert.True(ssh.RemoteSession);
        Assert.False(ssh.LocalWorkingFolder);
        Assert.Equal("Disconnect", ssh.StopVerb);
        Assert.Equal("Reconnect", ssh.StartAgainVerb);

        var local = SessionCapabilities.For(new Session { Kind = SessionKind.Local, Local = new LocalTarget() });
        Assert.True(local.FilePane);
        Assert.False(local.RemoteFiles);
        Assert.False(local.HostKeys);
        Assert.False(local.RemoteSession);
        Assert.True(local.LocalWorkingFolder);
        Assert.Equal("Stop", local.StopVerb);
        Assert.Equal("Restart", local.StartAgainVerb);
    }
}

public class LocalTerminalSessionTests
{
    [Fact]
    public async Task FailedJobAssignmentKillsTheSuspendedShellBeforeItCanRun()
    {
        var marker = Path.Combine(Path.GetTempPath(), "resesh-job-" + Guid.NewGuid().ToString("N"));
        using var local = new LocalTerminalSession((_, _) => false);
        try
        {
            var session = new Session
            {
                Kind = SessionKind.Local,
                Local = new LocalTarget
                {
                    Executable = @"%SystemRoot%\System32\cmd.exe",
                    Arguments = ["/c", $"echo started > \"{marker}\""],
                },
            };
            Assert.Throws<LocalSessionException>(() => local.Start(session, 80, 24));
            Assert.False(local.IsRunning);
            Assert.True(local.ProcessId > 0);
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(local.ProcessId);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (ArgumentException) { } // already gone
            Assert.False(File.Exists(marker));
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Fact]
    public void Quote_FollowsWindowsArgumentRules()
    {
        Assert.Equal("plain", LocalTerminalSession.Quote("plain"));
        Assert.Equal("\"two words\"", LocalTerminalSession.Quote("two words"));
        Assert.Equal("\"\"", LocalTerminalSession.Quote(""));
        Assert.Equal("\"a\\\"b\"", LocalTerminalSession.Quote("a\"b"));
        // No quoting needed → backslashes pass through untouched.
        Assert.Equal(@"trailing\\", LocalTerminalSession.Quote(@"trailing\\"));
        // Quoted (has a space) → backslashes before the closing quote must double.
        Assert.Equal("\"a b\\\\\"", LocalTerminalSession.Quote("a b\\"));
        Assert.Equal(@"C:\no\spaces.exe", LocalTerminalSession.Quote(@"C:\no\spaces.exe"));
    }

    [Fact]
    public async Task Start_RunsProcess_CapturesOutput_AndReportsExit()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "test",
            Local = new LocalTarget
            {
                Executable = @"%SystemRoot%\System32\cmd.exe",
                Arguments = ["/c", "echo conpty-roundtrip"],
            },
        };

        using var local = new LocalTerminalSession();
        var output = new StringBuilder();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.OutputReceived += data => { lock (output) output.Append(Encoding.UTF8.GetString(data)); };
        local.Exited += code => exited.TrySetResult(code);

        local.Start(session, 80, 24);
        Assert.True(local.ProcessId > 0);

        var code = await exited.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, code);
        // Give the pipe reader a beat to drain the tail of the output.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (output)
            {
                if (output.ToString().Contains("conpty-roundtrip"))
                    return;
            }
            await Task.Delay(100);
        }
        lock (output)
            Assert.Contains("conpty-roundtrip", output.ToString());
    }

    [Fact]
    public async Task CurrentDirectory_FollowsInteractiveCmdChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "resesh-cwd-" + Guid.NewGuid().ToString("N"));
        var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        using var local = new LocalTerminalSession();
        try
        {
            var session = new Session
            {
                Kind = SessionKind.Local,
                Name = "cwd-test",
                Local = new LocalTarget
                {
                    Executable = @"%SystemRoot%\System32\cmd.exe",
                    StartingDirectory = root,
                },
            };
            local.Start(session, 80, 24);

            Assert.Equal(root, local.TryGetCurrentDirectory(), ignoreCase: true);
            local.Write(Encoding.UTF8.GetBytes($"cd /d \"{child}\"\r"));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline &&
                   !string.Equals(local.TryGetCurrentDirectory(), child, StringComparison.OrdinalIgnoreCase))
                await Task.Delay(50);

            Assert.Equal(child, local.TryGetCurrentDirectory(), ignoreCase: true);
        }
        finally
        {
            local.Stop();
            await Task.Delay(100);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Stop_KillsTheProcessTree_WithoutRaisingExited()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "test",
            Local = new LocalTarget { Executable = @"%SystemRoot%\System32\cmd.exe" }, // interactive: stays alive
        };

        var local = new LocalTerminalSession();
        var exitedRaised = false;
        local.Exited += _ => exitedRaised = true;
        local.Start(session, 80, 24);
        var pid = local.ProcessId;
        Assert.True(local.IsRunning);

        local.Stop();

        // The job object kill is synchronous; the process must be gone (or a zombie with no live handle).
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                if (p.HasExited)
                    break;
            }
            catch (ArgumentException)
            {
                break; // no such process — it was killed
            }
            await Task.Delay(100);
        }
        Assert.False(exitedRaised); // a user-initiated stop is reported by the caller, not the backend
    }

    [Fact]
    public async Task Stop_PreservesTheProcessHandleUntilItsLastReaderFinishes()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "handle-lifetime-test",
            Local = new LocalTarget { Executable = @"%SystemRoot%\System32\cmd.exe" },
        };
        using var local = new LocalTerminalSession();
        var exitCount = 0;
        local.Exited += _ => Interlocked.Increment(ref exitCount);
        local.Start(session, 80, 24);
        Assert.NotNull(local.TryGetCurrentDirectory());

        // Hold the same lifetime reference a cwd query uses across Stop. Let the real
        // waiter finish too: neither owner may close a handle still used by this reader.
        var process = Assert.IsType<SafeProcessHandle>(typeof(LocalTerminalSession)
            .GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(local));
        var waiter = Assert.IsType<Thread>(typeof(LocalTerminalSession)
            .GetField("_exitThread", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(local));
        var pinned = false;
        process.DangerousAddRef(ref pinned);
        try
        {
            var handle = process.DangerousGetHandle();
            local.Stop();
            Assert.False(local.IsRunning);
            Assert.Null(local.TryGetCurrentDirectory());
            Assert.True(await Task.Run(() => waiter.Join(TimeSpan.FromSeconds(10))));
            Assert.True(GetExitCodeProcess(handle, out var code));
            Assert.Equal(1u, code);
            Assert.Equal(0, Volatile.Read(ref exitCount));
        }
        finally
        {
            if (pinned)
                process.DangerousRelease();
        }
        Assert.True(process.IsClosed);
    }

    [Fact]
    public async Task CurrentDirectory_CanBeQueriedConcurrentlyWithStop()
    {
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        using var local = new LocalTerminalSession();
        local.Start(new Session
        {
            Kind = SessionKind.Local,
            Name = "cwd-stop-race-test",
            Local = new LocalTarget
            {
                Executable = @"%SystemRoot%\System32\cmd.exe",
                StartingDirectory = directory,
            },
        }, 80, 24);
        using var started = new ManualResetEventSlim();
        var reader = Task.Run(() =>
        {
            started.Set();
            for (var i = 0; i < 500; i++)
            {
                var path = local.TryGetCurrentDirectory();
                if (path is not null)
                    Assert.Equal(Path.TrimEndingDirectorySeparator(directory), path, ignoreCase: true);
            }
        });
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        local.Stop();
        await reader.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(local.TryGetCurrentDirectory());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [Fact]
    public void Start_MissingExecutable_ThrowsLocalSessionException()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "test",
            Local = new LocalTarget { Executable = @"C:\definitely\not\a\real\shell-xyz.exe" },
        };
        using var local = new LocalTerminalSession();
        Assert.Throws<LocalSessionException>(() => local.Start(session, 80, 24));
    }

    [Fact]
    public void Start_MissingStartingDirectory_ThrowsWithClearMessage()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "test",
            Local = new LocalTarget
            {
                Executable = @"%SystemRoot%\System32\cmd.exe",
                StartingDirectory = @"C:\definitely\not\a\real\dir-xyz",
            },
        };
        using var local = new LocalTerminalSession();
        var ex = Assert.Throws<LocalSessionException>(() => local.Start(session, 80, 24));
        Assert.Contains("Starting directory", ex.Message);
    }

    [Fact]
    public void MergeEnvironment_DefaultsOsc7501OverridesWithoutClobberingUserOrProfileChoices()
    {
        var defaults = LocalTerminalSession.MergeEnvironment(
            overrides: null,
            inherited: new Dictionary<string, string> { ["PATH"] = @"C:\Windows" });
        Assert.Equal("on", defaults["AGY_CLI_OSC7501"]);
        Assert.Equal("1", defaults["PI_PROGRAM_STATUS"]);
        Assert.Equal("1", defaults["QODER_PROGRAM_STATUS"]);

        // An inherited opt-out from the user's Windows environment survives untouched.
        var inheritedOptOut = LocalTerminalSession.MergeEnvironment(
            overrides: null,
            inherited: new Dictionary<string, string>
            {
                ["AGY_CLI_OSC7501"] = "off",
                ["PI_PROGRAM_STATUS"] = "0",
            });
        Assert.Equal("off", inheritedOptOut["AGY_CLI_OSC7501"]);
        Assert.Equal("0", inheritedOptOut["PI_PROGRAM_STATUS"]);
        Assert.Equal("1", inheritedOptOut["QODER_PROGRAM_STATUS"]);

        // Profile overrides can replace or clear any default.
        var profileOverride = LocalTerminalSession.MergeEnvironment(
            overrides: new Dictionary<string, string>
            {
                ["AGY_CLI_OSC7501"] = "off",
                ["PI_PROGRAM_STATUS"] = "",
            },
            inherited: new Dictionary<string, string>());
        Assert.Equal("off", profileOverride["AGY_CLI_OSC7501"]);
        Assert.False(profileOverride.ContainsKey("PI_PROGRAM_STATUS"));
        Assert.Equal("1", profileOverride["QODER_PROGRAM_STATUS"]);
    }

    [Fact]
    public async Task Start_DefaultCmdProfileReceivesConPtyOsc7501Defaults()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "osc7501-env-test",
            ShellIntegration = ShellIntegrationMode.Disabled,
            Local = new LocalTarget
            {
                Executable = @"%SystemRoot%\System32\cmd.exe",
                Arguments = ["/c", "echo %AGY_CLI_OSC7501%:%PI_PROGRAM_STATUS%:%QODER_PROGRAM_STATUS%"],
            },
        };

        using var local = new LocalTerminalSession();
        var output = new StringBuilder();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.OutputReceived += data => { lock (output) output.Append(Encoding.UTF8.GetString(data)); };
        local.Exited += code => exited.TrySetResult(code);

        local.Start(session, 80, 24);
        Assert.Equal(0, await exited.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        var expected = string.Join(':',
            Environment.GetEnvironmentVariable("AGY_CLI_OSC7501") ?? "on",
            Environment.GetEnvironmentVariable("PI_PROGRAM_STATUS") ?? "1",
            Environment.GetEnvironmentVariable("QODER_PROGRAM_STATUS") ?? "1");
        lock (output)
            Assert.Contains(expected, output.ToString());
    }
}
