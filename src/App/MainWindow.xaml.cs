using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Resesh.App.Controls;
using Resesh.App.Dialogs;
using Resesh.App.Terminal;
using Resesh.App.ViewModels;
using Resesh.Core.Input;
using Resesh.Core.Layout;
using Resesh.Core.Models;
using Resesh.Core.Storage;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Resesh.App;

public sealed partial class MainWindow : Window, ITabGroupHost, IMainWindowServices
{
    public MainViewModel ViewModel { get; }

    public ObservableCollection<WorkspaceItemViewModel> Workspaces { get; } = [];

    private readonly Dictionary<TabGroupViewModel, TabGroupView> _groupViews = [];
    private readonly WindowWorkspaces _workspaces;
    private readonly WindowTabTransfers _transfers;
    private SplitLayout<TabGroupViewModel> _groupLayout
    {
        get => _workspaces.Layout;
        set => _workspaces.Layout = value;
    }
    private bool _closeConfirmed;
    private bool _closePromptOpen;
    /// <summary>Set once the window has closed. Flows that awaited a dialog or the network
    /// check it before touching the window's tabs or showing anything.</summary>
    private bool _windowClosed;
    internal bool IsWindowClosed => _windowClosed;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _filterDebounce;
    private RectInt32? _normalWindowBounds;
    private ThemeVisualPalette _themePalette = ThemeVisualPalette.For(App.CurrentTheme);
    private int _themeApplyVersion;
    private int _fluentThemeColorsVersion = FluentThemeColors.Version;
    private const double TreeIndentationScale = 0.5;
    private string _selectedRailTab = "sessions";
    private bool _sessionsPaneOpen;
    private double _sessionsPaneWidth = 280;
    private Storyboard? _sessionsPaneStoryboard;
    private FrameworkElement? _animatedSessionsPane;
    private int _sessionsPaneAnimationVersion;
    private readonly UISettings _uiSettings = new();
    private readonly Interop.SystemPowerMonitor _powerMonitor;
    private bool _isHighContrast = App.IsHighContrast;

    private readonly ViewModelEnvironment _viewModelEnvironment = new()
    {
        CurrentTheme = () => App.CurrentTheme,
        ResolveTheme = App.ResolveTheme,
        ShowAgentIcons = () => App.Settings.Current.ShowAgentIcons,
        IsSessionVisible = App.IsSessionVisible,
        LoginUsername = App.LoginUsername,
        ApplySessionSettings = tab =>
        {
            if (tab.View is TerminalTabView view)
            {
                view.ApplyTheme(App.CurrentTheme);
                view.ApplyNonThemeSettings(App.Settings.Current);
            }
        },
        ReportError = App.ReportRecoverableError,
        RunOnUiThread = App.RunOnUiThread,
        SessionsDeleted = ids =>
        {
            try
            {
                App.Workspaces.RemoveSessions(ids); // menus follow the store
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                App.ReportRecoverableError(exception);
            }
        },
        RecentSessionIds = () => App.Settings.Current.RecentSessionIds,
        SaveRecentSessionIds = ids => App.SaveSettings(App.Settings.Current with { RecentSessionIds = ids }),
        RecordingDirectory = () => App.Settings.Current.RecordingDirectory,
        DefaultLocalProfileId = () => App.Settings.Current.DefaultLocalProfileId,
        SetDefaultLocalProfile = id => App.SaveSettings(App.Settings.Current with { DefaultLocalProfileId = id }),
    };

    /// <param name="bounds">Where to open, in physical pixels; null restores the saved placement.</param>
    public MainWindow(PixelRect? bounds = null)
    {
        ViewModel = new MainViewModel(App.Store, App.Credentials, _viewModelEnvironment, this, App.Identities);
        _workspaces = new WindowWorkspaces(ViewModel);
        _transfers = new WindowTabTransfers(this, _groupViews, CollapseGroupIfEmpty);
        InitializeComponent();
        InitializeTerminalFocus();
        // TreeViewItem consumes Enter before the TreeView's normal KeyDown event. Listen to
        // handled events so the app's Explorer-style multi-selection can open every session.
        SessionTree.AddHandler(
            UIElement.KeyDownEvent,
            new KeyEventHandler(SessionTree_KeyDown),
            handledEventsToo: true);
        CommandPalette.CloseRequested += () => CloseCommandPalette(restoreFocus: true);
        CommandPalette.CommandInvoked += command => _ = ExecuteCommandPaletteEntryAsync(command);
        InitializeHistoryOverlay();
        if (bounds is { } requested)
            MoveWindowTo(requested);
        else
            RestoreWindowPlacement();
        AppWindow.Changed += AppWindow_Changed;
        SplitterHitArea.Apply(TreeSplitter, columns: true);
        ConfigureSplitter(TreeSplitter, TreeSplitterLine);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
        _powerMonitor = new Interop.SystemPowerMonitor(
            WinRT.Interop.WindowNative.GetWindowHandle(this), DispatcherQueue);
        _powerMonitor.Changed += UpdateWindowHidden;
        // Changed reports minimize and restore; activation is the fallback for a restore and
        // tracks whether the window is in front (for cursor blinking and decorative pulses).
        AppWindow.Changed += (_, _) => UpdateWindowHidden();
        Activated += (_, e) => UpdateWindowActivation(e.WindowActivationState != WindowActivationState.Deactivated);
        InitializeTitleBar();
        InitializeNarrowLayout();
        AttachGroupView(ViewModel.Groups[0]);
        RebuildGroupLayout();
        ViewModel.TreeRebuilt += () =>
        {
            // Rebuilds reuse surviving nodes; only drop selections that left the tree.
            ViewModel.PruneTreeSelection();
            ScheduleExpansionSync();
            SyncEmptyState();
        };
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.StatusText))
            {
                App.RefreshWindowTitles();
            }
            else if (e.PropertyName == nameof(MainViewModel.Progress))
            {
                ApplyTaskbarProgress();
            }
            else if (e.PropertyName is nameof(MainViewModel.ActiveSessionTheme) or nameof(MainViewModel.ActiveColorTag))
            {
                UpdatePaneFocusFrame(); // the focused pane's outline follows its session theme and tag
            }
        };
        ScheduleExpansionSync();
        SyncEmptyState();
        ApplySettings(SettingsEffects.All);
        RegisterAccelerators();
        InitializeSessionsRail();
        InitializeWorkspaceRail();
        RefreshWorkspaceMenu();
        // App-wide data: whoever writes it, every window follows the store that holds it.
        App.Settings.Changed += Settings_Changed;
        App.Highlights.Changed += Highlights_Changed;
        App.Workspaces.Changed += Workspaces_Changed;
        Interop.SignInLaunch.Changed += SignInLaunch_Changed;
        _uiSettings.ColorValuesChanged += SystemColorsChanged;
        AppWindow.Closing += AppWindow_Closing;
        Closed += (_, _) =>
        {
            _windowClosed = true;
            using var efficiencyInhibitor = App.InhibitProcessEfficiencyMode();
            App.Settings.Changed -= Settings_Changed;
            App.Highlights.Changed -= Highlights_Changed;
            App.Workspaces.Changed -= Workspaces_Changed;
            Interop.SignInLaunch.Changed -= SignInLaunch_Changed;
            _uiSettings.ColorValuesChanged -= SystemColorsChanged;
            _powerMonitor.Changed -= UpdateWindowHidden;
            _powerMonitor.Dispose();
            Resesh.Core.Backend.CleanupActions.Run(App.ReportRecoverableError,
                SaveTreePaneWidth,
                SaveWorkspacesOnClose,
                App.SavePinnedSessions,
                ViewModel.CloseAllTabs,
                ViewModel.Dispose);
        };
    }

    internal void RefreshWindowTitle(bool showContext)
    {
        if (!showContext)
        {
            Title = ViewModel.ActiveTab is { } tab ? $"{tab.Header} - resesh" : "resesh";
            return;
        }

        var workspaceName = ShownWorkspaceId is { } workspaceId
            ? App.Workspaces.Workspaces.FirstOrDefault(workspace => workspace.Id == workspaceId)?.Name
            : null;
        Title = workspaceName ?? ViewModel.ActiveTab?.Header ?? "resesh";
    }

    private void SystemColorsChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryPost(() =>
        {
            var isHighContrast = App.IsHighContrast;
            var highContrastChanged = isHighContrast != _isHighContrast;
            _isHighContrast = isHighContrast;
            if (highContrastChanged
                || ThemeAppearances.Normalize(App.Settings.Current.Appearance) == ThemeAppearances.System)
                ApplyThemeToApp(App.CurrentTheme);
        });
    }

    private void RestoreWindowPlacement()
    {
        var placement = App.Settings.Current.WindowPlacement;
        if (WindowLayout.Requested(placement) is not { } requested)
            return;

        var workArea = DisplayArea.GetFromRect(Rect(requested), DisplayAreaFallback.Nearest).WorkArea;
        var bounds = WindowLayout.FitInto(requested, new PixelRect(workArea.X, workArea.Y, workArea.Width, workArea.Height));
        _normalWindowBounds = Rect(bounds);
        AppWindow.MoveAndResize(_normalWindowBounds.Value);

        // Maximizing shows and activates the window, which --background must not do.
        if (placement!.IsMaximized && !Program.Profile.IsBackground && AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Maximize();
    }

    private static RectInt32 Rect(PixelRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>Restores the window if maximized and moves it to <paramref name="bounds"/>,
    /// already fitted to a display.</summary>
    private void MoveWindowTo(PixelRect bounds)
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored } presenter)
            presenter.Restore();
        _normalWindowBounds = Rect(bounds);
        AppWindow.MoveAndResize(_normalWindowBounds.Value);
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if ((args.DidPositionChange || args.DidSizeChange)
            && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            _normalWindowBounds = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        }
    }

    private void SaveWindowPlacement()
    {
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        var bounds = _normalWindowBounds
            ?? new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        if (WindowLayout.ToSave(new PixelRect(bounds.X, bounds.Y, bounds.Width, bounds.Height), maximized) is { } placement)
            App.SaveSettings(App.Settings.Current with { WindowPlacement = placement });
    }

    private TabGroupView AttachGroupView(TabGroupViewModel group)
    {
        var view = new TabGroupView(group, this);
        group.Tabs.CollectionChanged += (_, _) =>
        {
            QueueWorkspaceRailRefresh();
            App.QueuePinnedSessionsSave();
        };
        // The initial app-wide theme pass has already run when a user creates a split.
        // Apply the live palette now so the new strip does not start with Fluent defaults.
        view.ApplyTheme(_themePalette);
        // Resizing a pane (dragging a gutter, the window, or the sessions pane) moves the
        // focus frame drawn around it.
        view.SizeChanged += (_, _) => UpdatePaneFocusFrame();
        _groupViews[group] = view;
        return view;
    }

    /// <summary>Registers every window shortcut from the shared table. A focused terminal
    /// does not see these accelerators; it forwards the same chords to <see cref="ExecuteShortcut"/>.</summary>
    private void RegisterAccelerators()
    {
        foreach (var binding in KeyBindings.All)
        {
            if (binding.Scope is not (ShortcutScope.App or ShortcutScope.Window))
                continue;
            for (var i = 0; i < binding.Chords.Count; i++)
            {
                var accelerator = AppShortcuts.Accelerator(binding.Chords[i]);
                var id = binding.Id;
                var chord = i;
                accelerator.Invoked += (_, e) => e.Handled = ExecuteShortcut(id, chord);
                Root.KeyboardAccelerators.Add(accelerator);
            }
        }
        ApplyShortcutLabels();
    }

    private void ApplyShortcutLabels()
    {
        NewWindowMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.NewWindow);
        SettingsMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.Settings);
        SessionsPaneMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.ToggleSessionsPane);
        FullScreenMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.FullScreen);
        CommandPaletteMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.CommandPalette);
        CommandHistoryMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.CommandHistory);
        KeyboardShortcutsMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.KeyboardShortcuts);
        SplitRightMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.SplitRight);
        SplitDownMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.SplitDown);
        ZoomTabMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.ZoomTab);
        FilePaneMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.FilePane);
        ReconnectMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.ReconnectTab);
        SendBreakMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.SendBreak);
        CloneMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.CloneTab);
        CloseTabMenuItem.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.CloseTab);
        var quickConnect = AppShortcuts.Label(ShortcutIds.QuickConnect);
        QuickConnectHintText.Text = quickConnect;
        ToolTipService.SetToolTip(QuickConnectBox,
            $"Connect with ssh user@host or telnet host port, or search saved sessions ({quickConnect})");
        ToolTipService.SetToolTip(QuickConnectButton, $"Quick connect or search sessions ({quickConnect})");
    }

    /// <summary>Runs one shortcut from the shared table. <paramref name="source"/> is the tab
    /// whose terminal had focus when a terminal forwarded the key; tab actions apply to it.
    /// Returns false when the shortcut does not apply, so the key keeps its normal meaning.</summary>
    private bool ExecuteShortcut(string id, int chord, TabViewModel? source = null)
    {
        if (source is not null && !ViewModel.AllTabs.Contains(source))
            source = null;
        if (source is not null && !source.IsGroupFocused)
            FocusGroup(ViewModel.GroupOf(source));
        var fromTerminal = source is not null;
        var tab = source ?? ViewModel.ActiveTab;
        var group = tab is null ? ViewModel.FocusedGroup : ViewModel.GroupOf(tab);

        // Focus and navigation keys act on the window's layout directly.
        switch (id)
        {
            case ShortcutIds.CommandHistory when HistoryOverlay.IsOpen:
                CloseHistory(restoreFocus: true);
                return true;
            case ShortcutIds.NextTab or ShortcutIds.PreviousTab:
                return SelectTab(group, TabNavigation.Cycle(
                    group.SelectedTab is { } selected ? group.Tabs.IndexOf(selected) : -1,
                    group.Tabs.Count,
                    id == ShortcutIds.NextTab ? 1 : -1));
            case ShortcutIds.GoToTab:
                return SelectTab(group, TabNavigation.GoTo(chord + 1, group.Tabs.Count));
            case ShortcutIds.LastTab:
                return SelectTab(group, TabNavigation.GoTo(9, group.Tabs.Count));
            case ShortcutIds.GoToWorkspace:
                return GoToWorkspaceAt(chord + 1);
            case ShortcutIds.FocusGroupLeft:
                return tab is not null && FocusNeighborGroup(group, NavigationDirection.Left);
            case ShortcutIds.FocusGroupRight:
                return tab is not null && FocusNeighborGroup(group, NavigationDirection.Right);
            case ShortcutIds.FocusGroupUp:
                return tab is not null && FocusNeighborGroup(group, NavigationDirection.Up);
            case ShortcutIds.FocusGroupDown:
                return tab is not null && FocusNeighborGroup(group, NavigationDirection.Down);
            case ShortcutIds.MoveTabToGroupLeft:
                return tab is not null && MoveTabToNeighborGroup(tab, NavigationDirection.Left);
            case ShortcutIds.MoveTabToGroupRight:
                return tab is not null && MoveTabToNeighborGroup(tab, NavigationDirection.Right);
            case ShortcutIds.MoveTabToGroupUp:
                return tab is not null && MoveTabToNeighborGroup(tab, NavigationDirection.Up);
            case ShortcutIds.MoveTabToGroupDown:
                return tab is not null && MoveTabToNeighborGroup(tab, NavigationDirection.Down);
        }

        // Everything else runs the command the menus and palette run. It runs only where
        // its CanExecute allows, so a key that does not apply keeps its normal meaning.
        if (ViewModel.Commands.ForShortcut(id) is not { } descriptor)
            return false;
        var parameter = descriptor.CurrentParameter ?? source;
        if (!descriptor.Command.CanExecute(parameter))
            return false;
        RunWithInvocationFocus(fromTerminal ? OverlayFocusSession.Terminal : null,
            () => descriptor.Command.Execute(parameter));
        return true;
    }

    /// <summary>Where focus goes back to when an overlay closes: the terminal, or the element
    /// that had focus when it opened. Captured when the overlay opens and consumed once by
    /// its single close path, so a later open of the same overlay can't lose or inherit it.</summary>
    private sealed record OverlayFocusSession(DependencyObject? PreviousFocus, bool OpenedFromTerminal)
    {
        public static readonly OverlayFocusSession Terminal = new(null, true);
    }

    /// <summary>Set only while a command runs synchronously from a terminal-forwarded key or
    /// the palette, so the overlays and dialogs it opens return focus where that invocation
    /// came from. An overlay opened after the command's first await captures focus afresh.</summary>
    private OverlayFocusSession? _invocationFocus;

    private bool InvokedFromTerminal => _invocationFocus?.OpenedFromTerminal == true;

    private T RunWithInvocationFocus<T>(OverlayFocusSession? focus, Func<T> run)
    {
        var outer = _invocationFocus;
        _invocationFocus = focus;
        try
        {
            return run();
        }
        finally
        {
            _invocationFocus = outer;
        }
    }

    private void RunWithInvocationFocus(OverlayFocusSession? focus, Action run) =>
        RunWithInvocationFocus(focus, () => { run(); return true; });

    /// <summary>The focus an overlay opening now should return to: the running invocation's,
    /// else the element focused at this moment.</summary>
    private OverlayFocusSession CaptureOverlayFocus() =>
        _invocationFocus ?? new(XamlFocus.GetFocusedElement(Root.XamlRoot) as DependencyObject, false);

    private void RestoreOverlayFocus(OverlayFocusSession? session)
    {
        if (session is { OpenedFromTerminal: false, PreviousFocus: { } previous })
        {
            CancelTerminalFocus();
            _ = FocusManager.TryFocusAsync(previous, FocusState.Programmatic);
        }
        else
        {
            FocusActiveTerminal();
        }
    }

    /// <summary>Opens a dialog from a command. WinUI shows one ContentDialog at a time, so the
    /// dialog queues behind any already showing (it opens through ShowModalAsync, as every
    /// dialog does) instead of the request being dropped. Asking again while it is still
    /// queued or open does nothing. When it closes, focus goes back to the terminal the
    /// key came from.</summary>
    private async Task ShowThenRefocusAsync(Func<Task> show, bool refocusTerminal)
    {
        if (_refocusDialogPending)
            return;
        _refocusDialogPending = true;
        try
        {
            await show();
        }
        catch (Exception exception)
        {
            App.ReportRecoverableError(exception);
        }
        finally
        {
            _refocusDialogPending = false;
        }
        if (refocusTerminal)
            FocusActiveTerminal();
    }

    private bool _refocusDialogPending;

    /// <summary>This window's display scale, or null until its content loads.</summary>
    internal double? RasterizationScale => Root.XamlRoot?.RasterizationScale;

    /// <summary>True while keyboard focus sits in an overlay or search/quick-connect field,
    /// so background events (a slow connection finishing, a background tab closing) leave
    /// focus there.</summary>
    internal bool IsTypingInSearch =>
        CommandPalette.IsOpen
        || HistoryOverlay.IsOpen
        || FilterBox.FocusState != FocusState.Unfocused
        || QuickConnectHasFocus();

    private void FocusSessionFilter()
    {
        CancelTerminalFocus();
        if (!SessionsPaneShown || _selectedRailTab != "sessions")
            SelectSessionsRailTab("sessions");
        FilterBox.Focus(FocusState.Programmatic);
        FilterBox.SelectAll();
    }

    private bool SelectTab(TabGroupViewModel group, int index)
    {
        if (index < 0 || index >= group.Tabs.Count)
            return false;
        var tab = group.Tabs[index];
        group.SelectedTab = tab;
        // Asked for by a key, so it focuses even from session search or quick connect, where
        // the selection change alone would leave focus. Modal overlays keep focus while open.
        FocusTabContent(tab, userInitiated: true);
        return true;
    }

    /// <summary>Moves a tab one place within its group. Pinned tabs stay in front.</summary>
    private void MoveTab(TabViewModel tab, int delta)
    {
        var group = ViewModel.GroupOf(tab);
        var index = group.Tabs.IndexOf(tab);
        var target = TabNavigation.MoveTarget(
            index, delta, group.Tabs.Count, group.Tabs.Count(t => t.IsPinned), tab.IsPinned);
        if (target < 0)
            return;
        group.Reorder(tab, target, select: true);
        FocusTabContent(tab, userInitiated: true);
    }

    /// <summary>Focuses the tab group next to <paramref name="current"/> on screen.</summary>
    private bool FocusNeighborGroup(TabGroupViewModel current, NavigationDirection direction)
    {
        if (!ViewModel.IsSplit)
            return false;
        if (FindNeighborGroup(current, direction) is { } target)
        {
            FocusGroup(target);
            if (target.SelectedTab is { } selected)
                FocusTabContent(selected, userInitiated: true);
        }
        return true;
    }

    /// <summary>Moves a tab to the end of the group next to its own on screen, and focuses it
    /// there. Pinned tabs stay at the front of their group, as they do when dragged.</summary>
    private bool MoveTabToNeighborGroup(TabViewModel tab, NavigationDirection direction)
    {
        if (!ViewModel.IsSplit)
            return false;
        var source = ViewModel.GroupOf(tab);
        if (tab.IsPinned || FindNeighborGroup(source, direction, preferTopmost: true) is not { } target)
            return true;

        var sourceView = _groupViews[source];
        var targetView = _groupViews[target];
        // A lone tab's group collapses and the panes animate into its space instead.
        var slideFrom = source.Tabs.Count > 1 && ReferenceEquals(source.SelectedTab, tab)
            ? TerminalRect(sourceView)
            : null;
        var slideTo = TerminalRect(targetView);

        MoveTabBetweenGroups(tab, target, target.Tabs.Count);
        if (slideFrom is { } from && slideTo is { } to && tab.View is UIElement view)
            SlideTabAcross(view, targetView, from, to);
        FocusTabContent(tab, userInitiated: true);
        return true;
    }

    /// <summary>The group next to <paramref name="current"/> on screen, or null when none is.</summary>
    private TabGroupViewModel? FindNeighborGroup(
        TabGroupViewModel current, NavigationDirection direction, bool preferTopmost = false)
    {
        var groups = new List<(TabGroupViewModel Item, LayoutBounds Bounds)>();
        LayoutBounds? origin = null;
        foreach (var (group, view) in _groupViews)
        {
            if (view.ActualWidth <= 0 || view.ActualHeight <= 0 || !ViewModel.Groups.Contains(group))
                continue;
            var rect = view.TransformToVisual(Root).TransformBounds(
                new Windows.Foundation.Rect(0, 0, view.ActualWidth, view.ActualHeight));
            var bounds = new LayoutBounds(rect.X, rect.Y, rect.Width, rect.Height);
            groups.Add((group, bounds));
            if (ReferenceEquals(group, current))
                origin = bounds;
        }
        return origin is null ? null : GroupNavigation.FindNeighbor(groups, origin.Value, direction, preferTopmost);
    }

    private OverlappedPresenter? _presenterBeforeFullScreen;

    private void ToggleFullScreen()
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            if (_presenterBeforeFullScreen is { } previous)
                AppWindow.SetPresenter(previous);
            else
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            _presenterBeforeFullScreen = null;
        }
        else
        {
            // Reuse the overlapped presenter: it carries always-on-top and maximized state.
            _presenterBeforeFullScreen = AppWindow.Presenter as OverlappedPresenter;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        FullScreenMenuItem.IsChecked = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    }

    private Task ShowKeyboardShortcutsAsync() => KeyboardShortcutsDialog.OpenAsync(Root.XamlRoot);

    private OverlayFocusSession? _paletteFocus;

    private void ShowCommandPalette()
    {
        if (CommandPalette.IsOpen)
            return;
        CancelTerminalFocus();
        // The palette takes the history overlay's place, so it returns focus where the
        // overlay would have, not to the overlay it replaced.
        var focus = CloseHistory(restoreFocus: false) ?? CaptureOverlayFocus();

        _paletteFocus = focus;
        var commands = BuildCommandPalette();
        CommandPalette.Open(commands);
    }

    /// <summary>The palette's only close path. Returns its focus session; restores focus to it
    /// unless whatever replaces the palette (a command it runs, the history overlay) takes it.</summary>
    private OverlayFocusSession? CloseCommandPalette(bool restoreFocus)
    {
        if (!CommandPalette.IsOpen)
            return null;

        CommandPalette.Close();
        var focus = _paletteFocus;
        _paletteFocus = null;
        if (restoreFocus)
            RestoreOverlayFocus(focus);
        return focus;
    }

    private async Task ExecuteCommandPaletteEntryAsync(CommandPaletteEntry command)
    {
        // The command runs with the palette's focus session, so an overlay or dialog it
        // opens returns focus where the palette would have.
        var focus = CloseCommandPalette(restoreFocus: false);
        try
        {
            await RunWithInvocationFocus(focus, command.ExecuteAsync);
        }
        catch (Exception exception)
        {
            await MessageDialog.ShowMessageAsync(Root.XamlRoot, "Command could not run", exception.Message);
        }
        finally
        {
            // An overlay opened by the command, or meanwhile, owns focus now.
            if (!command.KeepActionFocus && !CommandPalette.IsOpen && !HistoryOverlay.IsOpen)
                FocusActiveTerminal();
        }
    }

    /// <summary>Focuses the active terminal at the end of something the user did (an overlay
    /// or dialog closing, Escape, a workspace switch), so it focuses even from search.</summary>
    private void FocusActiveTerminal()
    {
        if (ViewModel.ActiveTab is { } tab)
            FocusTabContent(tab, userInitiated: true);
    }

    /// <summary>The palette lists the view model's available commands, plus two things only
    /// the window knows: its open tabs (after the application commands) and the active
    /// terminal page's own actions (before Close Tab).</summary>
    private IReadOnlyList<CommandPaletteEntry> BuildCommandPalette()
    {
        var commands = new List<CommandPaletteEntry>();
        var openTabsAdded = false;
        foreach (var descriptor in ViewModel.Commands.PaletteCommands())
        {
            if (!openTabsAdded && descriptor.Category != "Application")
            {
                commands.AddRange(BuildOpenTabCommands());
                openTabsAdded = true;
            }
            if (ReferenceEquals(descriptor.Command, ViewModel.CloseTabCommand))
                commands.AddRange(BuildTerminalPageCommands());
            commands.Add(ToPaletteEntry(descriptor));
        }
        if (!openTabsAdded)
            commands.AddRange(BuildOpenTabCommands());
        return commands;
    }

    private static CommandPaletteEntry ToPaletteEntry(CommandDescriptor descriptor)
    {
        var parameter = descriptor.CurrentParameter;
        return new CommandPaletteEntry
        {
            Category = descriptor.Category,
            Title = descriptor.Title(),
            Keywords = descriptor.Keywords,
            Shortcut = descriptor.ShortcutId is { } id ? AppShortcuts.Label(id) : "",
            KeepActionFocus = descriptor.KeepActionFocus,
            ExecuteAsync = () =>
            {
                if (descriptor.Command is IAsyncRelayCommand asyncCommand)
                    return asyncCommand.ExecuteAsync(parameter);
                descriptor.Command.Execute(parameter);
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>Terminal actions run in the page, as their keys do; Find keeps focus in its field.
    /// The table says which terminal actions the palette lists, under the titles its keys show.</summary>
    private IReadOnlyList<CommandPaletteEntry> BuildTerminalPageCommands()
    {
        if (ViewModel.ActiveTab is not { View: TerminalTabView terminal, IsLocked: false })
            return [];

        return [.. KeyBindings.All
            .Where(binding => binding.InTerminalPalette)
            .Select(binding => new CommandPaletteEntry
            {
                Category = KeyBindings.TerminalCategory,
                Title = binding.Title,
                Keywords = binding.PaletteKeywords!,
                Shortcut = AppShortcuts.Label(binding.Id),
                KeepActionFocus = binding.PaletteKeepsFocus,
                ExecuteAsync = () =>
                {
                    if (binding.PaletteKeepsFocus)
                        terminal.FocusTerminal();
                    terminal.InvokeTerminalShortcut(binding.Id);
                    return Task.CompletedTask;
                },
            })];
    }

    // ---- Local profiles: default launch + split-button menu ----

    /// <summary>Opens the default local profile; falls back to the SSH editor when no
    /// local shell was discovered at all (unlikely — cmd.exe always exists).</summary>
    private void OpenDefaultLocalProfile()
    {
        var profile = Core.Local.LocalShellDiscovery.DefaultProfile(
            App.Store, App.Settings.Current.DefaultLocalProfileId, App.AvailableLocalShells);
        if (profile is not null)
            ConnectSession(profile);
        else
            _ = OpenSessionEditorAsync(existing: null, defaultFolder: "");
    }

    private async Task OpenLocalProfileEditorAsync(
        Session? existing,
        string defaultFolder,
        SessionSettingsTarget initialTarget = SessionSettingsTarget.General)
    {
        existing = Saved(existing);
        var isCurrentDefault = existing is not null && App.Settings.Current.DefaultLocalProfileId == existing.Id;
        var dialog = new LocalProfileEditDialog(
            ViewModel.LocalFolderPathsForPicker, existing, defaultFolder, isCurrentDefault, initialTarget)
        {
            XamlRoot = Root.XamlRoot,
        };
        await dialog.ShowModalAsync();
        if (dialog.Result is not { } result)
            return;

        if (existing is null)
            ViewModel.AddSession(result, null);
        else if (RebaseOnSaved(existing, result) is { } merged)
            ViewModel.UpdateSession(merged, null);
        else
            return;
        if (dialog.MakeDefault && App.Settings.Current.DefaultLocalProfileId != result.Id)
            App.SaveSettings(App.Settings.Current with { DefaultLocalProfileId = result.Id });
    }

    // ---- Custom title bar ----

    /// <summary>
    /// Merges the app content into the title bar: the 48px AppTitleBar row hosts the
    /// menus, quick connect box and window buttons; the system draws only the caption
    /// buttons. Interactive controls are punched out of the drag region with
    /// passthrough rects, which must be recomputed on every layout/scale change.
    /// </summary>
    private void InitializeTitleBar()
    {
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
        {
            AppTitleBar.Height = double.NaN; // Win10 fallback: keep the row as a plain toolbar
            return;
        }
        // The Window-level property (not AppWindow.TitleBar's) is what installs the
        // fallback drag region across the top strip; without it nothing is draggable.
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
        ApplyTitleBarButtonColors(App.CurrentTheme);
        TitleBarIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
            new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")));
        AppTitleBar.Loaded += (_, _) => UpdateTitleBarRegions();
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        // Re-assert regions on every activation: layout changes elsewhere in the window
        // (e.g. opening a second split group) can disturb the non-client drag region.
        Activated += (_, _) => UpdateTitleBarRegions();
        // The center/right blocks move without AppTitleBar itself resizing (e.g. the
        // MenuBar collapsing items), so track them individually too.
        TitleBarMenus.SizeChanged += (_, _) => UpdateTitleBarRegions();
        QuickConnectHost.SizeChanged += (_, _) =>
        {
            UpdateQuickConnectHint();
            UpdateTitleBarRegions();
        };
        TitleBarButtons.SizeChanged += (_, _) => UpdateTitleBarRegions();
    }

    // ---- narrow windows ----

    // Title bar width, in DIPs, below which quick connect folds into a button. Measured at
    // 100%: menus 314, caption buttons 144.
    private const double TitleBarSearchWidth = 780;
    // Keeps the compact title bar and a usable tab area (rail + minimum tree + tabs).
    private const double MinimumWindowWidth = 740;
    private const double MinimumWindowHeight = 480;

    private bool _quickConnectExpanded;
    private bool _paneOverlay;
    private bool _overlayPaneShown;
    private TabViewModel? _lastActiveTab;

    /// <summary>Whether a sessions pane is on screen: the floating one on a narrow window,
    /// otherwise the saved docked state.</summary>
    private bool SessionsPaneShown => _paneOverlay ? _overlayPaneShown : _sessionsPaneOpen;

    private void InitializeNarrowLayout()
    {
        AppTitleBar.SizeChanged += (_, _) => ApplyTitleBarWidth();
        Root.Loaded += (_, _) =>
        {
            ApplyMinimumWindowSize();
            ApplyWindowWidth();
            Root.XamlRoot.Changed += (_, _) =>
            {
                ApplyMinimumWindowSize();
                ApplyWindowWidth();
            };
        };
        foreach (var pane in SessionsPanes())
            pane.KeyDown += SessionsPane_KeyDown;
        // Opening or switching to a tab from the floating pane is done with it.
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.StatusText) || ReferenceEquals(ViewModel.ActiveTab, _lastActiveTab))
                return;
            _lastActiveTab = ViewModel.ActiveTab;
            if (_paneOverlay && _overlayPaneShown)
                SetSessionsPaneOpen(false);
        };
    }

    private Grid[] SessionsPanes() => [SessionsPane, WorkspacesPane, RecentPane, RecordingsPane];

    private void ApplyWindowWidth()
    {
        UpdatePaneMode();
        LimitTreeWidth();
    }

    private void UpdatePaneMode()
    {
        if (Root.XamlRoot is not { } root)
            return;
        var overlay = WindowLayout.Floats(App.Settings.Current.SessionsPaneLayout, root.Size.Width, _paneOverlay);
        if (overlay == _paneOverlay)
        {
            if (_paneOverlay && _overlayPaneShown)
                ApplySessionsRailLayout(); // keep the floating width within the window
            return;
        }
        if (overlay && _sessionsPaneOpen && TreeWidthIsUserChosen)
            _sessionsPaneWidth = TreeColumn.ActualWidth;
        // The floating pane starts closed; docking restores the saved state.
        _paneOverlay = overlay;
        _overlayPaneShown = false;
        CancelSessionsPaneAnimation();
        ApplySessionsRailLayout();
    }

    /// <summary>The saved width, capped so the floating pane leaves the tabs in view.</summary>
    private double OverlayPaneWidth() => WindowLayout.FloatingWidth(
        _sessionsPaneWidth, Root.XamlRoot?.Size.Width ?? 1000, MainArea.ColumnDefinitions[0].ActualWidth);

    private void PaneDismissLayer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        SetSessionsPaneOpen(false);
    }

    private void SessionsPane_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || !_paneOverlay || !_overlayPaneShown)
            return;
        e.Handled = true;
        SetSessionsPaneOpen(false);
        FocusActiveTerminal();
    }

    /// <summary>AppWindow sizes are physical pixels, so the minimum follows the display scale.</summary>
    private void ApplyMinimumWindowSize()
    {
        var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        if (!double.IsFinite(scale) || scale <= 0 || AppWindow.Presenter is not OverlappedPresenter presenter)
            return;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(MinimumWindowWidth * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(MinimumWindowHeight * scale);
    }

    /// <summary>Folds quick connect into a search button that expands over the menus while
    /// it is in use.</summary>
    private void ApplyTitleBarWidth()
    {
        var width = AppTitleBar.ActualWidth;
        var compact = width < TitleBarSearchWidth;
        if (!compact)
            _quickConnectExpanded = false;
        var showBox = !compact || _quickConnectExpanded;
        QuickConnectHost.Visibility = showBox ? Visibility.Visible : Visibility.Collapsed;
        QuickConnectButton.Visibility = showBox ? Visibility.Collapsed : Visibility.Visible;
        TitleBarMenus.Visibility = compact && _quickConnectExpanded ? Visibility.Collapsed : Visibility.Visible;
        UpdateTitleBarRegions();
    }

    private void QuickConnectButton_Click(object sender, RoutedEventArgs e) => FocusQuickConnectBox();

    /// <summary>Focuses quick connect, expanding it first when the title bar shows only its button.</summary>
    private void FocusQuickConnectBox()
    {
        CancelTerminalFocus();
        if (QuickConnectHost.Visibility == Visibility.Visible)
        {
            QuickConnectBox.Focus(FocusState.Programmatic);
            return;
        }
        // Focus the box before the search button hides. Hiding a focused button moves
        // focus on to the next control, which would collapse the box again at once.
        _quickConnectExpanded = true;
        TitleBarMenus.Visibility = Visibility.Collapsed;
        QuickConnectHost.Visibility = Visibility.Visible;
        AppTitleBar.UpdateLayout();
        QuickConnectBox.Focus(FocusState.Programmatic);
        ApplyTitleBarWidth();
    }

    private void CollapseQuickConnectIfIdle()
    {
        if (!_quickConnectExpanded)
            return;
        // Focus can pass through the suggestion list; decide once it has settled.
        DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_quickConnectExpanded || QuickConnectHasFocus() || QuickConnectBox.IsSuggestionListOpen)
                return;
            _quickConnectExpanded = false;
            ApplyTitleBarWidth();
        });
    }

    /// <summary>Focus sits on the box's inner TextBox; the AutoSuggestBox's own FocusState stays Unfocused.</summary>
    private bool QuickConnectHasFocus()
    {
        for (var element = XamlFocus.GetFocusedElement(Root.XamlRoot) as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, QuickConnectBox))
                return true;
        }
        return false;
    }

    /// <summary>A wide saved tree pane gives way to the tabs on a narrow window. The saved
    /// width is kept and returns when the window widens.</summary>
    private void MainArea_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyWindowWidth();

    private void LimitTreeWidth()
    {
        // The window's width, not MainArea's: a grid whose columns overflow is arranged at
        // its overflowing width and clipped, so MainArea never reports less.
        if (Root.XamlRoot is not { } root)
            return;
        var fixedColumns = MainArea.ColumnDefinitions[0].ActualWidth + TreeSplitterColumn.ActualWidth;
        TreeColumn.MaxWidth = WindowLayout.DockedMaxWidth(root.Size.Width, fixedColumns);
    }

    /// <summary>The tree's current width, unless the window is narrowing it below the saved width.</summary>
    private bool TreeWidthIsUserChosen => WindowLayout.IsChosenWidth(TreeColumn.ActualWidth, TreeColumn.MaxWidth);

    /// <summary>Caption buttons live outside XAML theming; keep them in sync with the app theme.</summary>
    private void ApplyTitleBarButtonColors(string theme)
    {
        theme = App.ResolveTheme(theme);
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
            return;
        var tb = AppWindow.TitleBar;
        var palette = ThemeVisualPalette.For(theme);
        if (palette.IsHighContrast)
        {
            tb.ButtonBackgroundColor = palette.Shell;
            tb.ButtonInactiveBackgroundColor = palette.Shell;
            tb.ButtonForegroundColor = palette.TreeForeground;
            tb.ButtonInactiveForegroundColor = palette.TreeForeground;
            tb.ButtonHoverBackgroundColor = palette.TreeSelection;
            tb.ButtonHoverForegroundColor = palette.TreeSelectionForeground;
            tb.ButtonPressedBackgroundColor = palette.TreeSelection;
            tb.ButtonPressedForegroundColor = palette.TreeSelectionForeground;
            return;
        }
        var dark = !ThemeCatalog.IsLight(theme);
        // Fluent's caption colors, moved into the theme when "Everything" colors the controls.
        Windows.UI.Color Caption(uint argb) => FluentThemeColors.Retint(argb, dark, palette);
        var fg = dark ? Caption(0xFFFFFFFF) : Caption(0xFF000000);
        tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonForegroundColor = fg;
        tb.ButtonInactiveForegroundColor = Caption(0xFF808080);
        tb.ButtonHoverBackgroundColor = dark ? Caption(0x19FFFFFF) : Caption(0x19000000);
        tb.ButtonHoverForegroundColor = fg;
        tb.ButtonPressedBackgroundColor = dark ? Caption(0x32FFFFFF) : Caption(0x32000000);
        tb.ButtonPressedForegroundColor = fg;
    }

    private bool _updatingTitleBarRegions;

    private void UpdateTitleBarRegions()
    {
        if (_updatingTitleBarRegions
            || _windowClosed
            || AppTitleBar.XamlRoot is null
            || !AppWindow.TitleBar.ExtendsContentIntoTitleBar
            || !AppWindow.IsVisible
            || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            return;
        var scale = AppTitleBar.XamlRoot.RasterizationScale;
        if (!double.IsFinite(scale) || scale <= 0)
            return;

        _updatingTitleBarRegions = true;
        try
        {
            var leftInset = Math.Max(0, AppWindow.TitleBar.LeftInset);
            var rightInset = Math.Max(0, AppWindow.TitleBar.RightInset);
            var leftDip = TitleBarInset(leftInset, scale);
            var rightDip = TitleBarInset(rightInset, scale);
            // Changing either inset shifts right-aligned title-bar controls horizontally without
            // changing their own size (so SizeChanged never fires). Flush layout first so
            // TransformToVisual reads their new slots instead of stale positions over the
            // system caption buttons.
            if (Math.Abs(TitleBarLeftPadding.Width.Value - leftDip) > 0.01
                || Math.Abs(TitleBarRightPadding.Width.Value - rightDip) > 0.01)
            {
                TitleBarLeftPadding.Width = new GridLength(leftDip);
                TitleBarRightPadding.Width = new GridLength(rightDip);
                AppTitleBar.UpdateLayout();
            }

            var titleBarWidth = (int)Math.Round(AppTitleBar.ActualWidth * scale);
            var titleBarHeight = (int)Math.Round(AppTitleBar.ActualHeight * scale);
            var rects = new List<Windows.Graphics.RectInt32>();
            foreach (var el in new FrameworkElement[] { TitleBarMenus, QuickConnectHost, TitleBarButtons })
            {
                if (el.ActualWidth == 0 || el.ActualHeight == 0)
                    continue;
                var bounds = el.TransformToVisual(null)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, el.ActualWidth, el.ActualHeight));
                var physical = new PixelRect(
                    (int)Math.Round(bounds.X * scale),
                    (int)Math.Round(bounds.Y * scale),
                    (int)Math.Round(bounds.Width * scale),
                    (int)Math.Round(bounds.Height * scale));
                if (WindowLayout.ClipTitleBarPassthrough(physical, titleBarWidth, leftInset, rightInset) is { } clipped)
                    rects.Add(Rect(clipped));
            }
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            // Explicit caption strip: don't rely on the framework's fallback drag region,
            // which proved flaky right after layout changes. Passthrough wins where they overlap.
            if (WindowLayout.TitleBarCaption(titleBarWidth, titleBarHeight, leftInset, rightInset) is { } caption)
                source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, [Rect(caption)]);
            else
                source.ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption);
            source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, [.. rects]);
        }
        finally
        {
            _updatingTitleBarRegions = false;
        }
    }

    /// <summary>Caption insets can be transiently negative mid-DPI change (moving between
    /// monitors, docking/undocking); GridLength throws on those, so clamp to zero.</summary>
    internal static double TitleBarInset(int physicalInset, double scale)
    {
        var inset = physicalInset / scale;
        return double.IsFinite(inset) && inset > 0 ? inset : 0;
    }

    private TerminalProgress _taskbarProgress;

    /// <summary>Mirrors this window's combined tab progress on its taskbar button.</summary>
    private void ApplyTaskbarProgress()
    {
        var progress = ViewModel.Progress;
        if (progress == _taskbarProgress)
            return;
        _taskbarProgress = progress;
        try
        {
            Interop.TaskbarProgress.Apply(WinRT.Interop.WindowNative.GetWindowHandle(this), progress);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            App.ReportRecoverableError(ex);
        }
    }

    private void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        // Save before potentially cancelling this event for the open-tabs confirmation.
        // Calling Close() after that dialog is accepted does not reliably raise a second
        // AppWindow.Closing event, so waiting for the confirmed pass can lose the bounds.
        SaveWindowPlacement();

        // File > Exit, Alt+F4, the title-bar close button, and other window-close
        // requests all come through this event. Require confirmation when closing
        // open sessions, but let an empty window close immediately.
        if (_closeConfirmed || !ViewModel.AllTabs.Any())
            return;
        if (!NeedsCloseConfirmation())
            return;

        args.Cancel = true;
        // The prompt shows inside this window. A close from the taskbar can arrive while the
        // window is minimized or behind others, and a second click while the prompt waits
        // behind another of this window's dialogs would otherwise look dead: bring the
        // window forward so the dialog that has to be answered first is in view.
        BringToFront();
        if (_closePromptOpen)
            return;

        _closePromptOpen = true;
        _ = ConfirmWindowCloseAsync();
    }

    private bool NeedsCloseConfirmation() =>
        App.Settings.Current.ConfirmCloseActiveSessions && ViewModel.AllTabs.Any(tab => !tab.IsAppPage);

    /// <remarks>Waits for dialogs queued ahead of it before counting sessions, so the count is
    /// current when the prompt appears. A session that arrives while the prompt is open (a
    /// tab dragged in, a jump-list launch) wasn't part of the question, so the prompt asks
    /// again; sessions that close meanwhile only make the answer safer.</remarks>
    private async Task ConfirmWindowCloseAsync()
    {
        try
        {
            while (true)
            {
                if (Root.XamlRoot is { } xamlRoot)
                    await ModalDialogPresenter.WaitForQueuedDialogsAsync(xamlRoot);
                if (_windowClosed)
                    return;
                if (!NeedsCloseConfirmation())
                {
                    _closeConfirmed = true;
                    Close();
                    return;
                }

                var sessions = ViewModel.AllTabs.Where(tab => !tab.IsAppPage).ToHashSet();
                var count = sessions.Count;
                var sessionText = count == 1 ? "session" : "sessions";
                var pronoun = count == 1 ? "it" : "them";
                var confirmed = await ConfirmDialog.ConfirmAsync(
                    Root.XamlRoot,
                    "Exit resesh?",
                    $"Are you sure you want to exit? You have {count} open {sessionText}. Exiting will close {pronoun}.",
                    "Exit",
                    acceptY: true);
                if (!confirmed || _windowClosed)
                    return;
                if (ViewModel.AllTabs.Any(tab => !tab.IsAppPage && !sessions.Contains(tab)))
                    continue;

                _closeConfirmed = true;
                Close();
                return;
            }
        }
        catch (Exception ex)
        {
            App.ReportRecoverableError(ex);
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = PinButton.IsChecked == true;
    }

    // ---- Command history overlay ----

    private OverlayFocusSession? _historyFocus;

    private void InitializeHistoryOverlay()
    {
        HistoryOverlay.CloseRequested += () => CloseHistory(restoreFocus: true);
        HistoryOverlay.CanInsert = () =>
            ViewModel.ActiveTab is { View: TerminalTabView, AcceptsCommands: true };
        HistoryOverlay.InsertCommand = async entry =>
        {
            if (ViewModel.ActiveTab?.View is not TerminalTabView view || !await view.InsertTextAsync(entry.Command))
                return false;
            // Focus belongs to the terminal now; closing must not send it back.
            if (HistoryOverlay.IsOpen)
                _historyFocus = OverlayFocusSession.Terminal;
            return true;
        };
        HistoryOverlay.SessionNames = () => App.Store.Sessions.ToDictionary(session => session.Id, session => session.Name);
        HistoryOverlay.OpenSession = entry =>
        {
            if (entry.SessionId is { } id && App.Store.Find(id) is { } session)
            {
                CloseHistory(restoreFocus: false);
                ConnectSession(session);
            }
            else
            {
                CloseHistory(restoreFocus: true);
            }
        };
        HistoryOverlay.TurnOnRequested = () =>
        {
            if (!App.SaveSettings(App.Settings.Current with { KeepCommandHistory = true }))
                return;
            HistoryOverlay.SetHistoryEnabled(true);
        };
    }

    private void ShowHistory(Guid? sessionId = null)
    {
        CancelTerminalFocus();
        // Reopening keeps the overlay's focus session; replacing the palette takes the palette's.
        var focus = CloseHistory(restoreFocus: false)
            ?? CloseCommandPalette(restoreFocus: false)
            ?? CaptureOverlayFocus();
        _historyFocus = focus;
        var settings = App.Settings.Current;
        HistoryOverlay.Open(settings.KeepCommandHistory, sessionId, settings.FontFamily);
    }

    /// <summary>The history overlay's only close path. Returns its focus session; restores
    /// focus to it unless whatever replaces the overlay takes it.</summary>
    private OverlayFocusSession? CloseHistory(bool restoreFocus)
    {
        if (!HistoryOverlay.IsOpen)
            return null;
        HistoryOverlay.Close();
        var focus = _historyFocus;
        _historyFocus = null;
        if (restoreFocus)
            RestoreOverlayFocus(focus);
        return focus;
    }

    // ---- agent awareness (Phase 6.2) ----

    private void OnCommandCompletion(TabViewModel tab, Resesh.Core.Backend.CommandCompletion completion)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (Interop.WindowAlerts.IsForeground(hwnd) && tab.IsOnScreen && !tab.IsLocked
            && tab.View is TerminalTabView { IsRewinding: false })
            return; // The tab's completion tooltip is enough when its output is visible.

        var target = new WeakReference<TabViewModel>(tab);
        if (!Interop.CommandCompletionNotifications.TryShow(tab.Header, completion.ProgramName,
                completion.ExitCode, completion.Duration, () =>
                {
                    if (target.TryGetTarget(out var liveTab) && App.WindowFor(liveTab) is { } owner)
                        owner.ActivateCommandOutput(liveTab, completion.ExecutionId);
                }))
        {
            Interop.WindowAlerts.Flash(hwnd);
            ShowOperationNotice("Command finished", "Windows notifications are unavailable. " + tab.CompletionNotificationTooltip);
        }
    }

    private void ActivateCommandOutput(TabViewModel tab, long executionId)
    {
        if (!ViewModel.AllTabs.Contains(tab) || tab.View is not TerminalTabView view)
            return;
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.Restore();
        var group = ViewModel.GroupOf(tab);
        group.SelectedTab = tab;
        FocusGroup(group, userInitiated: true);
        Activate();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Interop.WindowAlerts.BringToForeground(hwnd);
        view.ScrollToCommand(executionId);
        FocusTabContent(tab, userInitiated: true);
        Trace($"Command completion activation foreground={Interop.WindowAlerts.IsForeground(hwnd)}");
    }

    /// <summary>
    /// An agent in some tab wants the user. Nothing happens for a tab the user is already
    /// looking at; otherwise the tab's own badge is the notification, plus (per settings)
    /// a taskbar flash and the system sound when the window itself is in the background.
    /// Content never leaves the app: the OS-level signals carry no agent text at all.
    /// </summary>
    private void OnAgentAlert(TabViewModel tab, Resesh.Core.Agents.AgentSnapshot snapshot)
    {
        var settings = App.Settings.Current;
        if (!settings.ShowAgentIcons)
            return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (Interop.WindowAlerts.IsForeground(hwnd) && tab.IsOnScreen)
            return;
        if (!Interop.WindowAlerts.IsForeground(hwnd))
        {
            if (settings.AgentAlertFlash)
                Interop.WindowAlerts.Flash(hwnd);
            if (settings.AgentAlertSound)
                Interop.WindowAlerts.Beep();
        }
    }

    /// <summary>Tab menu: pin an agent identity for this tab (null = auto-detect).</summary>
    public void SetTabAgent(TabViewModel tab, string? key)
    {
        if (tab.View is TerminalTabView view)
            view.SetAgentOverride(key);
    }

    /// <summary>Persists whatever the tab is showing as the session's default identity, so
    /// new tabs of this session start there. Saved sessions only — an ad-hoc or deleted
    /// session has nowhere to keep it.</summary>
    public void SaveTabAgentAsSessionDefault(TabViewModel tab)
    {
        if (tab.View is not TerminalTabView view || App.Store.Find(tab.Session.Id) is not { } session)
            return;
        var key = view.AgentOverride ?? view.AgentState.Key;
        ViewModel.UpdateSession(session with { Agent = key }, null);
    }

    public Task ShowAgentAdaptersAsync() => ShowSettingsAsync(GlobalSettingsTarget.Agents);

    // ---- settings ----

    /// <summary>Opens Settings in this window's Settings tab (or reuses the one already
    /// open, bringing it to the shown workspace) at the given field.</summary>
    private Task ShowSettingsAsync(GlobalSettingsTarget target)
    {
        var tab = OpenAppPage(AppPage.Settings, createdTab => CreateSettingsPage(createdTab), followShownWorkspace: true);
        if (tab.View is SettingsPage page)
            page.Navigate(target);
        return Task.CompletedTask;
    }

    private SettingsPage CreateSettingsPage(TabViewModel tab)
    {
        var settings = new SettingsViewModel(new SettingsEnvironment
        {
            Current = () => App.Settings.Current,
            Save = App.SaveSettings,
            SystemIsLight = App.SystemIsLight,
            HistorySize = () => App.History.SizeOnDisk(),
            HistoryDirectory = App.History.Directory,
            ClearHistory = () => App.History.Clear(),
            IsStorageFailure = Resesh.Core.History.CommandHistoryStore.IsStorageFailure,
            ReportError = App.ReportRecoverableError,
            CanLaunchAtSignIn = Program.UsesDefaultDataDirectory,
            LaunchAtSignIn = Interop.SignInLaunch.IsEnabled,
            SetLaunchAtSignIn = enabled => Interop.SignInLaunch.TrySet(enabled, Environment.ProcessPath!),
        });
        var page = new SettingsPage(settings);
        page.SectionShown += section => tab.SettingsSection = section;
        page.ConnectRequested += session => App.WindowFor(tab)?.ConnectSession(session);
        // Settings can be dragged to another window, so its sessions go through the window hosting it now.
        page.SessionsView.Owner = () => App.WindowFor(tab)?.ViewModel;
        page.SessionsView.EditSession = session => App.WindowFor(tab) is { } owner
            ? session.IsLocal
                ? owner.OpenLocalProfileEditorAsync(session, session.FolderPath)
                : owner.OpenSessionEditorAsync(session, session.FolderPath)
            : Task.CompletedTask;
        page.SessionsView.ConnectRequested += session => App.WindowFor(tab)?.ConnectSession(session);
        return page;
    }

    /// <summary>Re-reads this window's Settings pages, and Welcome, which shows some of the same
    /// settings. A page that is saving skips its own announcement (SettingsViewModel.Refresh).</summary>
    private void RefreshSettingsPages()
    {
        // Dragging Settings between windows can leave two Settings tabs in one window.
        foreach (var tab in ViewModel.AllTabs)
        {
            if (tab.View is SettingsPage page)
                page.ViewModel.Refresh();
            else if (tab.View is OnboardingView welcome)
                welcome.Refresh(App.Settings.Current);
        }
    }

    /// <summary>Runs a store follower once the write that raised it has finished. Stores
    /// announce from inside the writer's call, on its thread; a menu rebuilt there could
    /// land halfway through a workspace switch or a close, so followers wait their turn.</summary>
    private void AfterWrite(Action follow) => DispatcherQueue.TryPost(() =>
    {
        if (!_windowClosed)
            follow();
    });

    private void Settings_Changed(AppSettings before, AppSettings after) =>
        AfterWrite(() => ApplySettings(SettingsEffects.Between(before, after)));

    private void Highlights_Changed() => AfterWrite(RefreshHighlights);

    private bool _workspaceMenuQueued;

    private void Workspaces_Changed()
    {
        // A backup restore or a close can write several times in a row; rebuild once.
        if (_workspaceMenuQueued)
            return;
        _workspaceMenuQueued = true;
        AfterWrite(() =>
        {
            _workspaceMenuQueued = false;
            RefreshWorkspaceMenu();
            App.RefreshWindowTitles(); // a title names the shown workspace
        });
    }

    // Not a saved setting, but shown on every Settings page.
    private void SignInLaunch_Changed() => AfterWrite(RefreshSettingsPages);

    /// <summary>Applies the saved settings to what <paramref name="effect"/> names; see
    /// <see cref="SettingsEffects"/> for which settings change what.</summary>
    private void ApplySettings(SettingsEffect effect)
    {
        var settings = App.Settings.Current;
        if (effect.HasFlag(SettingsEffect.Theme))
            ApplyThemeToApp(App.CurrentTheme);
        if (effect.HasFlag(SettingsEffect.StatusBar))
            ApplyStatusBarVisibility(settings.ShowStatusBar);
        if (effect.HasFlag(SettingsEffect.PaneLayout))
            UpdatePaneMode();
        if (effect.HasFlag(SettingsEffect.Terminals))
            ApplyTerminalSettings(settings);
        if (effect.HasFlag(SettingsEffect.Recordings) && _sessionsPaneOpen && _selectedRailTab == "recordings")
            _ = ViewModel.RefreshRecordingsAsync();
        if (effect.HasFlag(SettingsEffect.RecentSessions))
            ViewModel.RefreshRecentSessions();
        if (effect.HasFlag(SettingsEffect.SettingsPages))
            RefreshSettingsPages();
        if (effect.HasFlag(SettingsEffect.WorkspaceRail))
            ApplyWorkspaceRailVisibility();
    }

    /// <summary>Terminals re-read the saved highlighting rules.</summary>
    internal void RefreshHighlights() => PreviewHighlights(null);

    private void PreviewHighlights(HighlightsStore? draft)
    {
        foreach (var tab in ViewModel.AllTabs)
            if (tab.View is TerminalTabView view)
                view.PreviewHighlights(draft);
    }
    private void ApplyStatusBarVisibility(bool visible)
    {
        StatusBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        StatusBarMenuItem.IsChecked = visible;
    }

    private void SetStatusBarVisible(bool visible) =>
        App.SaveSettings(App.Settings.Current with { ShowStatusBar = visible });

    private void ApplyTerminalSettings(AppSettings settings)
    {
        foreach (var tab in ViewModel.AllTabs)
        {
            if (tab.View is TerminalTabView view)
                view.ApplyNonThemeSettings(settings);
            else if (tab.View is TerminalPlayerView player)
                player.ApplySettings(settings);
            tab.NotifyAgentVisuals(); // the agent icon/badge is gated on a setting
        }
    }

    /// <summary>Shows an unsaved theme in this window, for Welcome's theme choice.</summary>
    internal void PreviewTheme(string theme) => ApplyThemeToApp(theme);

    /// <summary>Applies a reversible Settings-dialog theme preview without repeating
    /// layout, scrollback, or highlight work in every open terminal.</summary>
    private void ApplyThemeToApp(string theme)
    {
        theme = App.ResolveTheme(theme);
        var version = ++_themeApplyVersion;
        var requestedTheme = ThemeCatalog.IsLight(theme) ? ElementTheme.Light : ElementTheme.Dark;
        // Theme brushes for the standard controls were just added or removed (theme colors
        // set to or from Everything): drawn controls read them only when their theme
        // resources resolve again, which a RequestedTheme change does. Going through the
        // other theme forces one even when light/dark stays the same.
        var fluentVersion = App.SyncFluentThemeColors();
        var reresolve = fluentVersion != _fluentThemeColorsVersion;
        _fluentThemeColorsVersion = fluentVersion;
        if (Root.RequestedTheme == requestedTheme && !reresolve)
        {
            ApplyThemePalette(theme);
            return;
        }
        if (Root.RequestedTheme == requestedTheme)
            Root.RequestedTheme = requestedTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;

        // Fluent controls resolve a light/dark RequestedTheme change during the next
        // composition pass. Apply custom brushes in that pass too, before it is drawn,
        // so the tree, tab chrome, terminals, and Fluent buttons change as one frame.
        void ApplyPaletteBeforeRender(object? sender, object args)
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= ApplyPaletteBeforeRender;
            if (_windowClosed)
                return;
            if (version == _themeApplyVersion)
                ApplyThemePalette(theme);
        }

        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += ApplyPaletteBeforeRender;
        Root.RequestedTheme = requestedTheme;
    }

    private void ApplyThemePalette(string theme)
    {
        var palette = ThemeVisualPalette.For(theme);
        _themePalette = palette;
        palette.ApplyToAppResources();
        RepaintSplitterLines();
        foreach (var groupView in _groupViews.Values)
            groupView.ApplyTheme(palette);
        ApplyTitleBarButtonColors(theme); // caption buttons don't follow XAML theming
        foreach (var item in RailHome.Concat(RailWorkspaces))
            item.NotifyThemeChanged(); // brand marks are drawn in the rail's colour
        foreach (var tab in ViewModel.AllTabs)
        {
            if (tab.View is TerminalTabView view)
                view.ApplyTheme(theme);
            else if (tab.View is TerminalPlayerView player)
                player.ApplyTheme(theme);
            tab.ApplyAppTheme(theme);
        }
    }

    private void SyncEmptyState()
    {
        EmptyState.Visibility = ViewModel.TotalSessionCount == 0 && !ViewModel.IsFiltering
            ? Visibility.Visible : Visibility.Collapsed;
        NoFilterMatchesState.Visibility = ViewModel.IsFiltering && ViewModel.MatchCount == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static readonly object TraceGate = new();

    [System.Diagnostics.Conditional("DEBUG")]
    internal static void Trace(string message)
    {
        try
        {
            var dir = Program.LogDirectory;
            Directory.CreateDirectory(dir);
            // TraceHook producers (SSH/ConPTY read loops) call this off the UI thread, and a
            // second app instance or a log tail may hold the file — so serialize in-process,
            // share the handle, and never let diagnostics throw into the caller.
            lock (TraceGate)
            {
                using var stream = new FileStream(
                    Path.Combine(dir, "trace.log"),
                    FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream);
                writer.Write($"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
            }
        }
        catch (IOException)
        {
        }
    }

    // ---- Dialog helpers ----

    private async Task OpenSessionEditorAsync(Session? existing, string defaultFolder,
        SessionKind newKind = SessionKind.Ssh, string? notice = null,
        SessionSettingsTarget initialTarget = SessionSettingsTarget.General)
    {
        existing = Saved(existing);
        var dialog = new SessionEditDialog(ViewModel.FolderPathsForPicker, existing, defaultFolder, App.SshKeys,
            notice, initialTarget, newKind)
        {
            XamlRoot = Root.XamlRoot,
        };
        await dialog.ShowModalAsync();
        if (dialog.Result is not { } result)
            return;

        if (existing is null)
            ViewModel.AddSession(result, dialog.Password);
        else if (RebaseOnSaved(existing, result) is { } merged)
            ViewModel.UpdateSession(result = merged, dialog.Password);
        else
            return;
        dialog.SaveProxyPassword(result);
    }

    /// <summary>The session as saved now: a tree node, list row or tab can hold an older copy.</summary>
    private static Session? Saved(Session? session) =>
        session is not null && App.Store.Find(session.Id) is { } saved ? saved : session;

    /// <summary>An editor's changes applied to the session as saved now, so what changed while
    /// it was open (a folder moved in another window, an icon suggested on connect) is kept.
    /// Null, after a notice, when the session was deleted meanwhile: saving would bring it back.</summary>
    private Session? RebaseOnSaved(Session original, Session edited)
    {
        if (App.Store.Find(original.Id) is { } latest)
            return SessionMerge.Rebase(original, edited, latest);
        ShowOperationNotice("Changes not saved", $"\"{original.Name}\" was deleted while it was being edited.");
        return null;
    }

    private Task<string?> PromptAsync(string title, string placeholder, string initial) =>
        TextPromptDialog.PromptAsync(Root.XamlRoot, title, placeholder, initial);

    private Task<bool> ConfirmAsync(
        string title,
        string message,
        string primaryText = "Delete",
        bool acceptY = false) =>
        ConfirmDialog.ConfirmAsync(Root.XamlRoot, title, message, primaryText, acceptY);
}

/// <summary>One row in the quick connect dropdown: a saved session match or an ad-hoc target.</summary>
public sealed class QuickConnectSuggestion
{
    public string Display { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Glyph { get; init; } = "\uEDA2";
    public Session Session { get; init; } = null!;

    /// <summary>AutoSuggestBox writes this into the text box when a suggestion is chosen.</summary>
    public override string ToString() => Display;
}
