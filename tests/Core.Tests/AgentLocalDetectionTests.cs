using Resesh.Core.Agents;
using Resesh.Core.Local;
using Resesh.Core.Models;

namespace Resesh.Core.Tests;

/// <summary>
/// The local half of agent awareness end to end: a real ConPTY shell, a real child process
/// inside its job object, and the identity that falls out of the job's process list.
/// </summary>
public class AgentLocalDetectionTests
{
    [Fact]
    public async Task JobProcessNames_SeeAnAgentStartedInTheShell()
    {
        // A harmless long-running executable wearing an agent's name: what identifies an
        // agent locally is the process in the tab's job, not anything it prints.
        var directory = Path.Combine(Path.GetTempPath(), "sessions-agent-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var fakeAgent = Path.Combine(directory, "claude.exe");
        // A nested command interpreter waits for input even on hosts where ICMP is disabled.
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), fakeAgent);

        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "agent-detection",
            Local = new LocalTarget
            {
                Executable = @"%SystemRoot%\System32\cmd.exe",
                Arguments = ["/k"],
                StartingDirectory = directory,
            },
        };

        var local = new LocalTerminalSession();
        TaskCompletionSource? jobEvent = null;
        local.JobProcessesChanged += () => Volatile.Read(ref jobEvent)?.TrySetResult();
        try
        {
            local.Start(session, 80, 24);
            Assert.True(local.SupportsJobProcessEvents);
            Assert.Contains("cmd", local.GetJobProcessNames(), StringComparer.OrdinalIgnoreCase);
            Assert.Null(AgentDetection.FromProcessNames(local.GetJobProcessNames()));

            var childEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref jobEvent, childEvent);
            local.Write(System.Text.Encoding.UTF8.GetBytes("\"" + fakeAgent + "\" /d /k\r\n"));

            var deadline = DateTime.UtcNow.AddSeconds(30);
            IReadOnlyList<string> names = [];
            while (DateTime.UtcNow < deadline)
            {
                names = local.GetJobProcessNames();
                if (AgentDetection.FromProcessNames(names) is not null)
                    break;
                await Task.Delay(200);
            }

            var notified = await Task.WhenAny(childEvent.Task, Task.Delay(TimeSpan.FromSeconds(5))) == childEvent.Task;
            Assert.True(notified, "Expected JobProcessesChanged notification after child process started.");
            Assert.Equal("claude", AgentDetection.FromProcessNames(names));
            Assert.Contains("cmd", names, StringComparer.OrdinalIgnoreCase);

            // And the tracker turns that into a live agent identity for the tab.
            var tracker = new AgentTracker();
            Assert.True(tracker.ObserveProcesses(names));
            Assert.Equal("claude", tracker.Current.Key);
        }
        finally
        {
            local.Stop(); // the job object takes the fake agent down with the shell
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The killed process may still hold the image file for a moment; the temp
                // directory is disposable either way.
            }
        }
    }

    [Fact]
    public void JobProcessNames_AreEmptyAfterTheShellIsStopped()
    {
        var session = new Session
        {
            Kind = SessionKind.Local,
            Name = "agent-detection-stopped",
            Local = new LocalTarget { Executable = @"%SystemRoot%\System32\cmd.exe", Arguments = ["/k"] },
        };

        var local = new LocalTerminalSession();
        local.Start(session, 80, 24);
        Assert.NotEmpty(local.GetJobProcessNames());
        local.Stop();
        Assert.Empty(local.GetJobProcessNames());
    }
}
