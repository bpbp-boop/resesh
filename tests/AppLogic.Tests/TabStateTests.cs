using Resesh.App.ViewModels;
using Resesh.Core.Backend;
using Resesh.Core.Models;

namespace Resesh.AppLogic.Tests;

/// <summary>Moves a test tab into a state through the same transitions the terminal view uses.</summary>
internal static class TabStates
{
    public static TabViewModel MoveTo(this TabViewModel tab, TabConnectionState state, int? exitCode = null)
    {
        switch (state)
        {
            case TabConnectionState.Connecting: tab.BeginConnecting(); break;
            case TabConnectionState.Connected: tab.MarkConnected(); break;
            case TabConnectionState.Disconnected: tab.MarkDisconnected(); break;
            case TabConnectionState.Exited: tab.MarkExited(exitCode); break;
            case TabConnectionState.Playback: tab.StartPlayback("demo.cast"); break;
            default: throw new ArgumentOutOfRangeException(nameof(state));
        }
        Assert.Equal(state, tab.State);
        return tab;
    }
}

public sealed class TabStateTests
{
    private static readonly ViewModelEnvironment Environment = new()
    {
        CurrentTheme = () => "dark",
        ResolveTheme = theme => theme,
        ShowAgentIcons = () => true,
        IsSessionVisible = _ => true,
        ApplySessionSettings = _ => { },
        ReportError = _ => { },
    };

    private static TabViewModel Local() =>
        new(new Session { Name = "shell", Kind = SessionKind.Local, Local = new LocalTarget() }, Environment);

    private sealed class StartupBackend : ITerminalBackend
    {
        public int Resizes { get; private set; }
        public byte[]? Written { get; private set; }
        public event TerminalOutputHandler? OutputReceived { add { } remove { } }
        public void Write(byte[] data) => Written = data;
        public bool Resize(int columns, int rows, int pixelWidth, int pixelHeight) => ++Resizes > 1;
        public void Stop() { }
        public void Dispose() { }
    }

    [Fact]
    public void CommandEndClearsOnlyShellProgressAndCannotEraseTheNextReport()
    {
        var tab = Local();
        using var progress = new TabProgress(tab);
        progress.Transfer(TerminalProgress.Percent(80));
        progress.Terminal("4;1;35");
        progress.Terminal("4;4");
        Assert.Equal(new TerminalProgress(TerminalProgressState.Paused, 35), tab.Progress);
        progress.CommandEnded();
        Assert.Equal(TerminalProgress.Percent(80), tab.Progress);
        progress.Terminal("4;1;52");
        Assert.Equal(TerminalProgress.Percent(52), tab.Progress);
        progress.Terminal("not progress");
        Assert.Equal(TerminalProgress.Percent(52), tab.Progress);
        progress.Dispose();
        progress.Transfer(TerminalProgress.Percent(99));
        Assert.Equal(TerminalProgress.None, tab.Progress);
    }

    [Fact]
    public void RootProgramStatusCanOverrideTerminalProgressButChildReportsCannot()
    {
        var tab = Local();
        using var progress = new TabProgress(tab);
        progress.Terminal("4;1;25");
        progress.Program(Resesh.Core.Agents.ProgramStatus.Parse("3;1;40\u001f\u001fapp\u001f\u001f"));
        Assert.Equal(new TerminalProgress(TerminalProgressState.Paused, 40), tab.Progress);
        progress.Program(Resesh.Core.Agents.ProgramStatus.Parse("1;0;10\u001fsub\u001fapp\u001f\u001f"));
        Assert.Equal(new TerminalProgress(TerminalProgressState.Paused, 40), tab.Progress);
        progress.Program(Resesh.Core.Agents.ProgramStatus.Cleared);
        Assert.Equal(TerminalProgress.Percent(25), tab.Progress);
        progress.CommandEnded();
        Assert.Equal(TerminalProgress.None, tab.Progress);
    }

    [Fact]
    public void CapturePublishesOnlyLiveStateAndDeduplicatesTheReadyResize()
    {
        var tab = Local();
        var queue = new Queue<Action>();
        using var capture = new TabCapture(tab, queue.Enqueue, () => { }, _ => { });
        capture.Initialize(80, 24, new());
        var source = Assert.IsType<Resesh.Core.Recording.TerminalCapture>(capture.Source);
        capture.Resize(80, 24);
        capture.Resize(132, 40);
        capture.Resize(132, 40);
        Assert.Equal("132x40", Assert.Single(source.Snapshot().Events).Data);
        Assert.Single(queue);
        Assert.False(tab.HasRewind);
        queue.Dequeue()();
        Assert.True(tab.HasRewind);
        source.SetLimits(TimeSpan.FromMinutes(1), 1);
        Assert.Single(queue);
        capture.Dispose();
        capture.Changed += () => Assert.Fail("The closed tab was updated.");
        queue.Dequeue()();
        Assert.Null(capture.Source);
    }

    [Fact]
    public async Task ClosingDuringConfirmationCannotStartARecording()
    {
        var tab = Local();
        var answer = new TaskCompletionSource<bool>();
        using var capture = new TabCapture(tab, action => action(), () => { }, _ => { });
        capture.Initialize(80, 24, new());
        var pending = capture.ToggleRecordingAsync(() => answer.Task,
            () => throw new InvalidOperationException("Recording started after close."));
        await capture.ToggleRecordingAsync(() => throw new InvalidOperationException("Second prompt."),
            () => throw new InvalidOperationException());
        capture.Dispose();
        answer.SetResult(true);
        await pending;
        Assert.False(tab.IsRecording);
    }

    [Fact]
    public async Task ARecordingStartsOnlyAfterConfirmationAndStopsWithoutPrompting()
    {
        var folder = Directory.CreateTempSubdirectory("resesh-recording-");
        try
        {
            var settings = new Resesh.Core.Storage.AppSettings { RecordingDirectory = folder.FullName };
            var tab = Local();
            var refreshes = 0;
            using var capture = new TabCapture(tab, action => action(), () => refreshes++, _ => { });
            capture.Initialize(80, 24, settings);
            await capture.ToggleRecordingAsync(() => Task.FromResult(false), () => settings);
            Assert.Empty(folder.EnumerateFiles());
            await capture.ToggleRecordingAsync(() => Task.FromResult(true), () => settings);
            Assert.True(tab.IsRecording);
            var path = capture.Source!.RecordingPath;
            await capture.ToggleRecordingAsync(() => throw new InvalidOperationException(), () => settings);
            Assert.False(tab.IsRecording);
            Assert.True(File.Exists(path));
            Assert.Equal(2, refreshes);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void StartupRepliesReachTheReaderAndFailedResizeIsRetriedOnlyUntilItSucceeds()
    {
        using var connection = new TabConnection(Local());
        using var backend = new StartupBackend();
        connection.Follow(backend);
        byte[] reply = [1, 2];
        connection.Write(reply);
        Assert.Same(reply, backend.Written);
        connection.Adopt(backend);
        var size = (120, 35, 960, 630);
        connection.Resize(size);
        Assert.NotEqual(size, connection.Size);
        connection.Resize(size);
        connection.Resize(size);
        Assert.Equal(2, backend.Resizes);
        Assert.Equal(size, connection.Size);
        connection.Stop();
        connection.Write([3]);
        Assert.Same(reply, backend.Written);
    }

    [Fact]
    public async Task ReconnectRetiresPreviousReaderAndRejectsOverlappingStarts()
    {
        var tab = Local();
        using var connection = new TabConnection(tab);
        var calls = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Launch(bool reconnect)
        {
            calls.Add(reconnect ? "restart" : "start");
            await started.Task;
            tab.MarkConnected();
        }
        var routes = new TabTransports(Launch, _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        Task Connect(bool retry) => connection.RunAsync(routes, retry,
            () => calls.Add("prepare"), () => calls.Add("finished"));
        var opening = Connect(false);
        var first = connection.Current;
        Assert.True(connection.IsConnecting);
        await Connect(true);
        Assert.Same(first, connection.Current);
        started.SetResult();
        await opening;
        Assert.False(connection.CanStart);
        Assert.True(connection.End(first, exited: true, exitCode: 3));
        Assert.Equal(3, tab.ExitCode);
        await Connect(true);
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(connection.End(first));
        Assert.Equal(TabConnectionState.Connected, tab.State);
        Assert.Equal(["prepare", "start", "finished", "prepare", "restart", "finished"], calls);
    }

    [Fact]
    public async Task SshFollowUpRunsOnlyAfterInputCanResume()
    {
        var tab = new TabViewModel(new Session { Host = "test" }, Environment);
        using var connection = new TabConnection(tab);
        var order = new List<string>();
        var routes = new TabTransports(_ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            _ => Task.FromResult<Func<Task>?>(() =>
            {
                Assert.False(connection.IsConnecting);
                order.Add("prompt");
                return Task.CompletedTask;
            }));
        await connection.RunAsync(routes, false, () => order.Add("begin"), () => order.Add("end"));
        Assert.Equal(["begin", "end", "prompt"], order);
    }

    [Fact]
    public async Task DisconnectedTabCannotStartATunnel()
    {
        var tab = Local();
        using var connection = new TabConnection(tab);
        var tunnels = new TabTunnels(tab, connection);
        Assert.False(tunnels.CanTunnel);
        Assert.Empty(tunnels.Tunnels);
        var result = await tunnels.StartTunnelAsync(new Tunnel());
        Assert.Equal(Resesh.Core.Ssh.TunnelState.Failed, result.State);
    }

    [Fact]
    public void FilePaneRefreshesOnlyOnAnOpenReconnect()
    {
        var pane = new FilePaneConnection();
        Assert.Equal(PaneAction.None, pane.Change(TabConnectionState.Connected, visible: false));
        Assert.Equal(PaneAction.Drop, pane.Change(TabConnectionState.Disconnected, visible: false));
        Assert.Equal(PaneAction.None, pane.Change(TabConnectionState.Connecting, visible: true));
        Assert.Equal(PaneAction.Refresh, pane.Change(TabConnectionState.Connected, visible: true));
        Assert.Equal(PaneAction.None, pane.Change(TabConnectionState.Connected, visible: true));
        Assert.Equal(PaneAction.Reset, pane.Change(TabConnectionState.Connecting, visible: true));
    }

    [Fact]
    public void TunnelSummaryCountsFailuresButIgnoresStoppedTunnels()
    {
        var open = new Resesh.Core.Ssh.TunnelStatus(new Tunnel(), Resesh.Core.Ssh.TunnelState.Listening);
        var failed = open with { State = Resesh.Core.Ssh.TunnelState.Failed };
        var stopped = open with { State = Resesh.Core.Ssh.TunnelState.Stopped };
        Assert.Null(TabTunnels.Summary([stopped]));
        Assert.Equal("1 tunnel", TabTunnels.Summary([open]));
        Assert.Equal("2 tunnels failed", TabTunnels.Summary([failed, failed]));
        Assert.Equal("1 of 2 tunnels open", TabTunnels.Summary([failed, open, stopped]));
    }

    [Fact]
    public void NewSessionTabStartsConnectingAndWalksTheLifecycle()
    {
        var tab = Local();
        Assert.Equal(TabConnectionState.Connecting, tab.State);
        Assert.False(tab.IsInert);

        Assert.True(tab.MarkConnected());
        Assert.Equal("running", tab.StateText);
        Assert.True(tab.MarkExited(3));
        Assert.Equal("exited (code 3)", tab.StateText);
        Assert.True(tab.BeginConnecting());
        Assert.Null(tab.ExitCode);
        Assert.True(tab.MarkDisconnected());
        Assert.Equal("failed", tab.StateText);
    }

    [Fact]
    public void ExitCodeChangesInTheSameStepAsTheState()
    {
        var tab = Local().MoveTo(TabConnectionState.Connected);
        var seen = new List<string>();
        tab.PropertyChanged += (_, args) =>
        {
            // Whatever a listener reads on any notification, state and code already agree.
            if (args.PropertyName is nameof(TabViewModel.State) or nameof(TabViewModel.ExitCode) or nameof(TabViewModel.StateText))
                seen.Add($"{args.PropertyName}:{tab.State}:{tab.ExitCode}:{tab.StateText}");
        };

        tab.MarkExited(7);

        Assert.All(seen, entry => Assert.EndsWith(":Exited:7:exited (code 7)", entry));
        Assert.Single(seen, entry => entry.StartsWith("State:"));
        Assert.Single(seen, entry => entry.StartsWith("ExitCode:"));

        seen.Clear();
        tab.MarkConnected();
        Assert.All(seen, entry => Assert.EndsWith(":Connected::running", entry));
    }

    [Fact]
    public void ExitedAgainWithANewCodeUpdatesTheText()
    {
        var tab = Local().MoveTo(TabConnectionState.Exited, 1);
        var changes = new List<string?>();
        tab.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        tab.MarkExited(null);

        Assert.Equal("exited", tab.StateText);
        Assert.DoesNotContain(nameof(TabViewModel.State), changes);
        Assert.Contains(nameof(TabViewModel.ExitCode), changes);
        Assert.Contains(nameof(TabViewModel.StateText), changes);
    }

    [Fact]
    public void RepeatingTheSameStateRaisesNothing()
    {
        var tab = Local().MoveTo(TabConnectionState.Disconnected);
        var changes = new List<string?>();
        tab.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        Assert.True(tab.MarkDisconnected());

        Assert.Empty(changes);
    }

    [Fact]
    public void PlaybackSetsPathAndStateTogetherAndNeverConnects()
    {
        var tab = Local();
        tab.StartPlayback(@"C:\casts\demo.cast");

        Assert.True(tab.IsPlayback);
        Assert.True(tab.IsInert);
        Assert.Equal(TabConnectionState.Playback, tab.State);
        Assert.Equal("demo.cast", tab.Subtitle);
        Assert.Equal("recording playback", tab.StateText);

        Assert.False(tab.BeginConnecting());
        Assert.False(tab.MarkConnected());
        Assert.False(tab.MarkDisconnected());
        Assert.False(tab.MarkExited(0));
        Assert.Equal(TabConnectionState.Playback, tab.State);
        Assert.Throws<InvalidOperationException>(() => tab.StartPlayback("other.cast"));
    }

    [Fact]
    public void OnlyANewTabCanBecomePlayback()
    {
        var tab = Local().MoveTo(TabConnectionState.Connected);

        Assert.Throws<InvalidOperationException>(() => tab.StartPlayback("demo.cast"));
        Assert.False(tab.IsPlayback);
        Assert.Equal(TabConnectionState.Connected, tab.State);
    }

    [Fact]
    public void AppPageIsItsOwnFinalStateAndIsNotPlayback()
    {
        var settings = TabViewModel.CreateAppPage(AppPage.Settings, Environment);

        Assert.Equal(TabConnectionState.Page, settings.State);
        Assert.True(settings.IsInert);
        Assert.False(settings.IsPlayback);
        Assert.Equal("changes apply immediately", settings.StateText);

        Assert.False(settings.BeginConnecting());
        Assert.False(settings.MarkDisconnected());
        Assert.False(settings.MarkExited(1));
        Assert.Equal(TabConnectionState.Page, settings.State);
        Assert.Null(settings.ExitCode);
        Assert.Throws<InvalidOperationException>(() => settings.StartPlayback("demo.cast"));
    }

    [Fact]
    public void LeavingConnectedClearsTheLastProgramTitle()
    {
        var tab = Local().MoveTo(TabConnectionState.Connected);
        tab.ApplyRunningCommand("htop");
        Assert.NotNull(tab.RunningCommand);

        tab.MarkExited(0);

        Assert.Null(tab.RunningCommand);
    }

    private static TabViewModel Ssh() =>
        new(new Session { Name = "web", Host = "web.example", Username = "admin" }, Environment);

    [Theory]
    [InlineData(TabConnectionState.Disconnected)]
    [InlineData(TabConnectionState.Exited)]
    [InlineData(TabConnectionState.Connecting)]
    public void WhatDescribedAConnectionGoesWithIt(TabConnectionState next)
    {
        var tab = Ssh();
        tab.MarkConnected(summary: "aes256-gcm@openssh.com • SHA256:abc");
        tab.ConnectionDetails = "Cipher: aes256-gcm@openssh.com";
        Assert.Equal("aes256-gcm@openssh.com • SHA256:abc", tab.ConnectionSummary);

        tab.MoveTo(next);

        // No transport has to clear these; a reconnect over telnet must not show SSH's.
        Assert.Equal("", tab.ConnectionSummary);
        Assert.Equal("", tab.ConnectionDetails);
    }

    [Fact]
    public void ConnectingDescribesTheNewConnectionInTheSameStep()
    {
        var tab = Local();
        var summaryWhenConnected = (string?)null;
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TabViewModel.ConnectionSummary))
                summaryWhenConnected = tab.State == TabConnectionState.Connected ? tab.ConnectionSummary : null;
        };

        tab.MarkConnected(summary: "pid 42");

        Assert.Equal("pid 42", summaryWhenConnected);
    }

    [Theory]
    [InlineData(TabConnectionState.Connecting, false)]
    [InlineData(TabConnectionState.Connected, false)]
    [InlineData(TabConnectionState.Disconnected, true)]
    [InlineData(TabConnectionState.Exited, true)]
    [InlineData(TabConnectionState.Playback, false)]
    public void OnlyAnEndedConnectionIsStopped(TabConnectionState state, bool stopped) =>
        Assert.Equal(stopped, Local().MoveTo(state).IsStopped);

    [Fact]
    public void CommandsActOnlyOnALiveUnlockedConnection()
    {
        var tab = Ssh();
        Assert.False(tab.AcceptsCommands); // still connecting
        tab.MarkConnected();
        Assert.True(tab.AcceptsCommands);
        tab.Lock("secret");
        Assert.False(tab.AcceptsCommands);
        Assert.True(tab.TryUnlock("secret"));
        Assert.True(tab.AcceptsCommands);
        tab.MarkDisconnected();
        Assert.False(tab.AcceptsCommands);
    }

    [Fact]
    public void SeparateQuickConnectionsCompareByTargetWithoutSavingTemporaryIds()
    {
        var store = new Resesh.Core.Storage.SessionStore(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        store.Load();
        TabHistoryContext Open()
        {
            Assert.True(QuickConnectTarget.TryParse("ssh lab@edge.example", "lab", out var session));
            return new TabHistoryContext(new TabViewModel(session, Environment), store);
        }
        var first = Open().NewEntry();
        Assert.Null(first.SessionId);
        Assert.Equal(first.HostKey, Open().NewEntry().HostKey);
    }

    [Fact]
    public void HistoryFollowsTheConnectedTargetUntilReconnect()
    {
        var store = new Resesh.Core.Storage.SessionStore(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        store.Load();
        var tab = new TabViewModel(new Session { Name = "old", Host = "old.example", Username = "lab" }, Environment);
        var history = new TabHistoryContext(tab, store);
        tab.MarkConnected();
        tab.Session = tab.Session with { Name = "new", Host = "new.example" };
        Assert.Equal("lab@old.example", history.NewEntry().Target);
        Assert.Equal("old", history.NewEntry().SessionName);

        tab.MarkDisconnected();
        tab.BeginConnecting();
        tab.MarkConnected();
        Assert.Equal("lab@new.example", history.NewEntry().Target);
        Assert.Equal("new", history.NewEntry().SessionName);
    }

    [Fact]
    public void VisibleBackgroundHeaderTracksDeadlineAcrossParkingAndReconnects()
    {
        var tab = Local();
        var device = new Session { Host = "edge", Port = 22 };
        using var old = new CancellationTokenSource();
        using var next = new CancellationTokenSource();
        var monitor = new TabCommitMonitor(tab);
        monitor.Begin(device, old.Token);
        Assert.True(monitor.Feed("admin@mx# commit confirmed 5\r\nadmin@mx# "u8, old.Token));
        Assert.True(monitor.Refresh(DateTimeOffset.UtcNow));
        var deadline = tab.CommitTimer.Deadline!.Value;
        tab.IsActive = false;
        Assert.True(monitor.Refresh(deadline.AddSeconds(-45)));
        Assert.True(tab.CommitCountdown.Urgent);
        Assert.Equal("0:45", tab.CommitCountdown.Text);
        tab.IsInBackgroundWorkspace = true;
        Assert.False(monitor.Refresh(deadline));
        tab.IsInBackgroundWorkspace = false;
        tab.IsWindowHidden = true;
        Assert.False(monitor.Refresh(deadline));
        tab.IsWindowHidden = false;
        monitor.Begin(device with { Name = "Renamed" }, next.Token);
        Assert.False(monitor.Feed("admin@mx# commit\r\nadmin@mx# "u8, old.Token));
        Assert.True(monitor.Refresh(deadline));
        Assert.Equal("0:00", tab.CommitCountdown.Text);
        monitor.Begin(device with { Host = "other" }, next.Token);
        Assert.False(monitor.Refresh(deadline));
        Assert.False(tab.CommitCountdown.IsShown);
    }

    [Fact]
    public void ConfirmingACommitHidesTheCountdownAndItIsNeverNull()
    {
        var tab = Local();
        var changes = new List<string?>();
        tab.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(tab.CommitCountdown.IsShown);

        tab.CommitTimer = new Resesh.Core.NetworkDevices.CommitTimer(
            Resesh.Core.NetworkDevices.CommitTimerStatus.Armed, DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True(tab.CommitCountdown.IsShown);

        changes.Clear();
        tab.CommitTimer = Resesh.Core.NetworkDevices.CommitTimer.None;
        Assert.NotNull(tab.CommitCountdown);
        Assert.False(tab.CommitCountdown.IsShown);
        Assert.Contains(nameof(TabViewModel.CommitCountdown), changes);
    }

    [Fact]
    public void ChromeVisibilityAndAnimationsPauseWhenHiddenInBackgroundOrInactive()
    {
        var tab = Local();
        var changes = new List<string?>();
        tab.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        Assert.True(tab.IsChromeVisible);
        Assert.True(tab.IsChromeAnimated);

        tab.IsWindowActive = false;
        Assert.True(tab.IsChromeVisible);
        Assert.False(tab.IsChromeAnimated);
        Assert.Contains(nameof(TabViewModel.IsChromeAnimated), changes);

        changes.Clear();
        tab.IsWindowActive = true;
        Assert.True(tab.IsChromeAnimated);

        changes.Clear();
        tab.IsWindowHidden = true;
        Assert.False(tab.IsChromeVisible);
        Assert.False(tab.IsChromeAnimated);
        Assert.Contains(nameof(TabViewModel.IsChromeVisible), changes);
        Assert.Contains(nameof(TabViewModel.IsChromeAnimated), changes);

        tab.IsWindowHidden = false;
        Assert.True(tab.IsChromeVisible);
        Assert.True(tab.IsChromeAnimated);

        tab.IsInBackgroundWorkspace = true;
        Assert.False(tab.IsChromeVisible);
        Assert.False(tab.IsChromeAnimated);
    }
}
