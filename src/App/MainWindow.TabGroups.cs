using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Resesh.App.Controls;
using Resesh.App.Dialogs;
using Resesh.App.Terminal;
using Resesh.App.ViewModels;
using Resesh.Core.Input;
using Resesh.Core.Layout;
using Resesh.Core.Models;
using Resesh.Core.Recording;
using Microsoft.UI.Windowing;
using Windows.System;
using Windows.Graphics;

namespace Resesh.App;

// Opening tabs (sessions, app pages, recordings), the window as host of its tab groups
// (ITabGroupHost), and browser-style pinned tabs.
public sealed partial class MainWindow
{
    /// <summary>Launch-time entry for App's --open argument (the automated test rig).</summary>
    public void OpenSessionFromLaunch(Session session) => ConnectSession(session);

    /// <summary>Shows this window in front, restoring it if minimized, for a launch redirected here.</summary>
    public void BringToFront()
    {
        if (Program.Profile.IsBackground)
        {
            ShowInBackground();
            return;
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        Interop.WindowAlerts.BringToForeground(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    /// <summary>Shows this window behind the others without taking focus, for --background
    /// runs that automated checks drive while the user keeps working.</summary>
    public void ShowInBackground()
    {
        AppWindow.Show(activateWindow: false);
        Interop.WindowAlerts.SendToBack(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    public bool IsWindowHidden { get; private set; }
    public bool IsWindowActive { get; private set; } = !Program.Profile.IsBackground;
    public bool IsSystemSuspended => _powerMonitor.IsSuspended;
    private bool _lastSyncedSuspended;

    private void UpdateWindowActivation(bool active)
    {
        var changed = IsWindowActive != active;
        IsWindowActive = active;
        if (!active)
            OnPointerReleasedForFocus();
        UpdateWindowHidden(forceSync: changed);
    }

    /// <summary>A minimized, hidden, display-off, locked, or suspended window shows nothing,
    /// so its terminals stop drawing and its animations/timers pause until it is back on screen.</summary>
    private void UpdateWindowHidden() => UpdateWindowHidden(forceSync: false);

    private void UpdateWindowHidden(bool forceSync)
    {
        var hidden = !AppWindow.IsVisible
            || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }
            || _powerMonitor.IsSystemInactive;
        var suspended = _powerMonitor.IsSuspended;
        if (!forceSync && hidden == IsWindowHidden && suspended == _lastSyncedSuspended)
            return;
        var hiddenChanged = hidden != IsWindowHidden;
        IsWindowHidden = hidden;
        _lastSyncedSuspended = suspended;
        foreach (var groupView in _groupViews.Values)
            groupView.SyncTerminalVisibility();
        if (hiddenChanged)
        {
            App.RefreshProcessEfficiencyMode();
            if (!hidden)
                UpdateTitleBarRegions();
        }
    }

    public void OpenWelcomeIfNeeded()
    {
        if (App.Settings.Current.OnboardingCompleted == false)
            OpenWelcome();
    }

    /// <summary>Shows an app page in the tab strip: selects the tab already hosting it,
    /// or opens one in the focused group with the view <paramref name="createView"/> builds.</summary>
    private TabViewModel OpenAppPage(AppPage page, Func<TabViewModel, UIElement> createView, bool followShownWorkspace = false)
    {
        if (ViewModel.FindAppPage(page) is { } existing)
        {
            var existingGroup = ViewModel.GroupOf(existing);
            // A page that belongs to the app rather than a workspace comes to the one shown,
            // instead of switching back to the workspace it was opened in.
            if (followShownWorkspace && ViewModel.IsBackgroundGroup(existingGroup))
            {
                MoveTabBetweenGroups(existing, ViewModel.FocusedGroup, ViewModel.FocusedGroup.Tabs.Count);
                return existing;
            }
            existingGroup.SelectedTab = existing;
            FocusGroup(existingGroup);
            return existing;
        }

        var group = ViewModel.FocusedGroup;
        var tab = TabViewModel.CreateAppPage(page, _viewModelEnvironment);
        ViewModel.AttachTab(tab, group, group.Tabs.Count);
        var view = createView(tab);
        tab.View = view;
        _groupViews[group].AddTerminal(view);
        return tab;
    }

    /// <summary>Opens an import review tab; completes when the user imports (with the
    /// outcome) or closes the tab (null). Each review gets its own tab.</summary>
    internal Task<ImportOutcome?> ReviewImportAsync(Core.Import.ImportScanResult scan, string sourceName)
    {
        var group = ViewModel.FocusedGroup;
        var tab = TabViewModel.CreateAppPage(AppPage.Import, _viewModelEnvironment);
        ViewModel.AttachTab(tab, group, group.Tabs.Count);
        var fallback = new WeakReference<MainWindow>(this);
        MainWindow? Host() => App.WindowFor(tab) ?? (fallback.TryGetTarget(out var window) ? window : null);
        var view = new ImportView(scan, sourceName);
        view.CloseRequested += () => Host()?.CloseTabCore(tab);
        view.ManageIdentitiesRequested += () => { if (Host() is { } host) _ = host.ShowSettingsAsync(GlobalSettingsTarget.Identities); };
        tab.View = view;
        _groupViews[group].AddTerminal(view);
        group.SelectedTab = tab;
        FocusGroup(group);
        return view.Completion;
    }

    // Welcome can be dragged to another window, so its actions go to the window hosting it now.
    private void OpenWelcome() => OpenAppPage(AppPage.Welcome, tab =>
    {
        var fallback = new WeakReference<MainWindow>(this);
        MainWindow? HostOrNull() => App.WindowFor(tab) ?? (fallback.TryGetTarget(out var window) ? window : null);
        MainWindow Host() => HostOrNull() ?? throw new InvalidOperationException("The tab is no longer in a window.");
        var view = new OnboardingView(
            App.Settings.Current,
            App.PreviewThemeInAllWindows,
            Core.Local.LocalShellDiscovery.DefaultProfile(
                App.Store, App.Settings.Current.DefaultLocalProfileId, App.AvailableLocalShells)?.Name);
        view.FinishRequested += () => HostOrNull()?.FinishOnboarding(tab, view);
        view.NewSessionRequested += () => { if (HostOrNull() is { } host) _ = host.OpenSessionEditorAsync(existing: null, defaultFolder: ""); };
        view.LocalShellRequested += () => HostOrNull()?.OpenDefaultLocalProfile();
        view.ManageIdentitiesRequested += () => { if (HostOrNull() is { } host) _ = host.ShowSettingsAsync(GlobalSettingsTarget.Identities); };
        view.ReviewImport = (scan, source) => Host().ReviewImportAsync(scan, source);
        return view;
    });

    private void FinishOnboarding(TabViewModel tab, OnboardingView view)
    {
        if (!ViewModel.AllTabs.Contains(tab))
            return;

        if (!App.SaveSettings(view.Complete()))
            return;
        view.MarkCompleted();
        CloseTabCore(tab);
    }

    /// <summary>Opens a tab for the session and starts its terminal + shell lifecycle
    /// (SSH connect or local ConPTY launch, per the session's kind).</summary>
    private TabViewModel ConnectSession(
        Session session,
        TabGroupViewModel? group = null,
        bool trackRecent = true,
        int? resumeTmuxSlot = null,
        TabViewModel? insertAfter = null,
        bool userInitiated = true,
        bool waitForPointerRelease = false)
    {
        session = App.Store.Find(session.Id) ?? session; // callers may hold an older copy
        var tab = ViewModel.Connect(session, group, insertAfter);
        var targetGroup = ViewModel.GroupOf(tab);
        var view = new TerminalTabView(
            tab, App.Credentials, App.KnownHosts, App.SshKeys, resumeTmuxSlot);
        WireTerminalWindowEvents(tab, view);
        tab.View = view;
        _groupViews[targetGroup].AddTerminal(view, focusIfSelected: false);
        view.SetRulerPresentation(ViewModel.IsSplit, tab.IsGroupFocused);
        if (!ViewModel.IsBackgroundGroup(targetGroup))
        {
            if (userInitiated && !ReferenceEquals(ViewModel.FocusedGroup, targetGroup))
                FocusGroup(targetGroup, userInitiated: true);
            if (ReferenceEquals(targetGroup.SelectedTab, tab)
                && (userInitiated || ReferenceEquals(ViewModel.FocusedGroup, targetGroup)))
                FocusTabContent(tab, userInitiated, waitForPointerRelease);
        }
        if (trackRecent && App.Store.Find(session.Id) is not null)
        {
            try { App.Settings.RecordRecentSession(session.Id); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                App.ReportRecoverableError(exception);
            }
        }
        return tab;
    }

    private static void WireTerminalWindowEvents(TabViewModel tab, TerminalTabView view)
    {
        view.ShortcutRequested += (id, chord) => App.WindowFor(tab)?.ExecuteShortcut(id, chord, tab);
        view.FilePaneOpenChanged += () =>
        {
            if (view.IsFilePaneOpen && App.WindowFor(tab) is { } owner &&
                owner.Root.ActualWidth < 1200 && owner._sessionsPaneOpen && !owner._paneOverlay)
                owner.SetSessionsPaneOpen(false);
        };
        view.FocusReady += () => App.WindowFor(tab)?.OnTerminalFocusReady(tab);
        view.Connected += () => App.WindowFor(tab)?.OnTabConnected(tab);
        view.InternalChromeFocused += () => App.WindowFor(tab)?.CancelTerminalFocus();
        view.UnlockRequested += () => { if (App.WindowFor(tab) is { } owner) _ = owner.HandleUnlockAsync(tab, view); };
        view.IconSuggested += key =>
        {
            if (App.WindowFor(tab) is { } owner && App.Store.Find(tab.Session.Id) is { Icon: null } current)
            {
                try { owner.ViewModel.UpdateSession(current with { Icon = key }, null); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    App.ReportRecoverableError(exception);
                }
            }
        };
        view.LoginChanged += (session, password) =>
        {
            if (App.WindowFor(tab) is { } owner)
            {
                try { owner.ViewModel.UpdateLogin(session, password); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    App.ReportRecoverableError(exception);
                }
            }
        };
        view.AgentAlert += (sender, snapshot) => App.WindowFor(tab)?.OnAgentAlert(sender, snapshot);
        tab.CompletionRequested += completion => App.WindowFor(tab)?.OnCommandCompletion(tab, completion);
    }

    private async Task<string?> PickRecordingFileAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
            };
            picker.FileTypeFilter.Add(".cast");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            return (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception exception)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Recording could not open", exception.Message);
            return null;
        }
    }

    private async Task OpenRecordingPathAsync(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var recording = await Task.Run(() => AsciicastReader.Read(fullPath));
            OpenRecording(recording, fullPath);
        }
        catch (Exception exception)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Recording could not open", exception.Message);
        }
    }

    private TabViewModel OpenRecording(TerminalRecording recording, string path)
    {
        var name = string.IsNullOrWhiteSpace(recording.Title)
            ? Path.GetFileNameWithoutExtension(path)
            : recording.Title;
        var session = new Session
        {
            Name = name,
            Kind = SessionKind.Local,
            Local = new LocalTarget
            {
                StartingDirectory = Path.GetDirectoryName(path) ?? "",
            },
        };
        var tab = ViewModel.Connect(session);
        tab.StartPlayback(path);
        tab.ConnectionSummary = "read-only asciicast";

        var player = new TerminalPlayerView(recording);
        player.CloseRequested += () => { if (App.WindowFor(tab) is { } owner) _ = owner.RequestCloseTabAsync(tab); };
        player.ShortcutRequested += (id, chord) => App.WindowFor(tab)?.ExecuteShortcut(id, chord, tab);
        tab.View = player;
        _groupViews[ViewModel.GroupOf(tab)].AddTerminal(player);
        return tab;
    }

    /// <summary>Launch-time entry for recording playback and the automated smoke rig.</summary>
    public void OpenRecordingFromLaunch(string path) =>
        OpenRecording(AsciicastReader.Read(path), Path.GetFullPath(path));

    // ---- ITabGroupHost ----

    /// <summary>Counts explicit focus choices (<see cref="FocusGroup"/>), so a queued re-assert
    /// of one can tell whether a later choice has replaced it.</summary>
    private int _focusIntent;

    /// <summary>Focuses a pane because the user or the app chose it. Revealing a tab in a
    /// background workspace (a notification, an app page that is already open there) brings
    /// its workspace back first. A pane that is neither shown nor parked here (closed, or in
    /// a workspace being discarded) is ignored, so the focused pane is always a shown one.</summary>
    /// <remarks>Panes laid out by the same change select their tabs as they load, and a
    /// selection focuses its pane (<see cref="FocusGroupForSelection"/>). The choice is
    /// re-asserted once they settle, unless another explicit choice came after it. A choice
    /// the user made (<paramref name="userInitiated"/>: a split, zoom or close they asked for)
    /// then also focuses the pane's terminal while they type in search, as the command would
    /// from the terminal; the app's own choices leave a focus held by search alone.</remarks>
    public void FocusGroup(TabGroupViewModel group, bool userInitiated = false)
    {
        if (ViewModel.IsBackgroundGroup(group))
        {
            if (ParkedWorkspaceOf(group) is not { } workspace)
                return;
            ShowWorkspace(workspace, focusTerminal: false);
        }
        if (!ViewModel.Groups.Contains(group))
            return;
        SetFocusedGroup(group);
        var intent = ++_focusIntent;
        var cancelCount = _terminalFocus.CancellationCount;
        DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (intent != _focusIntent || !ViewModel.Groups.Contains(group))
                return;
            if (!ReferenceEquals(ViewModel.FocusedGroup, group))
            {
                SetFocusedGroup(group);
                ViewModel.SyncGroupFocus();
            }
            else if (!userInitiated)
                return;
            if (group.SelectedTab is { } selected && _terminalFocus.CancellationCount == cancelCount)
                FocusTabContent(selected, userInitiated);
        });
    }

    /// <summary>A pane's tab strip changed its selection, which focuses a shown pane as a
    /// click on it would. It is not a choice <see cref="FocusGroup"/> re-asserts, and a pane
    /// that is not shown never takes focus this way.</summary>
    public void FocusGroupForSelection(TabGroupViewModel group)
    {
        if (ViewModel.Groups.Contains(group))
            SetFocusedGroup(group);
    }

    private void SetFocusedGroup(TabGroupViewModel group)
    {
        ViewModel.FocusedGroup = group;
        ViewModel.NotifyActiveTabChanged();
        UpdateRulerPresentations();
        AssertFocusShown();
    }

    /// <summary>Checks in debug builds that the focused pane is one the window shows.</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private void AssertFocusShown() =>
        System.Diagnostics.Debug.Assert(
            ViewModel.Groups.Contains(ViewModel.FocusedGroup),
            "The focused pane is not shown.");

    private void UpdateRulerPresentations()
    {
        foreach (var tab in ViewModel.AllTabs)
        {
            if (tab.View is TerminalTabView view)
                view.SetRulerPresentation(ViewModel.IsSplit, tab.IsGroupFocused);
        }

        RepaintSplitterLines();
    }

    private void RepaintSplitterLines()
    {
        foreach (var (splitter, line) in _splitterLines)
            line.Background = SplitterBrush(line, _activeSplitters.Contains(splitter));
        UpdatePaneFocusFrame();
    }

    /// <summary>THE close pathway: X button, Ctrl+F4, context menu, and middle-click all land here.</summary>
    /// <remarks>Callers fire and forget, so failures are reported here rather than lost. A
    /// close in flight claims its tab; a second request for it while the first waits on a
    /// dialog is dropped.</remarks>
    public async Task RequestCloseTabAsync(TabViewModel tab)
    {
        if (_windowClosed || !ViewModel.TryBeginClose(tab))
            return;
        try
        {
            await RequestCloseClaimedTabAsync(tab);
        }
        catch (Exception ex)
        {
            App.ReportRecoverableError(ex);
        }
        finally
        {
            ViewModel.EndClose(tab);
        }
    }

    /// <summary>Whether a close that awaited a dialog or the network may still act on the tab:
    /// meanwhile it may have closed itself, been dragged to another window, or this window
    /// may have closed.</summary>
    private bool CanStillClose(TabViewModel tab) => !_windowClosed && ViewModel.Owns(tab);

    /// <summary>The open window that holds the tab now, for a single-tab close whose dialog was
    /// answered: the answer was about the tab, so if it was dragged to another window
    /// meanwhile the close follows it there. Null once the tab has closed.</summary>
    private MainWindow? CloseOwnerOf(TabViewModel tab) =>
        CanStillClose(tab) ? this
        : App.WindowFor(tab) is { _windowClosed: false } other ? other
        : null;

    private async Task RequestCloseClaimedTabAsync(TabViewModel tab)
    {
        var plan = ViewModel.PlanClose(tab, App.Settings.Current.ConfirmCloseActiveSessions);
        switch (plan.Kind)
        {
            case TabCloseKind.Now:
                CloseTabCore(tab, userInitiated: true);
                return;
            case TabCloseKind.ConfirmPersistent when tab.View is TerminalTabView tmuxView:
                await RequestCloseTmuxTabAsync(tab, tmuxView, plan);
                return;
        }

        // A pinned tab needs the extra deliberate step; one dialog covers both.
        if (!await ConfirmAsync(plan.Title, plan.Message, plan.PrimaryText, acceptY: true)
            || CloseOwnerOf(tab) is not { } owner)
            return;
        if (plan.Kind == TabCloseKind.ConfirmPinned && tab.IsPinned)
            owner.TogglePin(tab);
        owner.CloseTabCore(tab, userInitiated: true);
    }

    private async Task RequestCloseTmuxTabAsync(TabViewModel tab, TerminalTabView view, TabClosePlan plan)
    {
        var dialog = new ConfirmDialog(plan.Title, plan.Message, plan.PrimaryText)
        {
            XamlRoot = Root.XamlRoot,
            AcceptsY = true,
            OptionText = "End persistent session",
            Note = "This ends everything running in the persistent session. Leave the check box clear to keep it running.",
        };

        if (!await dialog.ConfirmAsync() || CloseOwnerOf(tab) is null)
            return;
        if (dialog.IsOptionChecked && !await view.TryEndRemoteSessionAsync())
        {
            if (CloseOwnerOf(tab) is { } failedOwner)
                await failedOwner.ShowEndRemoteSessionFailureAsync(tab);
            return;
        }
        if (CloseOwnerOf(tab) is not { } owner)
            return;
        if (tab.IsPinned)
            owner.TogglePin(tab);
        owner.CloseTabCore(tab, userInitiated: true);
    }

    /// <summary>Bulk close: the context menu's close others, to the right, in the group, and
    /// all. Tabs another close has already claimed are left to it.</summary>
    public async Task RequestCloseManyAsync(IReadOnlyList<TabViewModel> tabs, string description)
    {
        if (_windowClosed)
            return;
        // Bulk closes never touch pinned tabs.
        var claimed = tabs.Where(t => !t.IsPinned).Distinct().Where(ViewModel.TryBeginClose).ToList();
        try
        {
            await RequestCloseClaimedManyAsync(claimed, description);
        }
        catch (Exception ex)
        {
            App.ReportRecoverableError(ex);
        }
        finally
        {
            foreach (var tab in claimed)
                ViewModel.EndClose(tab);
        }
    }

    private async Task RequestCloseClaimedManyAsync(IReadOnlyList<TabViewModel> tabs, string description)
    {
        if (tabs.Count == 0)
            return;
        if (!App.Settings.Current.ConfirmCloseActiveSessions)
        {
            foreach (var tab in tabs)
                CloseTabCore(tab);
            return;
        }

        var message = MainViewModel.CloseManyMessage(tabs, description);
        var persistent = tabs.Where(t => t.IsAttachedToRemoteSession && t.View is TerminalTabView).ToList();
        if (persistent.Count > 0)
        {
            await RequestCloseManyWithTmuxAsync(tabs, persistent, message);
            return;
        }
        if (!await ConfirmAsync("Close Tabs", message, "Close", acceptY: true) || _windowClosed)
            return;
        // CloseTabCore skips tabs that closed or left the window during the dialog.
        foreach (var tab in tabs)
            CloseTabCore(tab);
    }

    /// <summary>Bulk close that can also end the tabs' persistent shells — otherwise each
    /// one is left detached on its host and turns up again at the next connect.</summary>
    private async Task RequestCloseManyWithTmuxAsync(
        IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel> persistent, string message)
    {
        var dialog = new ConfirmDialog("Close Tabs", message, "Close")
        {
            XamlRoot = Root.XamlRoot,
            AcceptsY = true,
            OptionText = persistent.Count == 1
                ? "End the persistent session of the connected tab"
                : $"End the persistent sessions of {persistent.Count} connected tabs",
            Note = "This ends everything running in those sessions. Leave the check box clear to keep them running.",
        };
        if (!await dialog.ConfirmAsync() || _windowClosed)
            return;

        var failed = new HashSet<TabViewModel>();
        if (dialog.IsOptionChecked)
        {
            // Only the shells of tabs still here: a tab dragged to another window during
            // the dialog left this close behind, and a closed one has no view to ask.
            var results = await Task.WhenAll(persistent
                .Where(tab => CanStillClose(tab) && tab.View is TerminalTabView)
                .Select(async tab =>
                    (tab, ended: await ((TerminalTabView)tab.View!).TryEndRemoteSessionAsync())));
            failed.UnionWith(results.Where(result => !result.ended).Select(result => result.tab));
        }
        if (_windowClosed)
            return;
        // A tab whose shell could not be ended stays open so the user can retry from it.
        // CloseTabCore skips tabs that closed or left the window while this waited.
        foreach (var tab in tabs.Where(tab => !failed.Contains(tab)))
            CloseTabCore(tab);
        failed.RemoveWhere(tab => !CanStillClose(tab));
        if (failed.Count > 0)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Could Not End Remote Sessions", failed.Count == 1
                ? $"The persistent session for \"{failed.First().Header}\" could not be ended, so its tab was left open. Check the connection and try again."
                : $"{failed.Count} persistent sessions could not be ended, so their tabs were left open. Check the connections and try again.");
        }
    }

    /// <summary>Closes the tab now. Does nothing for a tab the window no longer holds (closed
    /// already, or moved to another window), so a late caller can't throw midway.</summary>
    /// <paramref name="userInitiated"/>: the user closed it, so the tab that takes its place
    /// gets keyboard focus even while they type in search, as it would from the terminal.
    private void CloseTabCore(TabViewModel tab, bool userInitiated = false)
    {
        RemoveTabCore(tab, dispose: true);
        if (userInitiated && ViewModel.FocusedGroup.SelectedTab is { } next)
            FocusTabContent(next, userInitiated: true);
    }

    /// <summary>THE way a tab leaves this window: closed, with its view disposed, or handed to
    /// another window with its session still running. Its pane picks a neighbour and settles
    /// before any terminal changes visibility, and a pane left empty collapses unless the
    /// caller is about to rebuild or drop the panes itself.</summary>
    private void RemoveTabCore(TabViewModel tab, bool dispose, bool collapseEmptyPane = true)
    {
        if (ViewModel.TryGroupOf(tab) is not { } group || !_groupViews.TryGetValue(group, out var groupView))
        {
            Trace($"RemoveTabCore: '{tab.Header}' is no longer in this window; nothing to remove");
            return;
        }
        Trace($"RemoveTabCore: removing '{tab.Header}' dispose={dispose} selected={ReferenceEquals(group.SelectedTab, tab)}");
        _terminalFocus.CancelFor(tab);
        if (dispose && tab.View is OnboardingView onboarding)
            onboarding.CancelPreview();
        groupView.CloseTerminal(
            tab.View as UIElement,
            () => ViewModel.DetachTab(tab),
            dispose ? () => (tab.View as IDisposable)?.Dispose() : () => { });
        if (dispose)
            tab.View = null;
        Trace($"RemoveTabCore: done; selected now '{group.SelectedTab?.Header ?? "(null)"}'");
        if (collapseEmptyPane)
            CollapseGroupIfEmpty(group);
    }

    public void SplitRight(TabViewModel tab)
    {
        EndZoomForLayoutChange();
        var sourceGroup = ViewModel.GroupOf(tab);
        if (sourceGroup.Tabs.Count > 1)
            SplitTab(tab, sourceGroup, SplitDirection.Right);
    }

    public void SplitDown(TabViewModel tab)
    {
        EndZoomForLayoutChange();
        var sourceGroup = ViewModel.GroupOf(tab);
        if (sourceGroup.Tabs.Count > 1)
            SplitTab(tab, sourceGroup, SplitDirection.Down);
    }

    public void SplitTab(TabViewModel tab, TabGroupViewModel targetGroup, SplitDirection direction)
    {
        EndZoomForLayoutChange();
        var sourceGroup = ViewModel.GroupOf(tab);
        if (ReferenceEquals(sourceGroup, targetGroup) && sourceGroup.Tabs.Count <= 1)
            return;

        CapturePaneMotion();
        var newGroup = new TabGroupViewModel();
        _groupLayout.Split(targetGroup, newGroup, direction);
        ViewModel.Groups.Add(newGroup);
        SyncGroupOrder();
        AttachGroupView(newGroup);
        ViewModel.OnGroupsChanged();

        // Splitting the tab a pane shows: its new pane starts where the tab was shown.
        if (ReferenceEquals(sourceGroup, targetGroup) && ReferenceEquals(sourceGroup.SelectedTab, tab))
            StepPaneAside(_groupViews[newGroup], _groupViews[sourceGroup]);
        // The tab strip snaps; the panes move once the layout is rebuilt.
        _groupViews[sourceGroup].SuppressTabMotion();
        // Every split is one the user asked for (a key, a menu, a tab dropped on a pane edge).
        MoveTabBetweenGroups(tab, newGroup, 0, userInitiated: true);
        RebuildGroupLayout();
    }

    public void SetTabContentDropTargetsVisible(bool visible) =>
        App.SetTabContentDropTargetsVisible(visible);

    internal void SetTabContentDropTargetsVisibleCore(bool visible)
    {

        foreach (var groupView in _groupViews.Values)
            groupView.SetContentDropTargetVisible(visible);

    }

    public void MoveTabBetweenGroups(TabViewModel tab, TabGroupViewModel targetGroup, int targetIndex, bool userInitiated = false)
    {
        var source = ViewModel.GroupOf(tab);
        if (source == targetGroup)
            return;

        PlaceTab(tab, targetGroup, targetIndex, select: true);
        FocusGroup(targetGroup, userInitiated);
        // The setter no-ops when targetGroup was already focused; the moved tab still
        // needs its group-focus flag refreshed.
        ViewModel.SyncGroupFocus();
        CollapseGroupIfEmpty(source);
    }

    public void TransferTabToGroup(
        TabViewModel tab,
        ITabGroupHost sourceHost,
        TabGroupViewModel targetGroup,
        int targetIndex)
    {
        if (ReferenceEquals(sourceHost, this))
        {
            MoveTabBetweenGroups(tab, targetGroup, targetIndex);
            return;
        }

        sourceHost.DetachTabForTransfer(tab);
        ViewModel.AttachTab(tab, targetGroup, targetIndex);
        if (tab.View is UIElement view)
            _groupViews[targetGroup].AddTerminal(view);

        FocusGroup(targetGroup);
        ViewModel.SyncGroupFocus();
    }

    public void DetachTabForTransfer(TabViewModel tab) => RemoveTabCore(tab, dispose: false);

    /// <summary>A tab dropped on the desktop opens in a new window there, the size of this
    /// window restored, with the tab under the pointer at <paramref name="drop"/> (physical
    /// pixels). A window's only tab moves its window instead, rather than leaving an empty one
    /// behind. <paramref name="grab"/> is where the pointer would hold the tab as the first in
    /// this window's only pane, in DIPs from the corner of the pane area.</summary>
    public void TearOffTab(TabViewModel tab, Windows.Foundation.Point grab, PointInt32 drop)
    {
        if (ViewModel.TryGroupOf(tab) is null
            || Root.XamlRoot is not { } xamlRoot
            || Interop.WindowFrame.ClientOrigin(WinRT.Interop.WindowNative.GetWindowHandle(this)) is not { } client)
            return;

        var scale = xamlRoot.RasterizationScale;
        var area = GroupArea.TransformToVisual(Root).TransformPoint(default);
        // The frame between the window's corner and its content is measured, not assumed.
        var grabX = client.X - AppWindow.Position.X + (int)Math.Round((area.X + grab.X) * scale);
        var grabY = client.Y - AppWindow.Position.Y + (int)Math.Round((area.Y + grab.Y) * scale);
        var (width, height) = _normalWindowBounds is { } normal
            ? (normal.Width, normal.Height)
            : (AppWindow.Size.Width, AppWindow.Size.Height);
        var workArea = DisplayArea.GetFromPoint(drop, DisplayAreaFallback.Nearest).WorkArea;
        var bounds = WindowLayout.TornOff(drop.X, drop.Y, grabX, grabY, width, height,
            new PixelRect(workArea.X, workArea.Y, workArea.Width, workArea.Height));

        if (ViewModel.AllTabs.All(other => ReferenceEquals(other, tab)))
        {
            MoveWindowTo(bounds);
            return;
        }
        var window = App.OpenNewWindow(bounds);
        window.TransferTabToGroup(tab, this, window.ViewModel.FocusedGroup, 0);
    }

    /// <summary>THE way a tab moves to a place in a pane of this window, its own or another,
    /// with its view. The pane it leaves picks a neighbour (<see cref="TabGroupViewModel.RemoveTab"/>);
    /// focus, and collapsing a pane left empty, are the caller's, as is the target's selection
    /// unless <paramref name="select"/> asks for the moved tab.</summary>
    private void PlaceTab(TabViewModel tab, TabGroupViewModel target, int index, bool select = false)
    {
        var source = ViewModel.GroupOf(tab);
        if (ReferenceEquals(source, target))
        {
            var current = target.Tabs.IndexOf(tab);
            var destination = Math.Clamp(index, 0, target.Tabs.Count - 1);
            if (current != destination)
                target.Tabs.Move(current, destination);
            if (select)
                target.SelectedTab = tab;
            return;
        }

        source.RemoveTab(tab);
        target.Tabs.Insert(Math.Clamp(index, 0, target.Tabs.Count), tab);
        if (select)
            target.SelectedTab = tab;
        if (tab.View is UIElement view)
        {
            _groupViews[source].RemoveTerminal(view);
            _groupViews[target].AddTerminal(view);
        }
    }

    private void CollapseGroupIfEmpty(TabGroupViewModel group)
    {
        if (ViewModel.IsBackgroundGroup(group))
        {
            PruneParkedGroup(group);
            return;
        }
        EndZoomIfEmpty(group);
        if (!ViewModel.IsSplit || group.Tabs.Count > 0)
            return;

        CapturePaneMotion();
        // Removing the group moves the view model's focus on its own, so ask first.
        var wasFocused = ReferenceEquals(ViewModel.FocusedGroup, group);
        if (!_groupLayout.Remove(group))
            return;
        DropGroupView(group);
        SyncGroupOrder();

        if (wasFocused)
            FocusGroup(_groupLayout.Values[0]);
        ViewModel.OnGroupsChanged();
        RebuildGroupLayout();
    }

    private void SyncGroupOrder()
    {
        var ordered = _groupLayout.Values;
        for (var targetIndex = 0; targetIndex < ordered.Count; targetIndex++)
        {
            var currentIndex = ViewModel.Groups.IndexOf(ordered[targetIndex]);
            if (currentIndex != targetIndex)
                ViewModel.Groups.Move(currentIndex, targetIndex);
        }
    }

    private void RebuildGroupLayout()
    {
        // A group view keeps its parent even after the old root grid leaves the visual tree.
        // Detach every leaf before the recursive layout is rebuilt around the same views.
        foreach (var groupView in _groupViews.Values)
        {
            groupView.SuppressTabMotion();
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(groupView) is Panel parent)
                parent.Children.Remove(groupView);
        }

        GroupArea.Children.Clear();
        foreach (var splitter in _splitterLines.Keys.Where(splitter => splitter != TreeSplitter).ToList())
        {
            _splitterLines.Remove(splitter);
            // A gutter hovered or pressed as the layout changes (a pane closed or split by
            // keyboard, say) never reports going to rest before it goes; left in the set,
            // it would hide the focused-pane frame for the life of the window.
            _activeSplitters.Remove(splitter);
        }
        _paneGutters.Clear();
        GroupArea.Children.Add(BuildGroupLayoutElement(_groupLayout.Root));
        UpdateRulerPresentations();
        RefreshTabGroupActions();
        // Re-assert once the rebuilt groups settle into their new rows and columns.
        DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTitleBarRegions);
        DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdatePaneFocusFrame);
        PlayPaneMotion();
    }

    private FrameworkElement BuildGroupLayoutElement(SplitLayoutNode<TabGroupViewModel> node)
    {
        if (node is SplitLayoutLeaf<TabGroupViewModel> leaf)
            return _groupViews[leaf.Value];

        var branch = (SplitLayoutBranch<TabGroupViewModel>)node;
        var grid = new Grid();
        var isColumns = branch.Orientation == SplitOrientation.Columns;
        // The branch's sizes become star weights, so panes keep their shares as the window resizes.
        var sizes = branch.Sizes.Count == branch.Children.Count ? branch.Sizes : null;

        for (var index = 0; index < branch.Children.Count; index++)
        {
            var gridIndex = index * 2;
            if (isColumns)
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(sizes?[index] ?? 1, GridUnitType.Star),
                });
            else
                grid.RowDefinitions.Add(new RowDefinition
                {
                    Height = new GridLength(sizes?[index] ?? 1, GridUnitType.Star),
                });

            var child = BuildGroupLayoutElement(branch.Children[index]);
            Grid.SetColumn(child, 0);
            Grid.SetRow(child, 0);
            if (isColumns)
                Grid.SetColumn(child, gridIndex);
            else
                Grid.SetRow(child, gridIndex);
            grid.Children.Add(child);

            if (index == branch.Children.Count - 1)
                continue;

            if (isColumns)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            else
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });

            var splitterLine = new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(_themePalette.Divider),
                IsHitTestVisible = false,
                HorizontalAlignment = isColumns ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
                VerticalAlignment = isColumns ? VerticalAlignment.Stretch : VerticalAlignment.Center,
                Width = isColumns ? 1 : double.NaN,
                Height = isColumns ? double.NaN : 1,
            };
            var splitter = new CommunityToolkit.WinUI.Controls.GridSplitter
            {
                ResizeBehavior = CommunityToolkit.WinUI.Controls.GridSplitter.GridResizeBehavior.PreviousAndNext,
                ResizeDirection = isColumns
                    ? CommunityToolkit.WinUI.Controls.GridSplitter.GridResizeDirection.Columns
                    : CommunityToolkit.WinUI.Controls.GridSplitter.GridResizeDirection.Rows,
                HorizontalAlignment = isColumns ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
                VerticalAlignment = isColumns ? VerticalAlignment.Stretch : VerticalAlignment.Center,
                // The separate Border below supplies the visible one-pixel divider.
                // Keep this wider resize target transparent so it cannot cover that line.
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            SplitterHitArea.Apply(splitter, isColumns);
            // A resize, by drag or by arrow key, is written back to the branch at once.
            splitter.ManipulationCompleted += (_, _) => RecordPaneSizes(grid, branch);
            splitter.AddHandler(UIElement.KeyUpEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => RecordPaneSizes(grid, branch)), true);
            // Keep the wider hit target above the terminal content while its one-pixel
            // grid track lets both tab groups meet the visible divider.
            Canvas.SetZIndex(splitter, 1);
            if (isColumns)
            {
                Grid.SetColumn(splitterLine, gridIndex + 1);
                Grid.SetColumn(splitter, gridIndex + 1);
            }
            else
            {
                Grid.SetRow(splitterLine, gridIndex + 1);
                Grid.SetRow(splitter, gridIndex + 1);
            }
            _paneGutters.Add(splitterLine);
            grid.Children.Add(splitterLine);
            grid.Children.Add(splitter);
            ConfigureSplitter(splitter, splitterLine);
        }

        return grid;
    }

    /// <summary>Writes a split's sizes back to its branch after a gutter resized its grid.
    /// The grid only shows the branch's sizes, so from here on the branch is what a rebuild,
    /// a zoom, parking and saving read: none of them look at the grids.</summary>
    private static void RecordPaneSizes(Grid grid, SplitLayoutBranch<TabGroupViewModel> branch)
    {
        var isColumns = branch.Orientation == SplitOrientation.Columns;
        var tracks = isColumns ? grid.ColumnDefinitions.Count : grid.RowDefinitions.Count;
        // A grid left behind by a rebuild no longer describes its branch.
        if (!grid.IsLoaded || tracks != branch.Children.Count * 2 - 1)
            return;
        grid.UpdateLayout();
        var sizes = branch.Children.Select((_, index) => isColumns
            ? grid.ColumnDefinitions[index * 2].ActualWidth
            : grid.RowDefinitions[index * 2].ActualHeight).ToList();
        if (sizes.All(size => double.IsFinite(size) && size > 0))
            branch.SetSizes(sizes);
    }

    private IReadOnlyList<CommandPaletteEntry> BuildOpenTabCommands()
    {
        var commands = new List<CommandPaletteEntry>();
        for (var pane = 0; pane < ViewModel.Groups.Count; pane++)
        {
            var group = ViewModel.Groups[pane];
            for (var index = 0; index < group.Tabs.Count; index++)
            {
                var tab = group.Tabs[index];
                commands.Add(new CommandPaletteEntry
                {
                    Title = tab.Header,
                    Category = $"Open Tab · Pane {pane + 1} · Tab {index + 1}"
                        + (string.IsNullOrWhiteSpace(tab.Endpoint) ? "" : $" · {tab.Endpoint}"),
                    Keywords = $"switch {tab.Session.Name} {tab.Session.Host} {tab.Subtitle}",
                    ExecuteAsync = () =>
                    {
                        // Tabs can close or move while the palette is open.
                        if (ViewModel.AllTabs.Contains(tab))
                        {
                            var currentGroup = ViewModel.GroupOf(tab);
                            currentGroup.SelectedTab = tab;
                            FocusGroup(currentGroup);
                        }
                        return Task.CompletedTask;
                    },
                });
            }
        }
        return commands;
    }

    public void CloneSession(TabViewModel tab) =>
        ConnectSession(tab.Session, ViewModel.GroupOf(tab), insertAfter: tab, userInitiated: true);

    // ---- pinning (browser-style; pinned session ids persist and reopen on launch) ----

    public void TogglePin(TabViewModel tab)
    {
        tab.IsPinned = !tab.IsPinned;
    }


    /// <summary>Reopens and reconnects the pinned sessions from the last run; called once at launch.</summary>
    public void RestorePinnedSessions()
    {
        var ids = App.Settings.Current.PinnedSessionIds;
        if (ids.Count == 0)
            return;
        var restored = new List<Guid>();
        foreach (var id in PinnedSessions.ToRestore(ids, App.Workspaces.Workspaces))
        {
            if (App.Store.Find(id) is { } session)
            {
                ConnectSession(session, trackRecent: false, userInitiated: false).IsPinned = true;
                restored.Add(id);
            }
        }
        // Sessions deleted since the last run, or pinned by a workspace, drop out of the list.
        if (!restored.SequenceEqual(ids))
            App.SaveSettings(App.Settings.Current with { PinnedSessionIds = restored });
    }

    public Task OpenSessionOptionsAsync(TabViewModel tab) =>
        OpenSessionSettingsAsync(tab, SessionSettingsTarget.General);

    private async Task OpenSessionSettingsAsync(TabViewModel tab, SessionSettingsTarget initialTarget)
    {
        var current = App.Store.Find(tab.Session.Id);
        if (current is null)
            return;
        if (current.IsLocal)
        {
            await OpenLocalProfileEditorAsync(current, current.FolderPath, initialTarget);
            return;
        }
        var notice = tab.State == TabConnectionState.Connected
            ? current.IsSerial
                ? "This tab is connected — changes to the serial port or line settings apply on the next connect."
                : "This tab is connected — changes to host, port, authentication, or network apply on the next connect."
            : null;
        await OpenSessionEditorAsync(current, current.FolderPath, notice: notice, initialTarget: initialTarget);
    }

    /// <remarks>Callers fire and forget. One lock or unlock prompt per tab at a time; the tab
    /// may close, move to another window or be locked meanwhile, so it is re-checked after
    /// the prompt rather than locked blindly with a password that would replace another.</remarks>
    public async Task LockSessionAsync(TabViewModel tab)
    {
        if (_windowClosed || tab.IsLocked || !ViewModel.TryBeginLockPrompt(tab))
            return;
        try
        {
            if (await TextPromptDialog.PromptPasswordAsync(Root.XamlRoot, "Lock Session",
                    "Lock password (kept in memory only — not stored anywhere)", "Lock") is not { } password
                || !CanStillClose(tab) || tab.IsLocked)
                return;
            tab.Lock(password);
            (tab.View as TerminalTabView)?.ShowLockOverlay();
        }
        catch (Exception ex)
        {
            App.ReportRecoverableError(ex);
        }
        finally
        {
            ViewModel.EndLockPrompt(tab);
        }
    }

    private async Task HandleUnlockAsync(TabViewModel tab, TerminalTabView view)
    {
        if (_windowClosed || !tab.IsLocked || !ViewModel.TryBeginLockPrompt(tab))
            return;
        try
        {
            await UnlockClaimedAsync(tab, view);
        }
        catch (Exception ex)
        {
            App.ReportRecoverableError(ex);
        }
        finally
        {
            ViewModel.EndLockPrompt(tab);
        }
    }

    private async Task UnlockClaimedAsync(TabViewModel tab, TerminalTabView view)
    {
        var wait = tab.LockoutUntil - DateTimeOffset.Now;
        if (wait > TimeSpan.Zero)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Session Locked",
                $"Too many failed attempts. Try again in {Math.Ceiling(wait.TotalSeconds)} seconds.");
            return;
        }

        // An empty entry still counts as an attempt, so it goes through TryUnlock.
        var password = await new TextPromptDialog("Unlock Session", "Unlock", isPassword: true)
        {
            XamlRoot = Root.XamlRoot,
            FieldHeader = "Unlock password",
        }.PromptAsync();
        // A tab that closed or moved to another window meanwhile is that window's to unlock.
        if (password is null || !CanStillClose(tab) || !tab.IsLocked)
            return;

        if (tab.TryUnlock(password))
        {
            view.HideLockOverlay();
        }
        else
        {
            var lockedOut = tab.LockoutUntil > DateTimeOffset.Now;
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Wrong Password", lockedOut
                ? "Wrong password. Unlocking is now delayed for 30 seconds."
                : "Wrong password.");
        }
    }

    public void ReconnectTab(TabViewModel tab)
    {
        if (tab.View is TerminalTabView view && tab.IsStopped)
            _ = view.ConnectAsync(isReconnect: true);
    }

    public void SendBreak(TabViewModel tab) => (tab.View as TerminalTabView)?.SendBreak();

    public void ResetTerminal(TabViewModel tab) => (tab.View as TerminalTabView)?.ResetTerminal();

    public void DisconnectTab(TabViewModel tab)
    {
        if (tab.View is TerminalTabView view && tab.State == TabConnectionState.Connected)
            view.DisconnectLocal();
    }

    public async Task ManageTunnelsAsync(TabViewModel tab)
    {
        if (tab is not { AcceptsCommands: true, View: TerminalTabView view } || !tab.Capabilities.Tunnels)
            return;
        await TunnelsDialog.ManageAsync(Root.XamlRoot, view, tab.Session.Name,
            () => App.Store.Find(tab.Session.Id),
            session =>
            {
                try { App.WindowFor(tab)?.ViewModel.UpdateSession(session, null); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    App.ReportRecoverableError(exception);
                }
            });
    }

    public async Task ManageRemoteSessionsAsync(TabViewModel tab)
    {
        // The command's own rule: the palette, menus and this guard cannot drift apart.
        if (!ViewModel.ManageRemoteSessionsCommand.CanExecute(tab) || tab.View is not TerminalTabView view
            || _managingRemoteSessions)
            return;
        int? slot;
        _managingRemoteSessions = true;
        try
        {
            using var connection = await view.CreateRemoteManagementConnectionAsync();
            if (connection is null) return;
            var openSlots = App.TmuxSlots.ReservedSlots(tab.Session.Id);
            // The backend the attached shell runs under, as its connect chose it; otherwise the
            // session's settings decide, looking for the agent on the host but never uploading it.
            var persistence = view.AttachedPersistence
                ?? await Task.Run(() => view.ResolvePersistenceBlocking(connection, mayUpload: false, CancellationToken.None));
            slot = await RemoteSessionsDialog.ManageAsync(Root.XamlRoot, tab.Session.Name,
                tab.Session.Id, openSlots, persistence,
                () => Task.Run(() => connection.RunCommand(persistence.ManagementCommand())),
                selected => Task.Run(() =>
                {
                    // Each target is held while it ends; one claimed by a tab since discovery is skipped.
                    var guards = selected.Select(_ => App.TmuxSlots.CreateOwner(tab.Session.Id)).ToList();
                    try
                    {
                        var ending = selected.Where((target, index) => guards[index].TryReserve(target)).ToList();
                        return ending.Count > 0
                            && connection.TryRunCommand(persistence.KillCommand(tab.Session.Id, ending));
                    }
                    finally
                    {
                        foreach (var guard in guards)
                            guard.Dispose();
                    }
                }));
        }
        catch (Exception exception)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Could Not Manage Remote Sessions",
                exception.Message, closeText: "Close");
            return;
        }
        finally { _managingRemoteSessions = false; }
        if (slot is not { } selectedSlot)
            return;
        var existing = App.AllTabs.FirstOrDefault(other => other.Session.Id == tab.Session.Id
            && other.View is TerminalTabView candidate && candidate.ReservedTmuxSlot == selectedSlot && !other.IsPlayback);
        if (existing is not null)
        {
            var owner = App.WindowFor(existing)!;
            var group = owner.ViewModel.GroupOf(existing);
            group.SelectedTab = existing;
            owner.FocusGroup(group);
            owner.FocusTabContent(existing);
            owner.BringToFront();
            if (existing is { IsLocked: false, IsStopped: true, View: TerminalTabView existingView })
                await existingView.ResumeRemoteSessionAsync(selectedSlot);
        }
        else
        {
            ConnectSession(tab.Session, resumeTmuxSlot: selectedSlot);
        }
    }

    private bool _managingRemoteSessions;

    public async Task EndRemoteSessionAsync(TabViewModel tab)
    {
        if (tab.View is not TerminalTabView view || !tab.IsAttachedToRemoteSession)
            return;
        var confirmed = await ConfirmAsync(
            "End Remote Session",
            $"End the persistent session for \"{tab.Header}\" on the server? " +
            "Anything running inside it will be terminated. (Closing the tab merely detaches.)",
            "End Session");
        if (confirmed && !await view.TryEndRemoteSessionAsync())
            await ShowEndRemoteSessionFailureAsync(tab);
    }

    private Task ShowEndRemoteSessionFailureAsync(TabViewModel tab) =>
        MessageDialog.ShowMessageAsync(Root.XamlRoot, "Could Not End Remote Session",
            $"The persistent session for \"{tab.Header}\" could not be ended. Check the connection and try again.");

    public void ToggleFilePane(TabViewModel tab)
    {
        if (tab.View is TerminalTabView view && !tab.IsLocked)
            view.ToggleFilePane();
    }

    public async Task OpenFilePaneAtCurrentFolderAsync(TabViewModel tab)
    {
        if (tab.View is TerminalTabView view && !tab.IsLocked)
            await view.OpenFilePaneAtCurrentFolderAsync();
    }

    public void OpenWorkingFolder(TabViewModel tab)
    {
        if (tab.View is TerminalTabView view && !tab.IsLocked)
            view.OpenWorkingFolder();
    }

    public async Task OpenRecordingsLocationAsync()
    {
        try
        {
            var directory = TerminalRecordingFiles.ResolveDirectory(App.Settings.Current.RecordingDirectory);
            Directory.CreateDirectory(directory);
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(directory);
            _ = System.Diagnostics.Process.Start(startInfo);
        }
        catch (Exception exception)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Recordings location could not open", exception.Message);
        }
    }
}
