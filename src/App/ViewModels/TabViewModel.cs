using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Resesh.Core.Agents;
using Resesh.Core.Backend;
using Resesh.Core.Models;
using Resesh.Core.NetworkDevices;

namespace Resesh.App.ViewModels;

public enum TabConnectionState
{
    /// <summary>SSH connecting, or a local process starting.</summary>
    Connecting,

    /// <summary>SSH connected, or a local process running.</summary>
    Connected,

    /// <summary>SSH connection ended/failed, or a local launch failed (red).</summary>
    Disconnected,

    /// <summary>Local process ended normally — neutral, keeps the tab open with the exit code.</summary>
    Exited,

    /// <summary>Read-only playback of a recording; no backend process or connection. Final:
    /// a playback tab never connects.</summary>
    Playback,

    /// <summary>A native app page (Welcome, Settings, Import); no backend. Final.</summary>
    Page,
}

/// <summary>One open tab: a session plus its terminal view and connection state.</summary>
public sealed partial class TabViewModel : ObservableObject
{
    internal TabGroupViewModel? Group { get; set; }
    private readonly ViewModelEnvironment _environment;
    private readonly Guid _tabInstanceId = Guid.NewGuid();
    private Session _session;
    private string? _titleOverride;
    private TabConnectionState _state = TabConnectionState.Connecting;
    private string _connectionSummary = "";
    private string _connectionDetails = "";
    private object? _view;
    private string _appTheme;
    private readonly CommandCompletionTracker _completionTracker = new();
    public event Action<CommandCompletion>? CompletionRequested;
    public CommandCompletion? LastCommandCompletion { get; private set; }
    public bool CanNotifyCommandCompletion => State == TabConnectionState.Connected && _completionTracker.IsRunning;
    public bool ShowCompletionNotificationButton => CanNotifyCommandCompletion && !Agent.IsAgent;
    public bool IsCompletionNotificationArmed => _completionTracker.IsArmed;
    public string CompletionNotificationAutomationId => "CommandCompletion_" + _tabInstanceId.ToString("N");
    public string CompletionSubtitleTooltip => LastCommandCompletion is { } result
        ? $"{Subtitle}\n{result.ProgramName} finished after {result.Duration.TotalSeconds:0.#}s ({(result.ExitCode is { } code ? $"exit {code}" : "exit status unknown")})"
        : Subtitle;
    public string CompletionNotificationTooltip => CanNotifyCommandCompletion
        ? (IsCompletionNotificationArmed ? "Notification armed for " : "Notify when finished: ") + _completionTracker.ProgramName
        : LastCommandCompletion is { } result
            ? $"{result.ProgramName} finished after {result.Duration.TotalSeconds:0.#}s ({(result.ExitCode is { } code ? $"exit {code}" : "exit status unknown")})"
            : "Run a command with shell integration to request a completion notification";
    private RelayCommand? _toggleCompletionNotificationCommand;
    public RelayCommand ToggleCompletionNotificationCommand => _toggleCompletionNotificationCommand ??=
        new RelayCommand(() => { _completionTracker.Toggle(); NotifyCompletionProperties(); }, () => CanNotifyCommandCompletion);

    public void ObserveCommandExecution(long id, string commandLine, bool completed, int? exitCode)
    {
        if (State != TabConnectionState.Connected) return;
        CommandCompletion? result = null;
        if (completed) result = _completionTracker.Complete(id, exitCode);
        else _completionTracker.Start(id, commandLine);
        if (result is not null) LastCommandCompletion = result;
        NotifyCompletionProperties();
        if (result is not null) CompletionRequested?.Invoke(result);
    }

    private void NotifyCompletionProperties()
    {
        OnPropertyChanged(nameof(CanNotifyCommandCompletion));
        OnPropertyChanged(nameof(ShowCompletionNotificationButton));
        OnPropertyChanged(nameof(IsCompletionNotificationArmed));
        OnPropertyChanged(nameof(CompletionNotificationTooltip));
        OnPropertyChanged(nameof(LastCommandCompletion));
        OnPropertyChanged(nameof(CompletionSubtitleTooltip));
        _toggleCompletionNotificationCommand?.NotifyCanExecuteChanged();
    }

    public TabViewModel(Session session, ViewModelEnvironment environment)
        : this(session, environment, AppPage.None)
    {
    }

    private TabViewModel(Session session, ViewModelEnvironment environment, AppPage page)
    {
        _environment = environment;
        _session = session;
        _appTheme = environment.ResolveTheme(environment.CurrentTheme());
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Subtitle))
                OnPropertyChanged(nameof(CompletionSubtitleTooltip));
            if (args.PropertyName is nameof(Header) or nameof(Subtitle) or nameof(StateText))
                OnPropertyChanged(nameof(AutomationName));
        };
        Page = page;
        // An app page is born in its final state; nothing may move it from there.
        if (page != AppPage.None)
            _state = TabConnectionState.Page;
    }

    public static TabViewModel CreateAppPage(AppPage page, ViewModelEnvironment environment) => new(
        new Session
        {
            Id = Guid.Empty,
            Name = PageTitle(page),
            Kind = SessionKind.Local,
            Local = new LocalTarget(),
        },
        environment, page);

    public static TabViewModel CreateOnboarding(ViewModelEnvironment environment) =>
        CreateAppPage(AppPage.Welcome, environment);

    private static string PageTitle(AppPage page) => page switch
    {
        AppPage.Welcome => "Welcome",
        AppPage.Settings => "Settings",
        AppPage.Import => "Import",
        _ => "",
    };

    /// <summary>The native app page this tab hosts, or <see cref="AppPage.None"/> for a session.</summary>
    public AppPage Page { get; }

    /// <summary>A native app page hosted in the tab strip instead of a terminal session.</summary>
    public bool IsAppPage => Page != AppPage.None;

    /// <summary>The section a Settings tab shows, which its second line names.</summary>
    public SettingsSection SettingsSection
    {
        get => _settingsSection;
        set
        {
            if (SetProperty(ref _settingsSection, value))
                OnPropertyChanged(nameof(Subtitle));
        }
    }
    private SettingsSection _settingsSection;

    public bool IsOnboarding => Page == AppPage.Welcome;

    /// <summary>What this tab's target kind supports; drives menu naming and visibility.</summary>
    public SessionCapabilities Capabilities => IsInert ? SessionCapabilities.None : SessionCapabilities.For(Session);

    public bool IsLocal => !IsAppPage && Session.IsLocal;

    private string? _playbackPath;

    /// <summary>Non-null for an ephemeral, read-only asciicast playback tab. Set only by
    /// <see cref="StartPlayback"/>, together with <see cref="TabConnectionState.Playback"/>.</summary>
    public string? PlaybackPath => _playbackPath;

    /// <summary>Same as <c>State == Playback</c>: the two are only ever set together.</summary>
    public bool IsPlayback => _playbackPath is not null;

    /// <summary>Playback and app-page tabs have no backend and never change state.</summary>
    public bool IsInert => _state is TabConnectionState.Playback or TabConnectionState.Page;

    private int? _exitCode;

    /// <summary>Exit code of the last local process run, shown while <see cref="State"/> is
    /// Exited. Set only by <see cref="MarkExited"/>, in the same step as the state.</summary>
    public int? ExitCode => _exitCode;

    private Session? _connectedSession;
    private int? _remoteSessionSlot;

    /// <summary>
    /// The session as the live connection reached it (login applied), or null while not
    /// connected. <see cref="Session"/> follows edits at once, but edits to the connection
    /// apply only at the next connect; anything describing the live connection reads this.
    /// Set only by <see cref="MarkConnected"/>, together with the state.
    /// </summary>
    public Session? ConnectedSession => _connectedSession;

    /// <summary>
    /// The persistent remote shell (tmux or session-agent slot) the live connection is
    /// attached to, or null: not connected, or connected without persistence. The one
    /// answer to "would ending this tab's remote session end something", whatever the
    /// session's Persistent setting says now. The slot's ownership stays with the terminal
    /// view's app-wide reservation.
    /// </summary>
    public int? RemoteSessionSlot => _remoteSessionSlot;

    /// <summary>The live connection is attached to a persistent remote shell.</summary>
    public bool IsAttachedToRemoteSession => _remoteSessionSlot is not null;

    /// <summary>The session has persistent shells on its host worth managing: it is set to
    /// keep them, or this tab is attached to one (persistence was turned off since).</summary>
    public bool HasRemoteSessions =>
        Capabilities.RemoteSession && (Session.Persistent || IsAttachedToRemoteSession);

    public Session Session
    {
        get => _session;
        set
        {
            if (SetProperty(ref _session, value))
            {
                OnPropertyChanged(nameof(Header));
                OnPropertyChanged(nameof(CloseAutomationName));
                OnPropertyChanged(nameof(Endpoint));
                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(ColorTag));
                OnPropertyChanged(nameof(TabTheme));
            }
        }
    }

    /// <summary>Re-reads the texts that show the resolved login, which a folder identity or an
    /// identity's username can change while the session record stays the same.</summary>
    public void NotifyLoginChanged()
    {
        OnPropertyChanged(nameof(Endpoint));
        OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>The tab's content control (TerminalTabView); set by the window after creation.</summary>
    public object? View
    {
        get => _view;
        set => SetProperty(ref _view, value);
    }

    /// <summary>Display-only tab title override (context-menu Rename, M4). Null = session name.</summary>
    public string? TitleOverride
    {
        get => _titleOverride;
        set
        {
            if (SetProperty(ref _titleOverride, value))
            {
                OnPropertyChanged(nameof(Header));
                OnPropertyChanged(nameof(CloseAutomationName));
            }
        }
    }

    /// <summary>
    /// The tab's connection state. Read-only: the terminal view moves it with the
    /// transition methods below, which refuse every move for an inert tab (playback, app
    /// page) and change <see cref="ExitCode"/> in the same step as the state, so no
    /// listener ever sees one updated without the other.
    /// </summary>
    public TabConnectionState State => _state;

    /// <summary>A connect or local launch starts. False (and nothing changes) for an inert tab.</summary>
    public bool BeginConnecting() => TryEnter(TabConnectionState.Connecting, null);

    /// <summary>The connection is up or the local process is running. Clears the exit code.
    /// <paramref name="connectedAs"/> is the session as the connection reached it (the tab's
    /// session when null); <paramref name="remoteSessionSlot"/> the persistent shell it
    /// attached to, if any; <paramref name="summary"/> the status bar's description of it.
    /// All three are dropped when the tab leaves the connected state.</summary>
    public bool MarkConnected(Session? connectedAs = null, int? remoteSessionSlot = null, string summary = "")
    {
        if (IsInert)
            return false;
        Enter(TabConnectionState.Connected, null, connectedAs ?? _session, remoteSessionSlot);
        ConnectionSummary = summary;
        return true;
    }

    /// <summary>The connection ended or never came up: Enter reconnects or restarts it.</summary>
    public bool IsStopped => _state is TabConnectionState.Disconnected or TabConnectionState.Exited;

    /// <summary>Connected and unlocked: something may act on the live connection (send a
    /// break, open its folder, manage its tunnels, insert a command).</summary>
    public bool AcceptsCommands => _state == TabConnectionState.Connected && !IsLocked;

    /// <summary>The connection ended or failed, or a local launch failed (red).</summary>
    public bool MarkDisconnected() => TryEnter(TabConnectionState.Disconnected, null);

    /// <summary>The local process ended or was stopped (neutral), with its exit code when known.</summary>
    public bool MarkExited(int? exitCode) => TryEnter(TabConnectionState.Exited, exitCode);

    /// <summary>Turns a new session tab into a read-only recording playback, path and state
    /// in one step. Throws for an app page or a tab that has already connected.</summary>
    public void StartPlayback(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (IsAppPage || _playbackPath is not null || _state != TabConnectionState.Connecting)
            throw new InvalidOperationException("Only a new session tab can become a recording playback.");
        _playbackPath = path;
        Enter(TabConnectionState.Playback, null);
        OnPropertyChanged(nameof(PlaybackPath));
        OnPropertyChanged(nameof(IsPlayback));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Endpoint));
    }

    private bool TryEnter(TabConnectionState state, int? exitCode)
    {
        if (IsInert)
            return false;
        Enter(state, exitCode);
        return true;
    }

    private void Enter(TabConnectionState state, int? exitCode, Session? connectedAs = null, int? remoteSessionSlot = null)
    {
        var stateChanged = _state != state;
        var exitChanged = _exitCode != exitCode;
        var connectionChanged = !ReferenceEquals(_connectedSession, connectedAs) || _remoteSessionSlot != remoteSessionSlot;
        if (!stateChanged && !exitChanged && !connectionChanged)
            return;
        _state = state;
        _exitCode = exitCode;
        // Set before State is raised, so a listener reacting to the state sees the matching
        // connection; any other state clears them, since a dropped connection is attached
        // to nothing.
        _connectedSession = connectedAs;
        _remoteSessionSlot = remoteSessionSlot;
        if (connectionChanged)
        {
            OnPropertyChanged(nameof(ConnectedSession));
            OnPropertyChanged(nameof(RemoteSessionSlot));
            OnPropertyChanged(nameof(IsAttachedToRemoteSession));
            OnPropertyChanged(nameof(HasRemoteSessions));
            OnPropertyChanged(nameof(Endpoint));
            OnPropertyChanged(nameof(Subtitle));
        }
        if (stateChanged)
        {
            OnPropertyChanged(nameof(State));
            // A reconnecting or dead tab must not keep advertising the last program it
            // ran; the next prompt or full-screen app sets a fresh title.
            if (state != TabConnectionState.Connected)
            {
                _completionTracker.Reset();
                NotifyCompletionProperties();
                TerminalTitle = null;
                RunningCommand = null;
                _runningCommandIsExact = false;
                _programTitleIsCurrent = false;
                _lastProgramTitle = null;
                _staleProgramTitle = null;
                PromptContext = null;
                ReportedWorkingDirectory = null;
                // What a connection negotiated describes only that connection. Every way out
                // of the connected state clears it here, so no transport has to remember to.
                ConnectionSummary = "";
                ConnectionDetails = "";
            }
        }
        if (exitChanged)
            OnPropertyChanged(nameof(ExitCode));
        OnPropertyChanged(nameof(StateText));
    }

    private bool _isRecording;
    private bool _hasRewind;

    public bool IsRecording
    {
        get => _isRecording;
        set
        {
            if (SetProperty(ref _isRecording, value))
            {
                OnPropertyChanged(nameof(RecordingTooltip));
            }
        }
    }

    public bool HasRewind
    {
        get => _hasRewind;
        set => SetProperty(ref _hasRewind, value);
    }

    public string RecordingTooltip => IsRecording ? "Recording terminal output" : "";

    // ---- VS Code-style tab visuals (the header content paints the whole tab) ----

    private bool _isActive;
    private bool _isPointerOver;
    private bool _isGroupFocused = true;

    /// <summary>Whether this tab is its group's selected tab; drives the tab visuals.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (SetProperty(ref _isActive, value))
            {
                if (IsOnScreen)
                    HasUnseenOutput = false; // selecting the tab means the output has been seen
                NotifyTabVisuals();
            }
        }
    }

    // ---- activity indicator (output arrived while the tab wasn't visible) ----

    private bool _hasUnseenOutput;

    /// <summary>Output arrived while this tab wasn't its group's selected tab; cleared on selection.
    /// Shown SecureCRT-style: the status dot turns accent blue and the title goes semibold.</summary>
    public bool HasUnseenOutput
    {
        get => _hasUnseenOutput;
        private set
        {
            if (SetProperty(ref _hasUnseenOutput, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    // ---- confirmed commit on a network device (CommitConfirmedWatcher) ----

    private CommitTimer _commitTimer = CommitTimer.None;
    private CommitCountdown _commitCountdown = CommitCountdown.Hidden;

    /// <summary>The session's confirmed-commit timer, as the terminal's output last showed it.
    /// It runs on the device, so it outlives a disconnect.</summary>
    public CommitTimer CommitTimer
    {
        get => _commitTimer;
        set
        {
            if (SetProperty(ref _commitTimer, value))
                RefreshCommitCountdown(DateTimeOffset.UtcNow);
        }
    }

    /// <summary>What the tab shows for <see cref="CommitTimer"/>. Never null: x:Bind skips a
    /// function binding whose argument is null, so a countdown that went to null would stay
    /// on the tab, frozen, and one that started null would show an empty badge.</summary>
    public CommitCountdown CommitCountdown
    {
        get => _commitCountdown;
        private set => SetProperty(ref _commitCountdown, value);
    }

    /// <summary>Recomputes the countdown; the view calls this every second while one shows.
    /// False once there is nothing left to show.</summary>
    public bool RefreshCommitCountdown(DateTimeOffset now)
    {
        CommitCountdown = CommitCountdown.For(_commitTimer, now) ?? CommitCountdown.Hidden;
        return CommitCountdown.IsShown;
    }

    /// <summary>Called (UI thread) when session output arrives; marks the tab unless it's visible.
    /// A tab selected in an unfocused split group is still on screen, so IsActive is the gate.</summary>
    public void NotifyOutputActivity()
    {
        if (!IsOnScreen)
            HasUnseenOutput = true;
    }

    private bool _isInBackgroundWorkspace;
    private bool _isWindowHidden;
    private bool _isWindowActive = true;

    /// <summary>The tab belongs to a workspace its window is not showing. It stays connected
    /// but nobody can see it, even when it is its group's selected tab.</summary>
    public bool IsInBackgroundWorkspace
    {
        get => _isInBackgroundWorkspace;
        set
        {
            if (SetProperty(ref _isInBackgroundWorkspace, value))
            {
                if (IsOnScreen)
                    HasUnseenOutput = false; // its workspace came back with it on show
                OnPropertyChanged(nameof(IsChromeVisible));
                OnPropertyChanged(nameof(IsChromeAnimated));
            }
        }
    }

    /// <summary>True while the host window is minimized, hidden, locked, display-off, or suspended.</summary>
    public bool IsWindowHidden
    {
        get => _isWindowHidden;
        set
        {
            if (SetProperty(ref _isWindowHidden, value))
            {
                OnPropertyChanged(nameof(IsChromeVisible));
                OnPropertyChanged(nameof(IsChromeAnimated));
            }
        }
    }

    /// <summary>True while the host window is the active foreground window.</summary>
    public bool IsWindowActive
    {
        get => _isWindowActive;
        set
        {
            if (SetProperty(ref _isWindowActive, value))
                OnPropertyChanged(nameof(IsChromeAnimated));
        }
    }

    /// <summary>True while this tab's header chrome can actually be seen on screen.</summary>
    public bool IsChromeVisible => !IsInBackgroundWorkspace && !IsWindowHidden;

    /// <summary>True while continuous decorative animations on this tab's header (such as the
    /// agent working pulse) should run. Pausing them when the window is deactivated or hidden
    /// stops the compositor waking at 60/120 Hz behind other apps.</summary>
    public bool IsChromeAnimated => IsChromeVisible && IsWindowActive;

    /// <summary>The tab's content is on screen: its group's selected tab in the shown workspace.</summary>
    public bool IsOnScreen => IsActive && !IsInBackgroundWorkspace;

    // ---- progress: OSC 9;4 from the terminal and file-pane transfers ----

    private TerminalProgress _progress;

    /// <summary>The tab's combined progress, drawn along the bottom edge of its header and
    /// folded into the window's taskbar button.</summary>
    public TerminalProgress Progress
    {
        get => _progress;
        set
        {
            if (SetProperty(ref _progress, value))
                OnPropertyChanged(nameof(ProgressTooltip));
        }
    }

    public string ProgressTooltip => _progress.State switch
    {
        TerminalProgressState.Normal => $"{_progress.Value}% complete",
        TerminalProgressState.Error => "Error",
        TerminalProgressState.Paused => "Paused",
        TerminalProgressState.Indeterminate => "Working",
        _ => "",
    };

    // ---- agent awareness (Phase 6.2): replace the session icon while an agent is active ----

    private AgentSnapshot _agent = AgentSnapshot.Empty;

    /// <summary>What is running in this tab right now, as resolved by the tab's
    /// <c>AgentTracker</c>. Its icon replaces the session icon while the agent is active.</summary>
    public AgentSnapshot Agent
    {
        get => _agent;
        set
        {
            if (SetProperty(ref _agent, value))
                NotifyAgentVisuals();
        }
    }

    /// <summary>Re-reads the agent visuals; also used when the app-wide "show agent icons"
    /// setting changes, since the displayed icon and badge are derived from it.</summary>
    public void NotifyAgentVisuals()
    {
        OnPropertyChanged(nameof(AgentIconKey));
        OnPropertyChanged(nameof(ShowsProgramStatus));
        OnPropertyChanged(nameof(AgentBadgeSize));
        OnPropertyChanged(nameof(AgentTooltip));
        OnPropertyChanged(nameof(ShowCompletionNotificationButton));
    }

    private bool AgentIconsEnabled => _environment.ShowAgentIcons();

    /// <summary>The key passed to compiled function bindings in the tab template. This must
    /// stay non-null: generated x:Bind code skips function updates when a nullable string
    /// becomes null, which would leave the previous agent image visible after exit.</summary>
    public string AgentIconKey =>
        AgentIconsEnabled && Agent.IsAgent ? Agent.Key! : AgentIdentities.None;

    /// <summary>True while an ordinary program's reported state (OSC 7501) shows as a badge
    /// with no agent icon under it. Only states with a symbol qualify: a bare "working" dot
    /// would be indistinguishable from the connection and unseen-output dots beside it.</summary>
    public bool ShowsProgramStatus =>
        AgentIconsEnabled && Agent.Program is not null && AgentBadgeHasSymbol;

    /// <summary>Meaningful states get a symbol as well as a colour, so the badge remains
    /// readable for users who cannot distinguish the colours.</summary>
    private bool AgentBadgeHasSymbol => Agent.Attention is
        AgentAttention.NeedsApproval or AgentAttention.NeedsAnswer or AgentAttention.Complete or AgentAttention.Failed;

    /// <summary>The badge disc's diameter: a plain dot stays small; a symbol needs room, and
    /// hangs off the agent icon's corner or fills the slot when it stands alone.</summary>
    public double AgentBadgeSize => AgentBadgeHasSymbol ? 14 : 6;

    /// <summary>Names the agent, its state, and how we know — so a guess never reads like
    /// a report. Any label came off the wire and is already sanitized and truncated.</summary>
    public string AgentTooltip
    {
        get
        {
            if (!Agent.IsAgent && !ShowsProgramStatus)
                return "";
            var text = Agent.IsAgent ? Agent.Name : Agent.Program is { Length: > 0 } program ? program : "Program";
            var state = AgentAttentionExtensions.Describe(Agent.Attention);
            if (state.Length > 0)
                text += " — " + state;
            if (!string.IsNullOrEmpty(Agent.Label))
                text += ": " + Agent.Label;
            if (!Agent.IsAgent)
                return text + " (reported by the program)";
            return text + Agent.Source switch
            {
                AgentSource.Structured => " (reported by the agent)",
                AgentSource.Manual => " (set by you)",
                AgentSource.Unknown => "",
                _ => " (detected)",
            };
        }
    }

    /// <summary>
    /// Whether this tab's group is the focused one. In split view each group has a
    /// selected tab. The unfocused group's selected tab keeps the active surface so it
    /// still reads as the open tab in that pane, with an underline distinguishing it.
    /// </summary>
    public bool IsGroupFocused
    {
        get => _isGroupFocused;
        set
        {
            if (SetProperty(ref _isGroupFocused, value))
                NotifyTabVisuals();
        }
    }

    /// <summary>Pointer hover, set by the view; reveals the close × and hover tint (VS Code style).</summary>
    public bool IsPointerOver
    {
        get => _isPointerOver;
        set
        {
            if (SetProperty(ref _isPointerOver, value))
                NotifyTabVisuals();
        }
    }

    private void NotifyTabVisuals()
    {
        OnPropertyChanged(nameof(CloseOpacity));
        OnPropertyChanged(nameof(CloseInteractive));
    }

    /// <summary>The × shows on the active tab and on hover; hidden (but space kept) otherwise. Never on pinned tabs.</summary>
    public double CloseOpacity => !IsPinned && (IsActive || IsPointerOver) ? 1.0 : 0.0;

    public bool CloseInteractive => !IsPinned && (IsActive || IsPointerOver);

    public string CloseAutomationName => $"Close {Header}";
    public string AutomationName => $"{Header}, {Subtitle}, {StateText}";
    public string TabAutomationId => $"Tab_{_tabInstanceId:N}";

    public string CloseAutomationId => $"TabClose_{_tabInstanceId:N}";

    public string AppTheme => _appTheme;

    /// <summary>Applies a saved or previewed app theme to this tab's chrome.</summary>
    public void ApplyAppTheme(string theme)
    {
        _appTheme = theme;
        _appTheme = _environment.ResolveTheme(_appTheme);
        OnPropertyChanged(nameof(AppTheme));
        OnPropertyChanged(nameof(TabTheme));
    }

    /// <summary>The theme this tab's header draws with: the session's theme override when it
    /// has one, otherwise the app's.</summary>
    public string TabTheme =>
        _environment.ResolveTheme(_session.Overrides.EffectiveTheme(_appTheme));

    /// <summary>e.g. "aes256-gcm@openssh.com • SHA256:…" once connected.</summary>
    public string ConnectionSummary
    {
        get => _connectionSummary;
        set => SetProperty(ref _connectionSummary, value);
    }

    /// <summary>Longer than <see cref="ConnectionSummary"/>, one fact per line, for the
    /// status bar's tooltip: what an SSH connection negotiated. Shown only while connected.</summary>
    public string ConnectionDetails
    {
        get => _connectionDetails;
        set => SetProperty(ref _connectionDetails, value);
    }

    public string Header => IsAppPage ? PageTitle(Page) : TitleOverride ?? Session.Name;

    // ---- second tab line (tells tabs of the same session apart) ----

    private string? _terminalTitle;

    /// <summary>
    /// OSC 0/2 title reported by the terminal page — the only process hint a host without
    /// tmux gives us for free. Null until something sets one.
    /// </summary>
    public string? TerminalTitle
    {
        get => _terminalTitle;
        private set
        {
            if (SetProperty(ref _terminalTitle, value))
                OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>The surface already caps titles at this length.</summary>
    private const int MaxTerminalTitleLength = 512;

    /// <summary>Called (UI thread) when the terminal page reports a new window title.</summary>
    public void ApplyTerminalTitle(string? title)
    {
        // The host chooses the title: line breaks, control characters and bidi overrides
        // (which can make a label read as another host) go, as for any label from the wire.
        var trimmed = AgentText.Sanitize(title, MaxTerminalTitleLength);
        // A tmux older than 2.6 has no #{==:} and sends our set-titles-string back verbatim;
        // that is noise, not a title, and the endpoint fallback beats showing it.
        if (string.IsNullOrEmpty(trimmed)
            || trimmed.Contains("#{", StringComparison.Ordinal)
            || (IsLocal && CommandTitle.IsLocalExecutableTitle(trimmed, Session.Local?.Executable)))
            TerminalTitle = null;
        else
            TerminalTitle = trimmed;
        if (ProgramTitle(TerminalTitle) is { } programTitle)
        {
            _lastProgramTitle = programTitle;
            // tmux pane titles outlive the program that set them, so a title already seen
            // before this command started may belong to an earlier program.
            if (RunningCommand is not null && programTitle != _staleProgramTitle
                && !_programTitleIsCurrent)
            {
                _programTitleIsCurrent = true;
                OnPropertyChanged(nameof(Subtitle));
            }
        }
        // A prompt-shaped title means the shell is drawing a prompt again. Persistent
        // sessions report the foreground shell name instead because tmux owns OSC titles.
        // These end a discovered command, but tmux can publish an old shell title
        // after an exact command start. Its OSC lifecycle owns completion instead.
        if (!_runningCommandIsExact && AgentDetection.IsShellTitle(TerminalTitle))
        {
            RunningCommand = null;
        }
    }

    private string? _runningCommand;
    private bool _runningCommandIsExact;

    // A persistent tab shows the running command over the title because tmux can report
    // an earlier program's title late. An agent's own title (Claude Code's conversation
    // topic) is better than its command name, so a program title that arrives after the
    // command started, and was not already showing before it, wins again.
    private bool _programTitleIsCurrent;
    private string? _lastProgramTitle;
    private string? _staleProgramTitle;

    /// <summary>The title as a program set it (status glyph removed), or null for a shell
    /// title or a bare process name, which is what tmux reports when nothing set a title.</summary>
    private static string? ProgramTitle(string? title)
    {
        if (title is null || AgentDetection.IsShellTitle(title))
            return null;
        var display = AgentDetection.WithoutStatusGlyph(title);
        return display != title || title.Any(char.IsWhiteSpace) ? display : null;
    }

    /// <summary>
    /// Program name of the command the terminal page saw start (Enter-gated discovery or
    /// OSC 133;C), shown while no fresher title exists: stock PS1s refresh the title only
    /// when the NEXT prompt is drawn, so mid-command the title still says the old cwd.
    /// </summary>
    public string? RunningCommand
    {
        get => _runningCommand;
        private set
        {
            if (SetProperty(ref _runningCommand, value))
                OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>Called (UI thread) when the page reports a command starting ("" = ended).</summary>
    public void ApplyRunningCommand(string? commandLine, bool exact = false)
    {
        var command = CommandTitle.ProgramName(commandLine);
        if (command != RunningCommand)
        {
            _staleProgramTitle = _lastProgramTitle;
            _programTitleIsCurrent = false;
        }
        RunningCommand = command;
        _runningCommandIsExact = exact && RunningCommand is not null;
        // The process title may still name the interpreter until tmux's next poll.
        if (IsAttachedToRemoteSession && exact && RunningCommand is null)
            TerminalTitle = null;
    }

    private string? _promptContext;

    /// <summary>Current location read from a known idle prompt: a local directory or a
    /// network CLI context.</summary>
    public string? PromptContext
    {
        get => _promptContext;
        private set
        {
            if (SetProperty(ref _promptContext, value))
                OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>The prompt parser's platform key. A network CLI context is a label, not
    /// an SFTP path, so current-folder fallback uses this value to exclude it.</summary>
    public string? PromptContextPlatform { get; private set; }

    private string? _reportedWorkingDirectory;
    private string? ReportedWorkingDirectory
    {
        get => _reportedWorkingDirectory;
        set
        {
            if (SetProperty(ref _reportedWorkingDirectory, value))
                OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>The terminal's working-directory tracker's report
    /// (<c>WorkingDirectoryTracker.ReportedPath</c>): null when the shell has not reported,
    /// a later prompt contradicted it, or another host is reporting. Location evidence, not
    /// a command-end signal.</summary>
    public void ApplyReportedWorkingDirectory(string? path)
    {
        // A new location invalidates the previous prompt's display label. Once the
        // new prompt is painted, prefer its spelling (including ~ for custom homes). A
        // report withdrawn by a newer prompt leaves that prompt's label in place.
        if (path is not null && ReportedWorkingDirectory != path)
            PromptContext = null;
        ReportedWorkingDirectory = path;
    }

    /// <summary>A recognized prompt means the shell is idle in this location.</summary>
    public void ApplyPromptContext(string? context, string? platform = null)
    {
        var trimmed = context?.Trim();
        PromptContext = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        PromptContextPlatform = string.IsNullOrWhiteSpace(platform) ? null : platform;
        if (!_runningCommandIsExact)
            RunningCommand = null;
    }

    /// <summary>
    /// The tab's second line, best available: what a program set as the title, else the
    /// running command the page saw start, else the cwd from a prompt-shaped title, else
    /// the endpoint. A persistent session gives a newer Enter-gated command priority over
    /// tmux's window title because tmux can publish the previous foreground process late.
    /// The endpoint is always known, so this never returns empty.
    /// </summary>
    public string Subtitle
    {
        get
        {
            if (IsOnboarding)
                return "Setup resesh";
            if (Page == AppPage.Settings)
                return SettingsCatalog.SectionTitle(SettingsSection);
            if (Page == AppPage.Import)
                return "Review sessions";
            var attached = IsAttachedToRemoteSession;
            if (attached && RunningCommand is { } persistentCommand && !_programTitleIsCurrent)
                return persistentCommand;
            if (TerminalTitle is not { } title)
                return RunningCommand ?? PromptContext ?? (attached ? ReportedWorkingDirectory : null) ?? FallbackSubtitle;
            // tmux deliberately reports the shell name to retire sticky program/agent
            // titles. Keep that signal, but display its reported location while idle.
            if (attached && AgentDetection.IsShellTitle(title)
                && !AgentDetection.TryGetShellPromptDirectory(title, out _))
                return PromptContext ?? ReportedWorkingDirectory ?? title;
            if (!AgentDetection.TryGetShellPromptDirectory(title, out var directory))
                return AgentDetection.WithoutStatusGlyph(title); // a program's own title beats a guessed command name
            return RunningCommand ?? PromptContext ?? directory;
        }
    }

    /// <summary>What the endpoint texts describe: the live connection while there is one,
    /// otherwise the session as the next connect will use it.</summary>
    private Session EndpointSession => _connectedSession ?? Session;

    /// <summary>Shown until a title arrives, and on hosts that never send one (network gear).</summary>
    private string FallbackSubtitle
    {
        get
        {
            if (PlaybackPath is not null)
                return Path.GetFileName(PlaybackPath);
            var session = EndpointSession;
            if (session.IsLocal)
            {
                var directory = Environment.ExpandEnvironmentVariables(
                    session.Local?.StartingDirectory?.Trim() ?? "");
                return string.IsNullOrEmpty(directory)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                    : directory;
            }
            if (session.IsSerial)
                return session.Serial?.PortName ?? "serial";
            var username = session.IsTelnet ? "" : _environment.LoginUsername(session);
            return string.IsNullOrEmpty(username)
                ? session.Host
                : $"{username}@{session.Host}";
        }
    }

    public string Endpoint => IsAppPage
        ? ""
        : SessionEndpoint.Format(EndpointSession, new() { Username = _environment.LoginUsername(EndpointSession), ShowDefaultPort = true, ShowProtocol = true, LocalShell = LocalShellDisplay.FullPath });

    public string StateText => Page switch
    {
        AppPage.Welcome => "setup",
        AppPage.Settings => "changes apply immediately",
        AppPage.Import => "review before importing",
        _ => State switch
        {
            TabConnectionState.Connecting => IsLocal ? "starting…" : "connecting…",
            TabConnectionState.Connected when IsLocal => HasUnseenOutput ? "running — new output" : "running",
            TabConnectionState.Connected => HasUnseenOutput ? "connected — new output" : "connected",
            TabConnectionState.Playback => "recording playback",
            TabConnectionState.Page => "",
            TabConnectionState.Exited => ExitCode is { } code ? $"exited (code {code})" : "exited",
            _ => IsLocal ? "failed" : "disconnected",
        },
    };

    // ---- Pin state (browser-style: pinned tabs can't be closed without unpinning) ----

    private bool _isPinned;

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (SetProperty(ref _isPinned, value))
            {
                NotifyTabVisuals(); // the × hides while pinned
            }
        }
    }

    // ---- Lock state (per plan: password held in memory only; never persisted) ----

    private bool _isLocked;
    private string? _lockPassword;

    public bool IsLocked
    {
        get => _isLocked;
        private set
            => SetProperty(ref _isLocked, value);
    }

    /// <summary>The session's colour tag, "" for none. Never null: generated x:Bind code skips
    /// function updates when a nullable string becomes null, so removing a tag would leave the
    /// tab's tag line and accent bar in the old colour.</summary>
    public string ColorTag => Session.ColorTag ?? "";

    /// <summary>Set while locked-out after repeated failed unlock attempts.</summary>
    public DateTimeOffset LockoutUntil { get; private set; } = DateTimeOffset.MinValue;

    private int _failedUnlockAttempts;

    public void Lock(string password)
    {
        _lockPassword = password;
        _failedUnlockAttempts = 0;
        IsLocked = true;
    }

    /// <summary>False on wrong password; three misses start a 30-second lockout.</summary>
    public bool TryUnlock(string password)
    {
        if (DateTimeOffset.Now < LockoutUntil)
            return false;

        if (password == _lockPassword)
        {
            _lockPassword = null;
            _failedUnlockAttempts = 0;
            IsLocked = false;
            return true;
        }

        if (++_failedUnlockAttempts >= 3)
        {
            LockoutUntil = DateTimeOffset.Now.AddSeconds(30);
            _failedUnlockAttempts = 0;
        }
        return false;
    }
}

/// <summary>A native page the app hosts in a tab instead of a terminal session.</summary>
public enum AppPage
{
    None,
    Welcome,
    Settings,
    Import,
}
