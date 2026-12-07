using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Resesh.App.ViewModels;
using Resesh.Core.Input;
using Resesh.Core.Layout;
using Resesh.Core.Models;

namespace Resesh.App.Controls;

/// <summary>What a tab group needs from the window: dialogs, group management, the single close pathway.</summary>
public interface ITabGroupHost
{
    MainViewModel ViewModel { get; }

    /// <summary>The window is minimized, hidden, locked, display-off, or suspended, so nothing in it is on screen.</summary>
    bool IsWindowHidden { get; }

    /// <summary>The window is the active foreground window.</summary>
    bool IsWindowActive { get; }

    /// <summary>The system is currently suspending (sleep / Modern Standby).</summary>
    bool IsSystemSuspended { get; }
    /// <summary>The user or the app chose this pane.</summary>
    void FocusGroup(TabGroupViewModel group, bool userInitiated = false);

    /// <summary>The pane's tab strip changed its selection.</summary>
    void FocusGroupForSelection(TabGroupViewModel group);
    /// <summary>Moves keyboard focus into the tab's terminal through the window's focus coordinator.</summary>
    void FocusTabContent(TabViewModel tab, bool userInitiated = false);
    Task RequestCloseTabAsync(TabViewModel tab);
    Task RequestCloseManyAsync(IReadOnlyList<TabViewModel> tabs, string description);
    void SplitRight(TabViewModel tab);
    void SplitDown(TabViewModel tab);
    void SplitTab(TabViewModel tab, TabGroupViewModel targetGroup, SplitDirection direction);
    void ToggleZoom(TabViewModel tab);
    void MoveTabBetweenGroups(TabViewModel tab, TabGroupViewModel targetGroup, int targetIndex, bool userInitiated = false);
    void TransferTabToGroup(
        TabViewModel tab,
        ITabGroupHost sourceHost,
        TabGroupViewModel targetGroup,
        int targetIndex);
    void DetachTabForTransfer(TabViewModel tab);
    /// <summary>The tab was dropped on the desktop at <paramref name="drop"/> (physical
    /// pixels). <paramref name="grab"/> is where the pointer would hold it as the first tab
    /// of the only pane, in DIPs from the corner of the window's pane area.</summary>
    void TearOffTab(TabViewModel tab, Windows.Foundation.Point grab, Windows.Graphics.PointInt32 drop);
    void SetTabContentDropTargetsVisible(bool visible);
    void CloneSession(TabViewModel tab);
    void TogglePin(TabViewModel tab);
    Task OpenSessionOptionsAsync(TabViewModel tab);
    Task LockSessionAsync(TabViewModel tab);
    void ReconnectTab(TabViewModel tab);
    Task ManageRemoteSessionsAsync(TabViewModel tab);
    Task ManageTunnelsAsync(TabViewModel tab);
    void DisconnectTab(TabViewModel tab);
    void SendBreak(TabViewModel tab);
    Task EndRemoteSessionAsync(TabViewModel tab);
    void ToggleFilePane(TabViewModel tab);
    Task OpenFilePaneAtCurrentFolderAsync(TabViewModel tab);
    void OpenWorkingFolder(TabViewModel tab);
    Task OpenRecordingsLocationAsync();
    void SetTabAgent(TabViewModel tab, string? key);
    void SaveTabAgentAsSessionDefault(TabViewModel tab);
    Task ShowAgentAdaptersAsync();
}

public sealed partial class TabGroupView : UserControl
{
    // The drag itself is a TabDragSession (TabGroupView.Drag.cs); these are this strip's previews.
    private readonly Image _tabDragPreview = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    // Inactive headers paint no background of their own, so the dragged header's image
    // would show the tabs it passes over through it. The backdrop is the strip colour.
    private readonly Microsoft.UI.Xaml.Shapes.Rectangle _tabDragBackdrop = new()
    {
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
        RenderTransform = new TranslateTransform(),
    };
    private readonly TranslateTransform _tabDragPosition = new();
    private double _tabDragPointerOffset;
    private TabViewModel? _previewTab;
    private readonly Canvas _tabDragLayer = new() { IsHitTestVisible = false };
    private readonly List<(TabViewItem Item, double Opacity, Image Preview)> _dragItems = [];
    private readonly List<TabDragSlot> _dragSlots = [];
    private int _dragSourceIndex;
    private int _dragTargetIndex;
    private int _previewVersion;
    private ScrollViewer? _tabScrollViewer;
    private ContentPresenter? _tabViewport;
    private double _dragInitialScrollOffset;
    private double _dragPointerX;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _dragScrollTimer;

    private readonly ITabGroupHost _host;
    private readonly MenuFlyout _tabMenu;
    private TabViewModel? _menuTab;
    private TabViewModel? _middleClickTab;
    private SplitDirection _dropDirection = SplitDirection.Right;
    private bool _tabWidthRefreshQueued;
    private bool _fullTabWidthRefreshQueued;
    private bool _tabDividerRefreshQueued;
    private bool _tabDividerLayoutRefreshPending;
    private ThemeVisualPalette _themePalette = ThemeVisualPalette.For(App.CurrentTheme);
    private readonly SolidColorBrush _tabBackgroundBrush;
    private readonly SolidColorBrush _tabDividerBrush;
    private readonly SolidColorBrush _focusEdgeBrush = new(Microsoft.UI.Colors.Transparent);
    private bool _showsFocusEdge;
    private double _focusEdgeThickness = 1;
    private TabViewModel? _filePaneButtonTab;
    private Terminal.TerminalTabView? _filePaneButtonView;
    private double _expandedTabActionsWidth = TabStripSizing.ExpandedTabActionsFallbackWidth;
    private bool _terminalVisibilityDeferred;

    public TabGroupViewModel Group { get; }

    public TabGroupView(TabGroupViewModel group, ITabGroupHost host)
    {
        Group = group;
        _host = host;
        _tabBackgroundBrush = new SolidColorBrush(_themePalette.InactiveTab);
        _tabDividerBrush = new SolidColorBrush(_themePalette.Divider);
        InitializeComponent();
        _dragScrollTimer = DispatcherQueue.CreateTimer();
        _dragScrollTimer.Interval = TimeSpan.FromMilliseconds(30);
        _dragScrollTimer.IsRepeating = true;
        _dragScrollTimer.OnTick(ScrollDraggedTabs);
        _tabMenu = BuildTabMenu();
        _tabMenu.Closed += TabMenu_Closed;
        ObserveFilePaneButtonTab();

        // Source changes refresh the layout and action buttons. WinUI's native tab-items
        // event runs when it has received the new collection state; use that event to
        // recover full equal widths after a removal. Size changes cover a group that gains
        // space when a neighboring split is removed or resized.
        Group.Tabs.CollectionChanged += GroupTabs_CollectionChanged;
        Tabs.TabItemsChanged += (_, e) =>
        {
            // The full refresh briefly lays tabs out at content width, so skip it when the
            // remaining tabs already have their maximum width and nothing needs to grow.
            // Like a browser, a close under the pointer keeps the current widths (WinUI
            // holds them too); the tabs grow once the pointer leaves the strip.
            if (e.CollectionChange != Windows.Foundation.Collections.CollectionChange.ItemRemoved)
                return;
            if (_tabWidthHold.TabRemoved(HasShrunkTabs(), (int)e.Index, Group.Tabs.Count) == TabWidthAction.RefreshFull)
                QueueFullTabWidthRefresh();
        };
        Tabs.SizeChanged += (_, _) =>
        {
            // TabView caches equal item widths. Invalidating measure alone leaves the old
            // width in place when the strip narrows, so the ScrollViewer shifts tabs left.
            // Reset the mode to force WinUI to recalculate the shared width for this extent.
            QueueFullTabWidthRefresh();
            QueueTabDividerRefresh();
        };
        ExpandedTabActions.SizeChanged += (_, _) => UpdateTabActionLayout();
        TabStripHost.SizeChanged += (_, _) =>
        {
            UpdateTabActionLayout();
            QueueTabDividerRefresh();
        };

        // Focus tracking: interacting anywhere in this group focuses it.
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _host.FocusGroup(Group)), true);

        // Visibility must also follow the view model, not just TabView.SelectionChanged:
        // when the selected tab is closed, the TabView auto-selects a neighbor and raises
        // SelectionChanged BEFORE the TwoWay binding writes SelectedTab back — a sync from
        // that event reads the stale value and leaves the surviving terminal collapsed
        // (observed: blank terminal area after closing the active tab). This handler runs
        // when the write-back lands and re-syncs against the settled value.
        Group.PropertyChanged += Group_PropertyChanged;

        // Middle-click closes a tab (same confirmed pathway); TabView has no built-in support.
        Tabs.AddHandler(PointerPressedEvent, new PointerEventHandler(Tabs_PointerPressed), true);
        Tabs.AddHandler(PointerReleasedEvent, new PointerEventHandler(Tabs_PointerReleased), true);
        Tabs.AddHandler(RightTappedEvent, new RightTappedEventHandler(Tabs_RightTapped), true);
        // TabView can keep keyboard focus on an already-selected header after a click. In
        // that state the terminal cannot see Enter, so retain its stopped-terminal shortcut here.
        Tabs.AddHandler(KeyDownEvent, new KeyEventHandler(Tabs_KeyDown), true);
        // A clicked header takes focus after its pointer handling, which can land after
        // the focus queued from PointerPressed/SelectionChanged. Hand pointer focus on a
        // header straight back to the terminal; keyboard navigation between tabs keeps it.
        Tabs.GotFocus += Tabs_GotFocus;
        ActualThemeChanged += (_, _) => QueueTabTemplateRefresh();

        // TabView consumes drag events over parts of its strip without raising TabStripDrop.
        // Listen on the surrounding row even for handled events so its unused space remains
        // a cross-group drop target.
        TabStripHost.AddHandler(DragOverEvent, new DragEventHandler(TabStripHost_DragOver), true);
        TabStripHost.AddHandler(DropEvent, new DragEventHandler(TabStripHost_Drop), true);
        TabStripHost.AddHandler(DragLeaveEvent, new DragEventHandler(TabStripHost_DragLeave), true);
        _tabDragPreview.RenderTransform = _tabDragPosition;
        _tabDragPreview.HorizontalAlignment = HorizontalAlignment.Left;
        _tabDragPreview.VerticalAlignment = VerticalAlignment.Top;
        _tabDragBackdrop.Fill = _tabBackgroundBrush;
        _tabDragLayer.Children.Add(_tabDragBackdrop);
        _tabDragLayer.Children.Add(_tabDragPreview);
        TabStripHost.Children.Add(_tabDragLayer);
        AddHandler(DragOverEvent, new DragEventHandler(UpdateTabDragPreview), true);
        Unloaded += TabGroupView_Unloaded;
        Tabs.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(Tabs_PointerCaptureLost), true);
    }

    public void Dispose()
    {
        _dragScrollTimer.Stop();
        Group.Tabs.CollectionChanged -= GroupTabs_CollectionChanged;
        Group.PropertyChanged -= Group_PropertyChanged;
        _tabMenu.Closed -= TabMenu_Closed;
        if (_filePaneButtonTab is not null)
        {
            _filePaneButtonTab.PropertyChanged -= FilePaneButtonTab_PropertyChanged;
            _filePaneButtonTab = null;
        }
        if (_filePaneButtonView is not null)
        {
            _filePaneButtonView.FilePaneOpenChanged -= ActionButtonView_StateChanged;
            _filePaneButtonView.CommandsPanelOpenChanged -= ActionButtonView_StateChanged;
            _filePaneButtonView.CaptureStateChanged -= ActionButtonView_StateChanged;
            _filePaneButtonView = null;
        }
        _menuTab = null;
        _middleClickTab = null;
        _previewTab = null;
        _agent.Items.Clear();
        _highlight.Items.Clear();
    }

    private void GroupTabs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        CaptureTabMotion();
        if (_menuTab is not null && !Group.Tabs.Contains(_menuTab))
            _menuTab = null;
        if (_drag?.Source == this)
            EndTabDrag();
        QueueTabWidthRefresh();
        UpdateTabActionButtons();
        QueueTabDividerRefresh();
    }

    private void Group_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabGroupViewModel.SelectedTab))
        {
            SyncTerminalVisibility();
            _host.ViewModel.NotifyActiveTabChanged();
            ObserveFilePaneButtonTab();
            FocusTerminal(Group.SelectedTab);
            QueueTabDividerRefresh();
        }
    }

    private void TabMenu_Closed(object? sender, object e)
    {
        // Defer past the flyout's Click handler (WinUI can raise Closed before Click).
        DispatcherQueue.TryPost(() =>
        {
            if (!_tabMenu.IsOpen)
                _menuTab = null;
        });
    }

    private async Task PrepareTabDragPreviewAsync(TabViewModel tab, Windows.Foundation.Point pointer)
    {
        ResetTabDragPreview();
        if (tab.IsPinned
            || Tabs.ContainerFromIndex(Group.Tabs.IndexOf(tab)) is not TabViewItem item)
            return;

        var origin = item.TransformToVisual(TabStripHost).TransformPoint(new Windows.Foundation.Point());
        _tabDragPointerOffset = pointer.X - origin.X;
        _dragPointerX = pointer.X;
        _dragInitialScrollOffset = _tabScrollViewer?.HorizontalOffset ?? 0;
        _tabDragPreview.Width = item.ActualWidth;
        _tabDragPreview.Height = item.ActualHeight;
        _tabDragPosition.X = origin.X;
        _tabDragPosition.Y = origin.Y;
        _previewTab = tab;
        _tabDragPreview.Source = null;
        var version = _previewVersion;
        _dragSourceIndex = Group.Tabs.IndexOf(tab);
        _dragTargetIndex = _dragSourceIndex;
        for (var i = 0; i < Group.Tabs.Count; i++)
        {
            if (Tabs.ContainerFromIndex(i) is not TabViewItem container)
            {
                ResetTabDragPreview();
                return;
            }
            var bounds = container.TransformToVisual(TabStripHost).TransformBounds(
                new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
            var preview = i == _dragSourceIndex ? _tabDragPreview : new Image
            {
                Width = bounds.Width,
                Height = bounds.Height,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                RenderTransform = new TranslateTransform { X = bounds.X, Y = bounds.Y },
            };
            if (i != _dragSourceIndex)
                _tabDragLayer.Children.Insert(0, preview);
            _dragItems.Add((container, container.Opacity, preview));
            _dragItemOffsets.Add(0);
            _dragSlots.Add(new(bounds.X, bounds.Width));
        }
        try
        {
            // Native item slots clip translated headers. Use one overlay for all headers.
            foreach (var entry in _dragItems.ToArray())
            {
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await bitmap.RenderAsync(entry.Item.Header as UIElement ?? entry.Item);
                if (_previewVersion != version || _previewTab != tab)
                    return;
                entry.Preview.Source = bitmap;
            }
            if (_drag is { } drag && drag.Source == this && drag.Tab == tab)
                ShowTabDragPreview();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            if (_previewVersion == version)
                ResetTabDragPreview();
        }
    }

    private void ResetTabDragPreview()
    {
        StopDragScroll();
        // Drop, cancel, or a drag out to another group: the tabs slide on from where
        // their previews were drawn instead of snapping back to their old slots.
        if (_tabDragPreview.Visibility == Visibility.Visible)
            CaptureTabMotion();
        ++_previewVersion;
        _tabDragPreview.Visibility = Visibility.Collapsed;
        _tabDragBackdrop.Visibility = Visibility.Collapsed;
        _tabDragPreview.Source = null;
        _previewTab = null;
        foreach (var entry in _dragItems)
        {
            entry.Item.Opacity = entry.Opacity;
            _tabSlides.Remove(entry.Preview);
            if (entry.Preview != _tabDragPreview)
                _tabDragLayer.Children.Remove(entry.Preview);
        }
        SetTranslation(_tabDragPreview, 0);
        _dragItems.Clear();
        _dragItemOffsets.Clear();
        _dragSlots.Clear();
        QueueTabDividerRefresh();
    }

    private void ShowTabDragPreview()
    {
        if (_dragItems.Any(entry => entry.Preview.Source is null))
            return;
        foreach (var entry in _dragItems)
        {
            entry.Item.Opacity = 0;
            entry.Preview.Visibility = Visibility.Visible;
        }
        _tabDragBackdrop.Width = _tabDragPreview.Width;
        _tabDragBackdrop.Height = _tabDragPreview.Height;
        _tabDragBackdrop.Visibility = Visibility.Visible;
        SyncTabDragBackdrop();
        UpdateTabStripDivider();
    }

    private void SyncTabDragBackdrop()
    {
        var backdrop = (TranslateTransform)_tabDragBackdrop.RenderTransform;
        backdrop.X = _tabDragPosition.X;
        backdrop.Y = _tabDragPosition.Y;
    }

    private void UpdateTabDragPreview(object sender, DragEventArgs e)
    {
        if (CurrentDrag is not { } drag)
            return;

        e.DragUIOverride.IsContentVisible = false;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
        if (drag.Source != this || _dragSlots.Count == 0)
            return;

        _dragPointerX = e.GetPosition(TabStripHost).X;
        PositionTabDragPreview();
    }

    private Windows.Foundation.Rect TabViewportBounds() => _tabViewport is { } viewport
        ? viewport.TransformToVisual(TabStripHost).TransformBounds(
            new Windows.Foundation.Rect(0, 0, viewport.ActualWidth, TabStripHost.ActualHeight))
        : new Windows.Foundation.Rect(0, 0, Tabs.ActualWidth, TabStripHost.ActualHeight);

    private void PositionTabDragPreview()
    {
        if (CurrentDrag?.Source != this || _dragSlots.Count == 0)
            return;
        var viewport = TabViewportBounds();
        var scrollDelta = (_tabScrollViewer?.HorizontalOffset ?? 0) - _dragInitialScrollOffset;
        var left = Math.Clamp(_dragPointerX - _tabDragPointerOffset,
            viewport.Left, Math.Max(viewport.Left, viewport.Right - _tabDragPreview.Width));
        // One layout owns the preview and its gap. WinUI's native reordering is off.
        var placement = TabDragLayout.Resolve(_dragSlots, _dragSourceIndex,
            Group.Tabs.Count(t => t.IsPinned), left + scrollDelta);
        _tabDragPosition.X = placement.Left - scrollDelta;
        SyncTabDragBackdrop();
        _dragTargetIndex = placement.Index;
        _tabDragLayer.Clip = new RectangleGeometry
        {
            Rect = viewport,
        };
        for (var i = 0; i < _dragItems.Count; i++)
        {
            if (i == _dragSourceIndex)
                continue;
            var offset = TabDragLayout.Offset(i, _dragSourceIndex, _dragTargetIndex, _tabDragPreview.Width);
            ShiftDragPreview(i, offset);
            ((TranslateTransform)_dragItems[i].Preview.RenderTransform).X = _dragSlots[i].Left + offset - scrollDelta;
        }
    }

    private void UpdateDragScroll(DragEventArgs e)
    {
        // A completed drag waits only for a queued drop; nothing should scroll under it.
        if (CurrentDrag is not { Phase: TabDragPhase.Dragging } drag)
            return;
        if (drag.ScrollTarget != this)
            drag.ScrollTarget?.StopDragScroll();
        drag.ScrollTarget = this;
        _dragPointerX = e.GetPosition(TabStripHost).X;
        _dragScrollTimer.Start();
    }

    private void StopDragScroll()
    {
        _dragScrollTimer.Stop();
        if (_drag is { } drag && drag.ScrollTarget == this)
            drag.ScrollTarget = null;
    }

    private void ScrollDraggedTabs()
    {
        if (CurrentDrag is null || _tabScrollViewer is not { } viewer)
        {
            StopDragScroll();
            return;
        }
        var viewport = TabViewportBounds();
        var offset = TabDragLayout.ScrollOffset(viewer.HorizontalOffset, viewer.ScrollableWidth,
            _dragPointerX, viewport.Left, viewport.Right);
        if (offset != viewer.HorizontalOffset)
            viewer.ChangeView(offset, null, null, disableAnimation: true);
    }

    private void TabScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        PositionTabDragPreview();
        if (_drag?.StripTarget == this)
            PositionTabStripDropIndicator(_dragPointerX);
        QueueTabDividerRefresh();
    }

    private void HideSystemTabDragPreview(UIElement sender, DragStartingEventArgs args)
    {
        // Keep the system image empty even over window chrome or outside a drop target.
        using var transparent = new Windows.Graphics.Imaging.SoftwareBitmap(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, 1, 1,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        args.DragUI.SetContentFromSoftwareBitmap(transparent);
    }

    // ---- terminal hosting ----

    /// <summary>Where this group's terminals are drawn, below the tab strip.</summary>
    public FrameworkElement TerminalArea => TerminalHost;

    public void AddTerminal(UIElement view, bool focusIfSelected = true)
    {
        TerminalHost.Children.Add(view);
        SyncTerminalVisibility();
        // A new tab is selected before its view exists, so the selection change had
        // nothing to focus. Focus it now if it is the focused group's active tab, unless
        // the caller handles focus itself or the user is typing in search.
        if (focusIfSelected && Group.SelectedTab is { IsGroupFocused: true } tab && ReferenceEquals(tab.View, view))
            FocusTerminal(tab);
    }

    private void Tabs_Loaded(object sender, RoutedEventArgs e)
    {
        NormalizeTabStripTemplate();
        if (FindDescendant(Tabs, "TabListView") is ListViewBase list)
        {
            list.DragStarting -= HideSystemTabDragPreview;
            list.DragStarting += HideSystemTabDragPreview;
        }
        QueueTabWidthRefresh();
    }

    private void NormalizeTabStripTemplate()
    {
        DisableTabContainerTransitions();
        TrackTabStripPointer();

        // TabView reserves a 2px minimum column for TabStripHeader even when it is null.
        if (FindDescendant(Tabs, "TabContainerGrid") is Grid tabContainerGrid &&
            tabContainerGrid.ColumnDefinitions.Count > 0)
        {
            tabContainerGrid.ColumnDefinitions[0].MinWidth = 0;
            tabContainerGrid.ColumnDefinitions[0].Width = new GridLength(0);
        }

        // WinUI's TabViewListView template inserts a fixed 4px ItemsPresenter header
        // and another 1px on its ScrollContentPresenter. Keep the header object alive
        // because TabView visual states target its named border, but collapse its width.
        // Match these parts by base type and reach the header through the visual tree:
        // under Native AOT the template's ItemsPresenter and ScrollContentPresenter come
        // back as plain FrameworkElement and ContentPresenter, so exact-type checks fail.
        if (FindDescendant(Tabs, "TabsItemsPresenter") is { } itemsPresenter &&
            VisualTreeHelper.GetChildrenCount(itemsPresenter) > 0 &&
            VisualTreeHelper.GetChild(itemsPresenter, 0) is ContentControl header)
            header.Width = 0;

        if (FindDescendant(Tabs, "ScrollContentPresenter") is ContentPresenter scrollContent)
        {
            _tabViewport = scrollContent;
            scrollContent.Padding = new Thickness(0);

            if (VisualTreeHelper.GetParent(scrollContent) is Grid scrollViewerGrid &&
                scrollViewerGrid.ColumnDefinitions.Count > 0)
            {
                scrollViewerGrid.ColumnDefinitions[0].MinWidth = 0;
            }
        }
        if (FindDescendant(Tabs, "ScrollViewer") is ScrollViewer viewer && viewer != _tabScrollViewer)
        {
            if (_tabScrollViewer is not null)
                _tabScrollViewer.ViewChanged -= TabScrollViewer_ViewChanged;
            _tabScrollViewer = viewer;
            viewer.ViewChanged += TabScrollViewer_ViewChanged;
        }
    }

    internal void ApplyTheme(ThemeVisualPalette palette)
    {
        _themePalette = palette;
        // Keep these brush instances stable. WinUI can retain brushes from the existing
        // TabView visual tree when a live theme change rebuilds its template.
        _tabBackgroundBrush.Color = palette.InactiveTab;
        _tabDividerBrush.Color = palette.Divider;
        var background = _tabBackgroundBrush;
        var divider = _tabDividerBrush;
        Tabs.Background = background;
        TabStripActions.Background = background;
        ApplyStripEdge();
        FilePaneDivider.Fill = divider;
        Resources["TabViewBackground"] = background;
        Resources["TabViewBorderBrush"] = divider;
        Resources["CodeTabSeparatorBrush"] = divider;
    }

    /// <summary>Where the line under the tab strip sits: the top of the pane's content.</summary>
    internal double ContentEdgeTop => Math.Max(0, TabStripHost.ActualHeight - 1);

    /// <summary>Draws the line under the tab strip in the pane-focus color, or the plain
    /// divider when null. With the window's focus frame down the pane's sides, this closes
    /// a folder-shaped outline whose only opening is the selected tab.</summary>
    internal void SetFocusEdge(Windows.UI.Color? color, double thickness = 1)
    {
        _showsFocusEdge = color is not null;
        _focusEdgeThickness = thickness;
        if (color is { } focus)
            _focusEdgeBrush.Color = focus;
        ApplyStripEdge();
    }

    /// <summary>Keeps the terminal clear of the window's pane-focus frame, which is drawn over
    /// this pane's outer pixels. The window reserves the same room whether or not the frame is
    /// shown, so the terminal never moves when focus does.</summary>
    internal void SetContentInset(Thickness inset)
    {
        if (TerminalHost.Padding != inset)
            TerminalHost.Padding = inset;
    }

    private void ApplyStripEdge()
    {
        var edge = _showsFocusEdge ? _focusEdgeBrush : _tabDividerBrush;
        var height = _showsFocusEdge ? _focusEdgeThickness : 1;
        LeftTabStripDivider.Fill = edge;
        RightTabStripDivider.Fill = edge;
        LeftTabStripDivider.Height = height;
        RightTabStripDivider.Height = height;
    }

    private void QueueTabTemplateRefresh()
    {
        // RequestedTheme can rebuild TabView after ApplyTheme returns. Run after that
        // layout pass so WinUI's hidden header width and presenter padding stay removed.
        DispatcherQueue.TryPost(() => DispatcherQueue.TryPost(() =>
        {
            NormalizeTabStripTemplate();
            QueueTabWidthRefresh();
        }));
    }


    private void QueueTabWidthRefresh()
    {
        if (_tabWidthRefreshQueued)
            return;

        _tabWidthRefreshQueued = DispatcherQueue.TryPost(() =>
        {
            _tabWidthRefreshQueued = false;
            FindDescendant(Tabs, "TabsItemsPresenter")?.InvalidateMeasure();
            Tabs.InvalidateMeasure();
            QueueTabDividerRefreshAfterLayout();
        });
    }

    private bool HasShrunkTabs() => TabStripSizing.HasShrunkTabs(
        Group.Tabs.Select(tab => Tabs.ContainerFromItem(tab) is FrameworkElement container ? container.ActualWidth : 0));

    private void QueueFullTabWidthRefresh()
    {
        if (_fullTabWidthRefreshQueued)
            return;

        _fullTabWidthRefreshQueued = DispatcherQueue.TryPost(() =>
        {
            _fullTabWidthRefreshQueued = false;
            // WinUI otherwise defers this full-width path until a pointer event.
            Tabs.TabWidthMode = TabViewWidthMode.SizeToContent;
            Tabs.TabWidthMode = TabViewWidthMode.Equal;
            FindDescendant(Tabs, "TabsItemsPresenter")?.InvalidateMeasure();
            Tabs.InvalidateMeasure();
            QueueTabDividerRefreshAfterLayout();
        });
    }

    private void QueueTabDividerRefresh()
    {
        if (_tabDividerRefreshQueued)
            return;

        _tabDividerRefreshQueued = DispatcherQueue.TryPost(() =>
        {
            _tabDividerRefreshQueued = false;
            UpdateTabStripDivider();
        });
    }

    private void QueueTabDividerRefreshAfterLayout()
    {
        if (_tabDividerLayoutRefreshPending)
            return;

        _tabDividerLayoutRefreshPending = true;
        Tabs.LayoutUpdated += Tabs_DividerLayoutUpdated;
    }

    private void Tabs_DividerLayoutUpdated(object? sender, object e)
    {
        Tabs.LayoutUpdated -= Tabs_DividerLayoutUpdated;
        _tabDividerLayoutRefreshPending = false;
        UpdateTabStripDivider();
    }

    private void UpdateTabStripDivider()
    {
        if (TabMotionOwnsDivider())
            return;
        var hasSelection = Tabs.SelectedItem is not null;
        // During dragging, the preview headers move independently of their native slots.
        var dragging = _tabDragPreview.Visibility == Visibility.Visible;
        // A newly opened and selected tab can precede realization of its container.
        (double Left, double Width)? active = hasSelection && !dragging
            && Tabs.ContainerFromItem(Tabs.SelectedItem) is FrameworkElement { ActualWidth: > 0 } activeTab
            ? (activeTab.TransformToVisual(TabStripHost).TransformPoint(new Windows.Foundation.Point(0, 0)).X,
                activeTab.ActualWidth)
            : null;
        var widths = TabStripSizing.DividerWidths(TabStripHost.ActualWidth, hasSelection, dragging, active);
        LeftTabStripDivider.Width = widths.Left;
        RightTabStripDivider.Width = widths.Right;
        if (widths.RetryAfterLayout)
            QueueTabDividerRefreshAfterLayout();
    }

    private static FrameworkElement? FindDescendant(DependencyObject root, string name)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && element.Name == name)
                return element;

            if (FindDescendant(child, name) is { } descendant)
                return descendant;
        }

        return null;
    }

    public void RemoveTerminal(UIElement view)
    {
        TerminalHost.Children.Remove(view);
        SyncTerminalVisibility();
    }

    /// <summary>
    /// Closes a tab's terminal. Selection settles before any terminal changes visibility, so
    /// TabView's intermediate picks never reach the screen.
    /// </summary>
    public void CloseTerminal(UIElement? view, Action detachTab, Action disposeTab)
    {
        _terminalVisibilityDeferred = true;
        try { detachTab(); }
        finally { _terminalVisibilityDeferred = false; }
        SyncTerminalVisibility();
        if (view is not null)
            TerminalHost.Children.Remove(view);
        disposeTab();
    }

    /// <summary>The selected tab's terminal is shown, every other one collapsed. Terminals draw
    /// in-process, so a switch needs no hold or fade. A terminal nobody can see (a background
    /// tab, a minimized/locked/display-off window) also stops drawing and blinking, and tab
    /// chrome animations follow window visibility and activation.</summary>
    public void SyncTerminalVisibility()
    {
        if (_terminalVisibilityDeferred)
            return;
        var selected = Group.SelectedTab?.View;
        var hostHidden = _host.IsWindowHidden;
        var hostActive = _host.IsWindowActive;
        var systemSuspended = _host.IsSystemSuspended;
        var windowHidden = hostHidden || _isParked;
        foreach (var tab in Group.Tabs)
        {
            tab.IsWindowHidden = hostHidden;
            tab.IsWindowActive = hostActive;
        }
        // Show the selected terminal before collapsing any sibling. If focus is currently in a
        // sibling that is about to collapse, hand it straight to the newly shown terminal so
        // WinUI never has to pick an arbitrary fallback control (such as the filter box).
        var handoffFocus = !_isParked
            && ReferenceEquals(_host.ViewModel.FocusedGroup, Group)
            && selected is Terminal.TerminalTabView
            && TerminalHost.Children.Any(child => !ReferenceEquals(child, selected)
                && child is Terminal.TerminalTabView { IsTerminalFocused: true });

        if (selected is UIElement selectedElement && TerminalHost.Children.Contains(selectedElement))
        {
            if (selectedElement.Visibility != Visibility.Visible)
                selectedElement.Visibility = Visibility.Visible;
            if (handoffFocus && selectedElement is Terminal.TerminalTabView selectedTerminal)
                selectedTerminal.TryFocusTerminal();
        }

        foreach (var child in TerminalHost.Children)
        {
            var shown = ReferenceEquals(child, selected);
            var visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (child.Visibility != visibility)
                child.Visibility = visibility;
            var paused = !shown || windowHidden;
            if (child is Terminal.TerminalTabView terminal)
            {
                terminal.SetRenderingPaused(paused);
                terminal.SetWindowActive(hostActive && !windowHidden);
                terminal.SetSystemSuspended(systemSuspended);
            }
            else if (child is Terminal.TerminalPlayerView player)
            {
                player.SetRenderingPaused(paused);
            }
        }
    }

    // ---- tab-bar action buttons (show commands, current folder, file pane) ----

    private void ObserveFilePaneButtonTab()
    {
        if (_filePaneButtonTab is not null)
            _filePaneButtonTab.PropertyChanged -= FilePaneButtonTab_PropertyChanged;
        if (_filePaneButtonView is not null)
        {
            _filePaneButtonView.FilePaneOpenChanged -= ActionButtonView_StateChanged;
            _filePaneButtonView.CommandsPanelOpenChanged -= ActionButtonView_StateChanged;
            _filePaneButtonView.CaptureStateChanged -= ActionButtonView_StateChanged;
        }

        _filePaneButtonTab = Group.SelectedTab;
        _filePaneButtonView = _filePaneButtonTab?.View as Terminal.TerminalTabView;

        if (_filePaneButtonTab is not null)
            _filePaneButtonTab.PropertyChanged += FilePaneButtonTab_PropertyChanged;
        if (_filePaneButtonView is not null)
        {
            _filePaneButtonView.FilePaneOpenChanged += ActionButtonView_StateChanged;
            _filePaneButtonView.CommandsPanelOpenChanged += ActionButtonView_StateChanged;
            _filePaneButtonView.CaptureStateChanged += ActionButtonView_StateChanged;
        }

        UpdateTabActionButtons();
    }

    private void FilePaneButtonTab_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.View))
            ObserveFilePaneButtonTab();
        else if (e.PropertyName is nameof(TabViewModel.Session) or nameof(TabViewModel.IsLocked)
                 or nameof(TabViewModel.State) or nameof(TabViewModel.IsGroupFocused))
            UpdateTabActionButtons();
    }

    private void ActionButtonView_StateChanged() => UpdateTabActionButtons();

    /// <summary>The window split, zoomed or restored: the zoom button follows.</summary>
    public void RefreshLayoutActions() => UpdateTabActionButtons();

    private void UpdateTabActionButtons()
    {
        // An empty group has nothing the buttons could act on: hide the whole cluster.
        // App pages get no terminal actions, only zoom while the window has panes.
        var zoomAvailable = _host.ViewModel.IsSplit || _host.ViewModel.IsZoomed;
        var terminalTab = Group.SelectedTab is { IsAppPage: false };
        TabStripActions.Visibility = Group.Tabs.Count > 0 && (terminalTab || zoomAvailable)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RecordButton.Visibility = RewindButton.Visibility = ShowCommandsButton.Visibility =
            FilePaneDivider.Visibility = FilePaneToggle.Visibility = terminalTab ? Visibility.Visible : Visibility.Collapsed;
        ZoomButton.Visibility = ZoomOverflowItem.Visibility =
            zoomAvailable ? Visibility.Visible : Visibility.Collapsed;
        var zoomed = _host.ViewModel.IsZoomed;
        ZoomButton.IsChecked = ZoomOverflowItem.IsChecked = zoomed;
        ZoomGlyph.Glyph = zoomed ? "\uE73F" : "\uE740";
        var zoomLabel = zoomed ? "Restore split layout" : "Zoom tab";
        ToolTipService.SetToolTip(ZoomButton, AppShortcuts.ToolTip(zoomLabel, ShortcutIds.ZoomTab));
        AutomationProperties.SetName(ZoomButton, zoomLabel);
        ZoomOverflowItem.Text = zoomLabel;
        TabStripActions.Opacity = TabStripActionState.Opacity(Group.SelectedTab?.IsGroupFocused);
        UpdateTabActionLayout();

        var tab = Group.SelectedTab;
        var isOpen = tab?.View is Terminal.TerminalTabView { IsFilePaneOpen: true };
        var commandsOpen = tab?.View is Terminal.TerminalTabView { IsCommandsPanelOpen: true };
        var recording = tab?.View is Terminal.TerminalTabView { IsRecording: true };
        var rewinding = tab?.View is Terminal.TerminalTabView { IsRewinding: true };
        ShowCommandsButton.IsEnabled = tab is not null && !tab.IsLocked && tab.View is Terminal.TerminalTabView;
        FilePaneToggle.IsEnabled = tab?.Capabilities.FilePane == true
            && !tab.IsLocked
            && tab.View is Terminal.TerminalTabView;
        CurrentFolderOverflowItem.IsEnabled = TabStripActionState.CurrentFolderEnabled(tab);
        var explorerAvailable = tab?.View is Terminal.TerminalTabView { HasFileExplorer: true };
        OpenInExplorerOverflowItem.Visibility = explorerAvailable ? Visibility.Visible : Visibility.Collapsed;
        OpenInExplorerOverflowItem.IsEnabled = CurrentFolderOverflowItem.IsEnabled;
        RecordButton.IsEnabled = tab?.View is Terminal.TerminalTabView { CanRecord: true } && !tab.IsLocked;
        RewindButton.IsEnabled = tab?.View is Terminal.TerminalTabView { CanRewind: true } && !tab.IsLocked;
        RecordOverflowItem.IsEnabled = RecordButton.IsEnabled;
        RewindOverflowItem.IsEnabled = RewindButton.IsEnabled;
        ShowCommandsOverflowItem.IsEnabled = ShowCommandsButton.IsEnabled;
        FilePaneOverflowItem.IsEnabled = FilePaneToggle.IsEnabled;
        FilePaneToggle.IsChecked = isOpen;
        ShowCommandsButton.IsChecked = commandsOpen;
        RecordButton.IsChecked = recording;
        RecordStartIcon.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        RecordStopIcon.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        RewindButton.IsChecked = rewinding;
        FilePaneOverflowItem.IsChecked = isOpen;
        ShowCommandsOverflowItem.IsChecked = commandsOpen;
        RecordOverflowItem.IsChecked = recording;
        RewindOverflowItem.IsChecked = rewinding;

        var label = TabStripActionState.FilePaneLabel(isOpen);
        ToolTipService.SetToolTip(FilePaneToggle, AppShortcuts.ToolTip(label, ShortcutIds.FilePane));
        AutomationProperties.SetName(FilePaneToggle, label);
        var commandsLabel = TabStripActionState.CommandsLabel(commandsOpen);
        ToolTipService.SetToolTip(ShowCommandsButton, AppShortcuts.ToolTip(commandsLabel, ShortcutIds.CommandsPanel));
        AutomationProperties.SetName(ShowCommandsButton, commandsLabel);
        var recordingLabel = TabStripActionState.RecordingLabel(recording);
        ToolTipService.SetToolTip(RecordButton, recordingLabel);
        AutomationProperties.SetName(RecordButton, recordingLabel);
        var rewindLabel = TabStripActionState.RewindLabel(rewinding);
        ToolTipService.SetToolTip(RewindButton, rewindLabel);
        AutomationProperties.SetName(RewindButton, rewindLabel);
        FilePaneOverflowItem.Text = label;
        ShowCommandsOverflowItem.Text = commandsLabel;
        RecordOverflowItem.Text = recordingLabel;
        RewindOverflowItem.Text = rewindLabel;
    }

    private void UpdateTabActionLayout()
    {
        _expandedTabActionsWidth = TabStripSizing.ReserveActionsWidth(_expandedTabActionsWidth,
            ExpandedTabActions.Visibility == Visibility.Visible, ExpandedTabActions.ActualWidth);

        var useOverflow = TabStripSizing.UseOverflow(TabStripHost.ActualWidth, Group.Tabs.Count, _expandedTabActionsWidth);
        var expandedVisibility = useOverflow ? Visibility.Collapsed : Visibility.Visible;
        if (ExpandedTabActions.Visibility == expandedVisibility)
            return;

        ExpandedTabActions.Visibility = expandedVisibility;
        TabActionsOverflowButton.Visibility = useOverflow ? Visibility.Visible : Visibility.Collapsed;
        QueueTabWidthRefresh();
    }

    private void ZoomButton_Click(object sender, RoutedEventArgs e)
    {
        if (Group.SelectedTab is { } tab)
            _host.ToggleZoom(tab);
        // A toggle the window did not carry out must not stay flipped.
        UpdateTabActionButtons();
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (Group.SelectedTab?.View is Terminal.TerminalTabView view)
            await view.ToggleRecordingAsync();
        UpdateTabActionButtons();
    }

    private async void RewindButton_Click(object sender, RoutedEventArgs e)
    {
        if (Group.SelectedTab?.View is Terminal.TerminalTabView view)
            await view.ToggleRewindAsync();
        UpdateTabActionButtons();
    }

    private void ShowCommandsButton_Click(object sender, RoutedEventArgs e)
    {
        if (Group.SelectedTab is { View: Terminal.TerminalTabView view } tab)
        {
            view.ToggleCommandsPanel();
            // Keep keystrokes flowing to the terminal (panel rows refocus it likewise).
            FocusTerminal(tab, userInitiated: true);
        }
    }

    private async void CurrentFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (Group.SelectedTab is { } tab)
            await _host.OpenFilePaneAtCurrentFolderAsync(tab);
    }

    private async void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (Group.SelectedTab?.View is Terminal.TerminalTabView view)
            await view.OpenFileExplorerAsync();
    }

    private void FilePaneToggle_Click(object sender, RoutedEventArgs e) => ToggleSelectedFilePane();

    private void ToggleSelectedFilePane()
    {
        if (Group.SelectedTab is { } tab)
            _host.ToggleFilePane(tab);
        UpdateTabActionButtons();
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MainWindow.Trace($"Tabs_SelectionChanged: control={((e.AddedItems.Count > 0 ? e.AddedItems[0] : null) as TabViewModel)?.Header ?? "(none)"} vm={Group.SelectedTab?.Header ?? "(null)"}");
        SyncTerminalVisibility();
        // A parked pane's tabs close or change in the background; that never brings it forward.
        if (!_isParked)
            _host.FocusGroupForSelection(Group);
        _host.ViewModel.NotifyActiveTabChanged();
        FocusTerminal(Group.SelectedTab);
        QueueTabDividerRefresh();
    }

    private bool _isParked;

    /// <summary>The group belongs to a workspace in the background: out of the visual tree,
    /// its terminals connected but not drawing, and never taking focus.</summary>
    public bool IsParked
    {
        get => _isParked;
        set
        {
            if (_isParked == value)
                return;
            _isParked = value;
            if (value)
            {
                if (_drag?.Source == this)
                    EndTabDrag();
                if (_previewTab is not null || _dragItems.Count > 0)
                    ResetTabDragPreview();
                ReleaseTabStripHolds();
            }
            SyncTerminalVisibility();
        }
    }

    /// <summary>Routes terminal focus through the window's single focus coordinator when this
    /// pane is shown and focused.</summary>
    private void FocusTerminal(TabViewModel? tab, bool userInitiated = false)
    {
        if (_isParked || tab is null || !ReferenceEquals(_host.ViewModel.FocusedGroup, Group))
            return;
        _host.FocusTabContent(tab, userInitiated);
    }

    // ---- the single confirmed-close pathway (X button converges here too) ----

    private async void Tabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Item is TabViewModel tab)
            await _host.RequestCloseTabAsync(tab);
    }

    /// <summary>The custom ×: same confirmed-close pathway as every other close route.</summary>
    private async void TabCloseGlyph_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TabViewModel tab)
            await _host.RequestCloseTabAsync(tab);
    }

    private void TabHeader_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TabViewModel tab)
            tab.IsPointerOver = true;
    }

    private void TabHeader_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TabViewModel tab)
            tab.IsPointerOver = false;
    }

    private static TabViewModel? TabFromOriginalSource(object originalSource)
    {
        for (var d = originalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is TabViewItem item)
                return item.DataContext as TabViewModel;
        }
        return null;
    }

    private async void Tabs_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Tabs);
        var tab = TabFromOriginalSource(e.OriginalSource);
        _middleClickTab = point.Properties.IsMiddleButtonPressed ? tab : null;

        // SelectionChanged does not run when the selected tab is clicked again. Queue the
        // focus so the TabView can finish its pointer handling before focus enters the terminal.
        if (point.Properties.IsLeftButtonPressed && tab is not null && !IsButtonSource(e.OriginalSource))
        {
            FocusTerminal(tab, userInitiated: true);
            await PrepareTabDragPreviewAsync(tab, e.GetCurrentPoint(TabStripHost).Position);
        }
    }

    private static bool IsButtonSource(object originalSource)
    {
        for (var d = originalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
                return true;
            if (d is TabViewItem)
                return false;
        }
        return false;
    }

    private void Tabs_GotFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TabViewItem { FocusState: FocusState.Pointer })
            FocusTerminal(Group.SelectedTab, userInitiated: true);
    }

    private void Tabs_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter
            && Group.SelectedTab is { } tab
            && tab.IsStopped
            && !IsButtonSource(e.OriginalSource))
        {
            _host.ReconnectTab(tab);
            e.Handled = true;
        }
    }

    private async void Tabs_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag?.Source != this)
            ResetTabDragPreview();
        // Only close when press and release landed on the same tab.
        var pressed = _middleClickTab;
        _middleClickTab = null;
        if (pressed is not null
            && e.GetCurrentPoint(Tabs).Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased
            && ReferenceEquals(TabFromOriginalSource(e.OriginalSource), pressed))
        {
            await _host.RequestCloseTabAsync(pressed);
        }
    }

    // ---- context menu ----

    private void Tabs_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (TabFromOriginalSource(e.OriginalSource) is not { } tab)
            return;
        _menuTab = tab;
        ConfigureMenuFor(tab);
        _tabMenu.ShowAt(Tabs, e.GetPosition(Tabs));
        e.Handled = true;
    }

    private MenuFlyoutItem _rename = null!, _resetName = null!, _reconnect = null!, _disconnect = null!, _sendBreak = null!, _endRemote = null!,
        _close = null!, _closeDisconnected = null!, _closeOthers = null!, _closeRight = null!,
        _closeGroup = null!, _closeAll = null!, _pin = null!, _lock = null!, _clone = null!, _split = null!, _splitDown = null!, _zoomTab = null!,
        _options = null!, _manageRemote = null!, _tunnels = null!,
        _filePane = null!, _filePaneCwd = null!, _workingFolder = null!, _recordingsLocation = null!;
    private MenuFlyoutSubItem _highlight = null!, _agent = null!;

    /// <summary>Menu items that run a window command for the menu's tab, with whether each
    /// is enabled taken from that command's CanExecute: one rule for this menu, the Session
    /// menu, the palette and the shortcuts.</summary>
    private readonly List<(MenuFlyoutItem Item, Func<MainViewModel, System.Windows.Input.ICommand> Command)> _commandItems = [];

    private MenuFlyout BuildTabMenu()
    {
        MenuFlyoutItem Item(string text, Action<TabViewModel> action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) =>
            {
                if (_menuTab is { } tab)
                    action(tab);
            };
            return item;
        }

        MenuFlyoutItem CommandItem(string text, Func<MainViewModel, System.Windows.Input.ICommand> command)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) =>
            {
                // The tab may have changed while the menu was open; the command decides again.
                if (_menuTab is { } tab && command(_host.ViewModel) is { } target && target.CanExecute(tab))
                    target.Execute(tab);
            };
            _commandItems.Add((item, command));
            return item;
        }

        _rename = Item("Rename", tab => _ = RenameTabAsync(tab));
        _resetName = Item("Reset Name", tab => tab.TitleOverride = null);
        _reconnect = CommandItem("Reconnect", vm => vm.ReconnectCommand);
        _reconnect.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.ReconnectTab);
        _disconnect = CommandItem("Disconnect", vm => vm.DisconnectCommand);
        _sendBreak = CommandItem("Send Break", vm => vm.SendBreakCommand);
        _sendBreak.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.SendBreak);
        _manageRemote = CommandItem("Manage Remote Sessions…", vm => vm.ManageRemoteSessionsCommand);
        _tunnels = CommandItem("Tunnels…", vm => vm.ManageTunnelsCommand);
        _endRemote = CommandItem("End Remote Session…", vm => vm.EndRemoteSessionCommand);
        _filePane = CommandItem("File Pane", vm => vm.ToggleFilePaneCommand);
        _filePane.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.FilePane);
        _filePaneCwd = Item("Open File Pane at Terminal Folder", tab => _ = _host.OpenFilePaneAtCurrentFolderAsync(tab));
        _workingFolder = Item("Open Working Folder", tab => _host.OpenWorkingFolder(tab));
        _recordingsLocation = Item("Open Recordings Location", tab => _ = _host.OpenRecordingsLocationAsync());
        _close = CommandItem("Close", vm => vm.CloseTabCommand);
        _close.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.CloseTab);
        _closeDisconnected = Item("Close Disconnected Tabs", tab =>
            _ = _host.RequestCloseManyAsync(
                Group.Tabs.Where(tab => tab.IsStopped).ToList(),
                "disconnected tab(s) in this group"));
        _closeOthers = Item("Close Other Tabs", tab =>
            _ = _host.RequestCloseManyAsync(Group.Tabs.Where(t => t != tab).ToList(), "other tab(s)"));
        _closeRight = Item("Close Tabs to the Right", tab =>
            _ = _host.RequestCloseManyAsync(Group.Tabs.Skip(Group.Tabs.IndexOf(tab) + 1).ToList(), "tab(s) to the right"));
        _closeGroup = Item("Close Tab Group", tab =>
            _ = _host.RequestCloseManyAsync(Group.Tabs.ToList(), "tab(s) in this group"));
        _closeAll = Item("Close All Tabs", tab =>
            _ = _host.RequestCloseManyAsync(_host.ViewModel.AllTabs.ToList(), "tab(s)"));
        _pin = CommandItem("Pin Tab", vm => vm.TogglePinCommand);
        _lock = Item("Lock Session…", tab => _ = _host.LockSessionAsync(tab));
        _clone = CommandItem("Clone Session", vm => vm.CloneTabCommand);
        _clone.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.CloneTab);
        _split = CommandItem("Split Right", vm => vm.SplitRightCommand);
        _split.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.SplitRight);
        _splitDown = CommandItem("Split Down", vm => vm.SplitDownCommand);
        _splitDown.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.SplitDown);
        _zoomTab = CommandItem("Zoom Tab", vm => vm.ToggleZoomCommand);
        _zoomTab.KeyboardAcceleratorTextOverride = AppShortcuts.Label(ShortcutIds.ZoomTab);
        _options = Item("Session Options…", tab => _ = _host.OpenSessionOptionsAsync(tab));
        _highlight = new MenuFlyoutSubItem { Text = "Highlighting" };
        _agent = new MenuFlyoutSubItem { Text = "Agent" };

        var menu = new MenuFlyout();
        menu.Items.Add(_rename);
        menu.Items.Add(_resetName);
        menu.Items.Add(_reconnect);
        menu.Items.Add(_disconnect);
        menu.Items.Add(_sendBreak);
        menu.Items.Add(_endRemote);
        menu.Items.Add(_manageRemote);
        menu.Items.Add(_tunnels);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_close);
        menu.Items.Add(_closeDisconnected);
        menu.Items.Add(_closeOthers);
        menu.Items.Add(_closeRight);
        menu.Items.Add(_closeGroup);
        menu.Items.Add(_closeAll);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_pin);
        menu.Items.Add(_lock);
        menu.Items.Add(_clone);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_split);
        menu.Items.Add(_splitDown);
        menu.Items.Add(_zoomTab);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_filePane);
        menu.Items.Add(_filePaneCwd);
        menu.Items.Add(_workingFolder);
        menu.Items.Add(_recordingsLocation);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_highlight);
        menu.Items.Add(_agent);
        menu.Items.Add(_options);
        return menu;
    }

    private static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void ConfigureMenuFor(TabViewModel tab)
    {
        var caps = tab.Capabilities;
        var isAppPage = tab.IsAppPage;
        var viewModel = _host.ViewModel;
        // Enabled exactly when the Session menu, palette and shortcut would run it for this tab.
        foreach (var (item, command) in _commandItems)
            item.IsEnabled = command(viewModel).CanExecute(tab);
        _rename.IsEnabled = !isAppPage;
        _resetName.IsEnabled = !isAppPage && tab.TitleOverride is not null;
        // Local tabs use process verbs (Stop/Restart); remote-only actions disappear entirely.
        _reconnect.Text = caps.StartAgainVerb;
        _disconnect.Text = caps.StopVerb;
        _sendBreak.Visibility = VisibleIf(MainViewModel.ShowsSendBreak(tab));
        _endRemote.Visibility = VisibleIf(MainViewModel.ShowsEndRemoteSession(tab));
        _manageRemote.Visibility = VisibleIf(MainViewModel.ShowsManageRemoteSessions(tab));
        _tunnels.Visibility = VisibleIf(MainViewModel.ShowsManageTunnels(tab));
        // Bulk closes skip pinned tabs, so they're only offered when an unpinned tab qualifies.
        _closeDisconnected.IsEnabled = Group.Tabs.Any(t => t.IsStopped && !t.IsPinned);
        _closeOthers.IsEnabled = Group.Tabs.Any(t => t != tab && !t.IsPinned);
        _closeRight.IsEnabled = Group.Tabs.Skip(Group.Tabs.IndexOf(tab) + 1).Any(t => !t.IsPinned);
        _pin.Text = tab.IsPinned ? "Unpin Tab" : "Pin Tab";
        _lock.IsEnabled = !isAppPage && !tab.IsPlayback && !tab.IsLocked;
        _zoomTab.Text = viewModel.ZoomTabTitle;
        _zoomTab.Visibility = VisibleIf(_zoomTab.IsEnabled);
        _filePane.Visibility = VisibleIf(MainViewModel.ShowsFilePane(tab));
        _filePane.Text = tab.View is Terminal.TerminalTabView { IsFilePaneOpen: true } ? "Hide File Pane" : "Show File Pane";
        var filePaneCwd = caps.FilePane;
        _filePaneCwd.Visibility = filePaneCwd ? Visibility.Visible : Visibility.Collapsed;
        _filePaneCwd.IsEnabled = TabStripActionState.CurrentFolderEnabled(tab);
        _workingFolder.Visibility = caps.LocalWorkingFolder && !tab.IsPlayback
            ? Visibility.Visible
            : Visibility.Collapsed;
        // Session Options is disabled when the saved session was deleted while connected.
        var sessionExists = viewModel.CanEditSessionOf(tab);
        _options.IsEnabled = sessionExists;
        ConfigureHighlightMenu(tab, sessionExists);
        ConfigureAgentMenu(tab, sessionExists);
    }

    /// <summary>
    /// Rebuilds the Agent submenu: what resesh thinks is running here, an explicit
    /// override (or "auto"), and the adapter snippets. A manual choice is exactly that —
    /// detection never overwrites it, and it never touches the session icon.
    /// </summary>
    private void ConfigureAgentMenu(TabViewModel tab, bool sessionExists)
    {
        _agent.Items.Clear();
        var view = tab.View as Terminal.TerminalTabView;
        var chosen = view?.AgentOverride; // null = auto-detect

        ToggleMenuFlyoutItem Choice(string text, string? key)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = text,
                IsChecked = string.Equals(chosen, key, StringComparison.OrdinalIgnoreCase),
            };
            item.Click += (_, _) => _host.SetTabAgent(tab, key);
            return item;
        }

        var detected = tab.Agent.IsAgent ? tab.Agent.Name : "none detected";
        _agent.Items.Add(new MenuFlyoutItem { Text = $"Running: {detected}", IsEnabled = false });
        _agent.Items.Add(new MenuFlyoutSeparator());
        _agent.Items.Add(Choice("Auto-detect", null));
        foreach (var identity in Resesh.Core.Agents.AgentIdentities.All.Where(a => a.IsAgent))
            _agent.Items.Add(Choice(identity.Name, identity.Key));
        _agent.Items.Add(Choice("No agent icon", Resesh.Core.Agents.AgentIdentities.None));
        _agent.Items.Add(new MenuFlyoutSeparator());

        var saveDefault = new MenuFlyoutItem
        {
            Text = "Save as Session Default",
            IsEnabled = sessionExists && view is not null,
        };
        saveDefault.Click += (_, _) => _host.SaveTabAgentAsSessionDefault(tab);
        _agent.Items.Add(saveDefault);

        var adapters = new MenuFlyoutItem { Text = "Adapter Snippets…" };
        adapters.Click += (_, _) => _ = _host.ShowAgentAdaptersAsync();
        _agent.Items.Add(adapters);
    }

    /// <summary>Rebuilds the per-session Highlighting submenu: one checkable item per rule
    /// (checked = effective for this session), plus a reset. Toggles are stored on the
    /// session as enable/disable deltas against the global state — never copies.</summary>
    private void ConfigureHighlightMenu(TabViewModel tab, bool sessionExists)
    {
        _highlight.Items.Clear();
        _highlight.IsEnabled = sessionExists; // deltas persist on the saved session
        if (!sessionExists)
            return;

        var overrides = tab.Session.Overrides;
        foreach (var rule in App.Highlights.AllRules)
        {
            var effective = overrides?.DisabledRules?.Contains(rule.Id) == true
                ? false
                : overrides?.EnabledRules?.Contains(rule.Id) == true || rule.Enabled;
            var item = new ToggleMenuFlyoutItem { Text = rule.Name, IsChecked = effective };
            var captured = rule;
            item.Click += (_, _) =>
            {
                if (_menuTab is { } menuTab)
                    ToggleHighlightRule(menuTab, captured, item.IsChecked);
            };
            _highlight.Items.Add(item);
        }

        _highlight.Items.Add(new MenuFlyoutSeparator());
        var reset = new MenuFlyoutItem
        {
            Text = "Reset to Global Defaults",
            IsEnabled = (overrides?.EnabledRules?.Count ?? 0) > 0 || (overrides?.DisabledRules?.Count ?? 0) > 0,
        };
        reset.Click += (_, _) =>
        {
            if (_menuTab is not { } menuTab)
                return;
            var current = menuTab.Session.Overrides;
            if (current is null)
                return;
            var cleared = current with { EnabledRules = null, DisabledRules = null };
            _host.ViewModel.UpdateSession(
                menuTab.Session with { Overrides = cleared.IsEmpty ? null : cleared }, null);
        };
        _highlight.Items.Add(reset);
    }

    private void ToggleHighlightRule(TabViewModel tab, HighlightRule rule, bool nowEnabled)
    {
        var session = tab.Session;
        var current = session.Overrides ?? new TerminalOverrides();
        var enabled = new HashSet<string>(current.EnabledRules ?? [], StringComparer.Ordinal);
        var disabled = new HashSet<string>(current.DisabledRules ?? [], StringComparer.Ordinal);
        enabled.Remove(rule.Id);
        disabled.Remove(rule.Id);
        // rule.Enabled is the effective global state; only deviations are stored.
        if (nowEnabled != rule.Enabled)
            (nowEnabled ? enabled : disabled).Add(rule.Id);

        var overrides = current with
        {
            EnabledRules = enabled.Count > 0 ? enabled.OrderBy(s => s, StringComparer.Ordinal).ToList() : null,
            DisabledRules = disabled.Count > 0 ? disabled.OrderBy(s => s, StringComparer.Ordinal).ToList() : null,
        };
        _host.ViewModel.UpdateSession(
            session with { Overrides = overrides.IsEmpty ? null : overrides }, null);
    }

    private async Task RenameTabAsync(TabViewModel tab)
    {
        var title = await Dialogs.TextPromptDialog.PromptAsync(XamlRoot, "Rename Tab", "Tab title", tab.Header, "Rename");
        MainViewModel.RenameTab(tab, title);
    }

    // ---- drag between groups ----

    public void SetContentDropTargetVisible(bool visible)
    {
        ContentDropSurface.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            StopDragScroll();
            ContentDropOverlay.Visibility = Visibility.Collapsed;
            TabTransferOverlay.Visibility = Visibility.Collapsed;
            if (_drag is { } drag && drag.StripTarget == this)
                drag.StripTarget = null;
        }
    }

    private void Tabs_TabDragStarting(TabView sender, TabViewTabDragStartingEventArgs args)
    {
        // Pinned tabs stay put at the front of their group.
        if (args.Item is not TabViewModel { IsPinned: false } tab)
        {
            args.Cancel = true;
            return;
        }
        if (_previewTab != tab || _dragItems.Count != Group.Tabs.Count || _dragItems.Count == 0)
        {
            args.Cancel = true;
            ResetTabDragPreview();
            return;
        }
        // A drag that never ended (its completion lost) must not leak into this one.
        if (_drag is not null)
            EndTabDrag();
        _drag = new TabDragSession(tab, this) { TearOffGrab = TearOffGrab() };
        _drag.DesktopTarget = ShowDesktopDropTarget(_drag);
        if (_tabDragPreview.Source is not null)
            ShowTabDragPreview();
        args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        _host.SetTabContentDropTargetsVisible(true);
    }

    private void Tabs_TabStripDragOver(object sender, DragEventArgs e)
    {
        UpdateDragScroll(e);
        UpdateTabDragPreview(sender, e);
        UpdateTabStripDropIndicator(e);
        if (CurrentDrag is not null)
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
    }

    private void Tabs_TabStripDrop(object sender, DragEventArgs e) => DropOnTabStrip(e);

    private void TabStripHost_DragOver(object sender, DragEventArgs e)
    {
        UpdateDragScroll(e);
        UpdateTabDragPreview(sender, e);
        UpdateTabStripDropIndicator(e);
        if (CurrentDrag is not null)
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
    }

    private void TabStripHost_Drop(object sender, DragEventArgs e) => DropOnTabStrip(e);

    private void DropOnTabStrip(DragEventArgs e)
    {
        if (CurrentDrag is not { } drag)
            return;

        if (drag.Source == this)
        {
            ReorderDraggedTab(drag.Tab, e);
            return;
        }

        MoveDraggedTabIntoGroup(drag, e.GetPosition(Tabs).X);
        EndTabDrag();
    }

    private void ReorderDraggedTab(TabViewModel tab, DragEventArgs e)
    {
        UpdateTabDragPreview(this, e);
        var target = _dragTargetIndex;
        var source = Group.Tabs.IndexOf(tab);
        EndTabDrag();
        if (source >= 0 && target >= 0 && target < Group.Tabs.Count && source != target)
            Group.Tabs.Move(source, target);
        Group.SelectedTab = tab;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        e.Handled = true;
        QueueFullTabWidthRefresh();
    }

    private static void HideTabStripDropIndicator()
    {
        if (_drag is not { } drag)
            return;
        if (drag.StripTarget is { } target)
            target.TabTransferOverlay.Visibility = Visibility.Collapsed;
        drag.StripTarget = null;
    }

    private void UpdateTabStripDropIndicator(DragEventArgs e)
    {
        if (CurrentDrag is not { } drag || drag.Source == this)
        {
            HideTabStripDropIndicator();
            return;
        }
        if (drag.StripTarget != this)
            HideTabStripDropIndicator();
        drag.StripTarget = this;
        PositionTabStripDropIndicator(e.GetPosition(TabStripHost).X);
        TabTransferOverlay.Visibility = Visibility.Visible;
    }

    private void PositionTabStripDropIndicator(double pointerX)
    {
        var tabOrigin = Tabs.TransformToVisual(TabStripHost).TransformPoint(new Windows.Foundation.Point()).X;
        var insertion = GetTabInsertionPoint(pointerX - tabOrigin);
        var viewport = TabViewportBounds();
        TabTransferIndicatorPosition.X = Math.Clamp(insertion.X + tabOrigin - 1.5,
            viewport.Left, Math.Max(viewport.Left, viewport.Right - 3));
    }

    private void TabStripHost_DragLeave(object sender, DragEventArgs e)
    {
        var point = e.GetPosition(TabStripHost);
        // Moving between child headers is still a hover over this strip.
        if (point.X < 0 || point.X >= TabStripHost.ActualWidth
            || point.Y < 0 || point.Y >= TabStripHost.ActualHeight)
        {
            StopDragScroll();
            if (_drag?.StripTarget == this)
                HideTabStripDropIndicator();
        }
    }

    private (int Index, double X) GetTabInsertionPoint(double pointerX)
    {
        // Insert at the position the tab was dropped. The surrounding TabStripHost also
        // receives drops over the unused portion of the strip, where WinUI's TabStripDrop
        // is not raised; in that case the loop naturally appends the tab.
        var index = Group.Tabs.Count;
        for (var i = 0; i < Group.Tabs.Count; i++)
        {
            if (Tabs.ContainerFromIndex(i) is TabViewItem item)
            {
                var bounds = item.TransformToVisual(Tabs).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, item.ActualWidth, item.ActualHeight));
                if (pointerX < bounds.X + bounds.Width / 2)
                {
                    index = i;
                    break;
                }
            }
        }

        index = Math.Max(index, Group.Tabs.Count(t => t.IsPinned));
        var x = 0.0;
        if (index < Group.Tabs.Count && Tabs.ContainerFromIndex(index) is TabViewItem next)
            x = next.TransformToVisual(Tabs).TransformPoint(new Windows.Foundation.Point()).X;
        else if (Group.Tabs.Count > 0 && Tabs.ContainerFromIndex(Group.Tabs.Count - 1) is TabViewItem last)
            x = last.TransformToVisual(Tabs).TransformPoint(new Windows.Foundation.Point(last.ActualWidth, 0)).X;
        return (index, x);
    }

    private void MoveDraggedTabIntoGroup(TabDragSession drag, double pointerX)
    {
        // The marker and the transfer use the same insertion calculation.
        var insertion = GetTabInsertionPoint(pointerX);
        // The target host owns the transfer because each window has its own view model
        // and terminal visual tree.
        _host.TransferTabToGroup(
            drag.Tab,
            drag.Source._host,
            Group,
            insertion.Index);
    }

    private void ContentDropSurface_DragOver(object sender, DragEventArgs e)
    {
        _drag?.ScrollTarget?.StopDragScroll();
        HideTabStripDropIndicator();
        UpdateTabDragPreview(sender, e);
        if (CurrentDrag is not { } drag)
            return;

        var sourceGroup = drag.Source.Group;
        // Splitting a group's only tab around itself would collapse the source and produce
        // no visible change. A lone tab can still be moved to split another group.
        if (ReferenceEquals(sourceGroup, Group) && sourceGroup.Tabs.Count <= 1)
            return;

        var position = e.GetPosition(ContentDropSurface);
        _dropDirection = SplitDropTarget.Resolve(
            position.X, position.Y, ContentDropSurface.ActualWidth, ContentDropSurface.ActualHeight);
        PositionDropOverlay(_dropDirection);

        ContentDropOverlay.Visibility = Visibility.Visible;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
    }

    private void PositionDropOverlay(SplitDirection direction)
    {
        ContentDropOverlay.Width = double.NaN;
        ContentDropOverlay.Height = double.NaN;
        ContentDropOverlay.HorizontalAlignment = HorizontalAlignment.Stretch;
        ContentDropOverlay.VerticalAlignment = VerticalAlignment.Stretch;

        switch (direction)
        {
            case SplitDirection.Left:
                ContentDropOverlay.Width = ContentDropSurface.ActualWidth / 2;
                ContentDropOverlay.HorizontalAlignment = HorizontalAlignment.Left;
                break;
            case SplitDirection.Right:
                ContentDropOverlay.Width = ContentDropSurface.ActualWidth / 2;
                ContentDropOverlay.HorizontalAlignment = HorizontalAlignment.Right;
                break;
            case SplitDirection.Up:
                ContentDropOverlay.Height = ContentDropSurface.ActualHeight / 2;
                ContentDropOverlay.VerticalAlignment = VerticalAlignment.Top;
                break;
            case SplitDirection.Down:
                ContentDropOverlay.Height = ContentDropSurface.ActualHeight / 2;
                ContentDropOverlay.VerticalAlignment = VerticalAlignment.Bottom;
                break;
        }
    }

    private void ContentDropSurface_DragLeave(object sender, DragEventArgs e) =>
        ContentDropOverlay.Visibility = Visibility.Collapsed;

    private void ContentDropSurface_Drop(object sender, DragEventArgs e)
    {
        if (CurrentDrag is not { } drag)
            return;

        var tab = drag.Tab;
        var sourceGroup = drag.Source.Group;
        if (ReferenceEquals(sourceGroup, Group) && sourceGroup.Tabs.Count <= 1)
            return;

        var direction = _dropDirection;
        var sourceHost = drag.Source._host;
        if (!ReferenceEquals(sourceHost, _host))
            _host.TransferTabToGroup(tab, sourceHost, Group, Group.Tabs.Count);
        EndTabDrag();
        _host.SplitTab(tab, Group, direction);
    }

    private void Tabs_TabDragCompleted(TabView sender, TabViewTabDragCompletedEventArgs args)
    {
        ResetTabDragPreview();
        if (_drag is not { } drag || drag.Source != this)
            return;
        // WinUI can raise completion on the source before TabStripDrop reaches another
        // TabView, so ending the session here would drop that tab on the floor. Keep the
        // handoff alive through the current dispatcher turn; a drop queued behind this
        // ends it first, otherwise (a cancelled drag, a drop outside every target) this
        // does. See DECISIONS.md, "Tab drags are one session with a deferred end".
        drag.Phase = TabDragPhase.Completing;
        DispatcherQueue.TryPost(() =>
        {
            if (ReferenceEquals(_drag, drag))
                EndTabDrag();
        });
    }

    /// <summary>Where the pointer would hold the dragged tab as the first, unscrolled tab of
    /// a pane, from the pane's corner: where it lands in a window torn off for it.</summary>
    private Windows.Foundation.Point TearOffGrab()
    {
        var first = (Tabs.ContainerFromIndex(0) as UIElement ?? Tabs)
            .TransformToVisual(this).TransformPoint(default);
        return new(first.X + (_tabScrollViewer?.HorizontalOffset ?? 0) + _tabDragPointerOffset,
            first.Y + _tabDragPreview.Height / 2);
    }
}
