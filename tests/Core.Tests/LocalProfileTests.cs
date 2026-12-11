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
    public void MergeEnvironment_DefaultsOsc7501OverridesOnlyOnInboxConPtyFallback()
    {
        // Under sideloaded OpenConsole.exe, OSC 7501 probing works natively so no tool-specific
        // env overrides are injected unless inherited or set on the profile.
        var native = LocalTerminalSession.MergeEnvironment(
            overrides: null,
            inherited: new Dictionary<string, string> { ["PATH"] = @"C:\Windows" },
            includeInboxOsc7501Defaults: false);
        Assert.False(native.ContainsKey("AGY_CLI_OSC7501"));
        Assert.False(native.ContainsKey("PI_PROGRAM_STATUS"));
        Assert.False(native.ContainsKey("QODER_PROGRAM_STATUS"));

        // On inbox ConPTY fallback, documented overrides default without clobbering user/profile choices.
        var fallback = LocalTerminalSession.MergeEnvironment(
            overrides: null,
            inherited: new Dictionary<string, string> { ["PATH"] = @"C:\Windows" },
            includeInboxOsc7501Defaults: true);
        Assert.Equal("on", fallback["AGY_CLI_OSC7501"]);
        Assert.Equal("1", fallback["PI_PROGRAM_STATUS"]);
        Assert.Equal("1", fallback["QODER_PROGRAM_STATUS"]);

        var inheritedOptOut = LocalTerminalSession.MergeEnvironment(
            overrides: null,
            inherited: new Dictionary<string, string>
            {
                ["AGY_CLI_OSC7501"] = "off",
                ["PI_PROGRAM_STATUS"] = "0",
            },
            includeInboxOsc7501Defaults: true);
        Assert.Equal("off", inheritedOptOut["AGY_CLI_OSC7501"]);
        Assert.Equal("0", inheritedOptOut["PI_PROGRAM_STATUS"]);
        Assert.Equal("1", inheritedOptOut["QODER_PROGRAM_STATUS"]);

        var profileOverride = LocalTerminalSession.MergeEnvironment(
            overrides: new Dictionary<string, string>
            {
                ["AGY_CLI_OSC7501"] = "off",
                ["PI_PROGRAM_STATUS"] = "",
            },
            inherited: new Dictionary<string, string>(),
            includeInboxOsc7501Defaults: true);
        Assert.Equal("off", profileOverride["AGY_CLI_OSC7501"]);
        Assert.False(profileOverride.ContainsKey("PI_PROGRAM_STATUS"));
        Assert.Equal("1", profileOverride["QODER_PROGRAM_STATUS"]);
    }

    [Fact]
    public async Task Start_SideloadedOpenConsole_RoundTripsOsc7501ProbeAndReply()
    {
        Assert.True(LocalTerminalSession.HasSideloadedConPty);

        var resultPath = Path.Combine(Path.GetTempPath(), $"resesh-osc7501-{Guid.NewGuid():N}.bin");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"resesh-osc7501-{Guid.NewGuid():N}.ps1");
        var expectedReply = "\x1b]7501;?:states=idle,working,blocked,done,error\x1b\\\x1b[?62;22c";
        try
        {
            // Uses the same Win32 raw VT stdin mode (ENABLE_VIRTUAL_TERMINAL_INPUT) that
            // Node/Bun/Rust/Go TUI agents use when probing OSC 7501 ; ? + DA1.
            File.WriteAllText(scriptPath, """
                param([string]$OutPath)
                Add-Type -TypeDefinition @"
                using System;
                using System.IO;
                using System.Runtime.InteropServices;
                using System.Text;
                public static class VtProbe {
                    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GetStdHandle(int n);
                    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetConsoleMode(IntPtr h, out uint m);
                    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetConsoleMode(IntPtr h, uint m);
                    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(IntPtr h, byte[] b, uint n, out uint w, IntPtr o);
                    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] b, uint n, out uint r, IntPtr o);
                    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
                    public static void Run(string outPath) {
                        var hIn = GetStdHandle(-10);
                        var hOut = GetStdHandle(-11);
                        uint outMode;
                        GetConsoleMode(hOut, out outMode);
                        SetConsoleMode(hIn, 0x0200u); // ENABLE_VIRTUAL_TERMINAL_INPUT
                        SetConsoleMode(hOut, outMode | 0x0004u | 0x0008u);
                        var probe = Encoding.UTF8.GetBytes("PROBE_READY\r\n\x1b]7501;?\x1b\\\x1b[cPROBE_SENT\r\n");
                        uint written;
                        WriteFile(hOut, probe, (uint)probe.Length, out written, IntPtr.Zero);
                        var ms = new MemoryStream();
                        var buf = new byte[1024];
                        var deadline = Environment.TickCount + 8000;
                        while (Environment.TickCount < deadline) {
                            if (WaitForSingleObject(hIn, 100) != 0) continue;
                            uint read;
                            if (!ReadFile(hIn, buf, (uint)buf.Length, out read, IntPtr.Zero) || read == 0) break;
                            ms.Write(buf, 0, (int)read);
                            if (Encoding.UTF8.GetString(ms.ToArray()).Contains("<DONE>")) break;
                        }
                        File.WriteAllBytes(outPath, ms.ToArray());
                    }
                }
                "@
                [VtProbe]::Run($OutPath)
                """, Encoding.UTF8);

            var session = new Session
            {
                Kind = SessionKind.Local,
                Name = "openconsole-osc7501-roundtrip",
                ShellIntegration = ShellIntegrationMode.Disabled,
                Local = new LocalTarget
                {
                    Executable = @"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe",
                    Arguments = ["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, resultPath],
                },
            };

            using var local = new LocalTerminalSession();
            var output = new StringBuilder();
            var answeredStartupDa1 = 0;
            var answeredProbe = 0;
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            local.OutputReceived += data =>
            {
                string snapshot;
                lock (output)
                {
                    output.Append(Encoding.UTF8.GetString(data));
                    snapshot = output.ToString();
                }

                // Answer OpenConsole.exe's startup DA1 (\e[c) the same way libghostty-vt does.
                var preChild = snapshot.Split("PROBE_READY", 2)[0];
                if (preChild.Contains("\x1b[c", StringComparison.Ordinal) &&
                    Interlocked.Exchange(ref answeredStartupDa1, 1) == 0)
                {
                    local.Write(Encoding.UTF8.GetBytes("\x1b[?62;22c"));
                }

                if (snapshot.Contains("PROBE_SENT", StringComparison.Ordinal) &&
                    Interlocked.Exchange(ref answeredProbe, 1) == 0)
                {
                    local.Write(Encoding.UTF8.GetBytes(expectedReply + "<DONE>"));
                }
            };
            local.Exited += code => exited.TrySetResult(code);

            local.Start(session, 80, 24);
            Assert.True(local.UsingSideloadedConPty);

            Assert.Equal(0, await exited.Task.WaitAsync(TimeSpan.FromSeconds(30)));

            string capturedOutbound;
            lock (output)
                capturedOutbound = output.ToString();
            var childOutbound = capturedOutbound.Split("PROBE_READY", 2)[1];
            Assert.Contains("\x1b]7501;?\x1b\\", childOutbound, StringComparison.Ordinal);
            Assert.Contains("\x1b[c", childOutbound, StringComparison.Ordinal);

            Assert.True(File.Exists(resultPath), "Probe child did not write its received stdin.");
            var received = Encoding.UTF8.GetString(File.ReadAllBytes(resultPath));
            Assert.Contains(expectedReply, received, StringComparison.Ordinal);
        }
        finally
        {
            try { File.Delete(resultPath); } catch { }
            try { File.Delete(scriptPath); } catch { }
        }
    }

    [Fact]
    public async Task Start_SideloadedOpenConsole_EmitsMode9001AndDeliversWin32KeyRecords()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var scriptPath = Path.Combine(Path.GetTempPath(), $"resesh-win32-input-{Guid.NewGuid():N}.ps1");
        var resultPath = Path.Combine(Path.GetTempPath(), $"resesh-win32-input-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(scriptPath, """
                param([string]$OutPath)
                Add-Type -TypeDefinition @"
                using System;
                using System.Collections.Generic;
                using System.IO;
                using System.Runtime.InteropServices;

                public static class Win32InputProbe
                {
                    [StructLayout(LayoutKind.Explicit)]
                    struct INPUT_RECORD
                    {
                        [FieldOffset(0)] public ushort EventType;
                        [FieldOffset(4)] public int bKeyDown;
                        [FieldOffset(8)] public ushort wRepeatCount;
                        [FieldOffset(10)] public ushort wVirtualKeyCode;
                        [FieldOffset(12)] public ushort wVirtualScanCode;
                        [FieldOffset(14)] public ushort UnicodeChar;
                        [FieldOffset(16)] public uint dwControlKeyState;
                    }

                    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int nStdHandle);
                    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr h, uint mode);
                    [DllImport("kernel32.dll")] static extern bool ReadConsoleInputW(IntPtr h, [Out] INPUT_RECORD[] buf, uint len, out uint read);
                    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);

                    public static void Run(string outPath)
                    {
                        var hIn = GetStdHandle(-10);
                        SetConsoleMode(hIn, 0x0080u); // ENABLE_EXTENDED_FLAGS (no VT input: raw Win32 KEY_EVENT_RECORDs)
                        Console.WriteLine("WIN32_READY");
                        Console.Out.Flush();
                        var lines = new List<string>();
                        var buf = new INPUT_RECORD[16];
                        var deadline = Environment.TickCount + 8000;
                        while (Environment.TickCount < deadline && lines.Count < 4)
                        {
                            if (WaitForSingleObject(hIn, 200) != 0)
                                continue;
                            uint count;
                            if (!ReadConsoleInputW(hIn, buf, (uint)buf.Length, out count))
                                break;
                            for (uint i = 0; i < count; i++)
                            {
                                if (buf[i].EventType != 1) // KEY_EVENT
                                    continue;
                                lines.Add(string.Format("{0};{1};{2};{3};{4}",
                                    buf[i].wVirtualKeyCode,
                                    buf[i].wVirtualScanCode,
                                    buf[i].UnicodeChar,
                                    buf[i].bKeyDown != 0 ? 1 : 0,
                                    buf[i].dwControlKeyState));
                            }
                        }
                        File.WriteAllLines(outPath, lines);
                    }
                }
                "@
                [Win32InputProbe]::Run($OutPath)
                """, Encoding.UTF8);

            var session = new Session
            {
                Kind = SessionKind.Local,
                Name = "openconsole-win32-input",
                ShellIntegration = ShellIntegrationMode.Disabled,
                Local = new LocalTarget
                {
                    Executable = @"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe",
                    Arguments = ["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, resultPath],
                },
            };

            using var local = new LocalTerminalSession();
            var output = new StringBuilder();
            var answeredStartupDa1 = 0;
            var sentKeys = 0;
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            local.OutputReceived += data =>
            {
                string snapshot;
                lock (output)
                {
                    output.Append(Encoding.UTF8.GetString(data));
                    snapshot = output.ToString();
                }

                var preChild = snapshot.Split("WIN32_READY", 2)[0];
                if (preChild.Contains("\x1b[c", StringComparison.Ordinal) &&
                    Interlocked.Exchange(ref answeredStartupDa1, 1) == 0)
                {
                    local.Write(Encoding.UTF8.GetBytes("\x1b[?62;22c"));
                }

                if (snapshot.Contains("WIN32_READY", StringComparison.Ordinal) &&
                    Interlocked.Exchange(ref sentKeys, 1) == 0)
                {
                    // Shift+Enter press+release and Ctrl+Backspace press+release as libghostty-vt encodes them.
                    local.Write(Encoding.ASCII.GetBytes(
                        "\x1b[13;28;13;1;16;1_\x1b[13;28;13;0;16;1_" +
                        "\x1b[8;14;127;1;8;1_\x1b[8;14;127;0;8;1_"));
                }
            };
            local.Exited += code => exited.TrySetResult(code);

            local.Start(session, 80, 24);
            Assert.True(local.UsingSideloadedConPty);
            Assert.Equal(0, await exited.Task.WaitAsync(TimeSpan.FromSeconds(30)));

            string capturedOutbound;
            lock (output)
                capturedOutbound = output.ToString();
            Assert.Contains("\x1b[?9001h", capturedOutbound, StringComparison.Ordinal);

            Assert.True(File.Exists(resultPath), "Probe child did not write its received KEY_EVENT_RECORDs.");
            var records = File.ReadAllLines(resultPath);
            Assert.Contains("13;28;13;1;16", records);
            Assert.Contains("13;28;13;0;16", records);
            Assert.Contains("8;14;127;1;8", records);
            Assert.Contains("8;14;127;0;8", records);
        }
        finally
        {
            try { File.Delete(resultPath); } catch { }
            try { File.Delete(scriptPath); } catch { }
        }
    }
}
