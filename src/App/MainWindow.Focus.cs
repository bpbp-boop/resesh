using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Resesh.App.Terminal;
using Resesh.App.ViewModels;

namespace Resesh.App;

// Single window-level coordinator for keyboard focus on terminal tabs.
public sealed partial class MainWindow
{
    private TerminalFocusCoordinator _terminalFocus = null!;
    private readonly HashSet<Popup> _observedFocusPopups = [];
    private bool _treePointerDown;

    private void InitializeTerminalFocus()
    {
        _terminalFocus = new TerminalFocusCoordinator(
            isEligible: IsTabEligibleForTerminalFocus,
            hasBlockingPopup: HasOpenBlockingPopup,
            isTerminalFocused: IsTabTerminalFocused,
            tryFocus: TryFocusTabTerminal);

        SessionTree.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(SessionTree_PointerPressed),
            handledEventsToo: true);

        var pointerEnd = new PointerEventHandler((_, _) => OnPointerReleasedForFocus());
        Root.AddHandler(UIElement.PointerReleasedEvent, pointerEnd, handledEventsToo: true);
        Root.AddHandler(UIElement.PointerCanceledEvent, pointerEnd, handledEventsToo: true);
    }

    private void SessionTree_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(SessionTree).Properties.IsLeftButtonPressed)
            _treePointerDown = true;
    }

    private void OnPointerReleasedForFocus()
    {
        _treePointerDown = false;
        if (!_windowClosed && _terminalFocus.OnPointerReleased() is { } generation)
            ScheduleTerminalFocusSettle(generation);
    }

    /// <summary>Moves keyboard focus to the tab's terminal through the single coordinator.
    /// Waits for the terminal's text input to load, for closing menus/dropdowns/dialogs, and
    /// for a double-click's pointer release so focus is neither dropped nor stolen back.</summary>
    public void FocusTabContent(TabViewModel tab, bool userInitiated = false) =>
        FocusTabContent(tab, userInitiated, waitForPointerRelease: false);

    private void FocusTabContent(TabViewModel tab, bool userInitiated, bool waitForPointerRelease)
    {
        if (_windowClosed)
            return;
        var action = _terminalFocus.Request(tab, userInitiated, waitForPointerRelease);
        Trace($"Focus.Request '{tab.Header}' user={userInitiated} ptr={waitForPointerRelease} -> {action.Outcome} settle={action.ScheduleSettle} popups={action.ObservePopups}");
        ApplyTerminalFocusAction(action);
    }

    private void OnTerminalFocusReady(TabViewModel tab)
    {
        if (_windowClosed)
            return;
        var action = _terminalFocus.OnTerminalReady(tab);
        if (action.Outcome != TerminalFocusOutcome.Dropped)
            Trace($"Focus.Ready '{tab.Header}' -> {action.Outcome} settle={action.ScheduleSettle} popups={action.ObservePopups}");
        ApplyTerminalFocusAction(action);
    }

    private void OnTabConnected(TabViewModel tab)
    {
        if (_windowClosed)
            return;
        var action = _terminalFocus.OnTabConnected(tab);
        Trace($"Focus.Connected '{tab.Header}' -> {action.Outcome} settle={action.ScheduleSettle} popups={action.ObservePopups}");
        ApplyTerminalFocusAction(action);
    }

    private void CancelTerminalFocus() => _terminalFocus.Cancel();

    private void ApplyTerminalFocusAction(TerminalFocusAction action)
    {
        if (action.ObservePopups)
            ObserveOpenBlockingPopups();
        if (action.ScheduleSettle)
            ScheduleTerminalFocusSettle(action.Generation);
    }

    private void ScheduleTerminalFocusSettle(int generation)
    {
        DispatcherQueue.TryPost(DispatcherQueuePriority.Low, () =>
        {
            if (_windowClosed)
                return;
            var action = _terminalFocus.OnSettle(generation);
            if (action.Outcome != TerminalFocusOutcome.Dropped)
                Trace($"Focus.Settle gen={generation} -> {action.Outcome} popups={action.ObservePopups}");
            ApplyTerminalFocusAction(action);
        });
    }

    private bool IsTabEligibleForTerminalFocus(TabViewModel tab, bool userInitiated)
    {
        if (_windowClosed || CommandPalette.IsOpen || HistoryOverlay.IsOpen)
            return false;
        if (ViewModel.TryGroupOf(tab) is not { } group
            || ViewModel.IsBackgroundGroup(group)
            || !ReferenceEquals(group, ViewModel.FocusedGroup)
            || !ReferenceEquals(group.SelectedTab, tab))
            return false;
        if (tab.View is not TerminalTabView view || tab.IsLocked || view.IsRewinding)
            return false;
        if (!userInitiated && (IsTypingInSearch || view.HasInternalChromeFocus))
            return false;
        return true;
    }

    private static bool IsTabTerminalFocused(TabViewModel tab) =>
        tab.View is TerminalTabView view && view.IsTerminalFocused;

    private static bool TryFocusTabTerminal(TabViewModel tab) =>
        tab.View is TerminalTabView view && view.TryFocusTerminal();

    private bool HasOpenBlockingPopup()
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (IsBlockingPopup(popup))
                return true;
        }
        return false;
    }

    private void ObserveOpenBlockingPopups()
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (!IsBlockingPopup(popup) || !_observedFocusPopups.Add(popup))
                continue;
            EventHandler<object>? closed = null;
            closed = (_, _) =>
            {
                popup.Closed -= closed;
                _observedFocusPopups.Remove(popup);
                if (!_windowClosed && _terminalFocus.OnPopupClosed() is { } generation)
                    ScheduleTerminalFocusSettle(generation);
            };
            popup.Closed += closed;
        }
    }

    /// <summary>Interactive popups (MenuFlyout, AutoSuggestBox dropdown, ContentDialog) own or
    /// restore focus when they close; non-interactive popups (ToolTip, WorkspaceHoverCard) do not.</summary>
    private bool IsBlockingPopup(Popup popup)
    {
        if (!popup.IsOpen || !popup.IsHitTestVisible || ReferenceEquals(popup, WorkspaceHoverCard))
            return false;
        if (popup.Child is null or ToolTip)
            return false;
        if (popup.Child is UIElement child && !child.IsHitTestVisible)
            return false;
        return true;
    }

    private bool IsFocusInsideAny(params DependencyObject[] ancestors)
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return false;
        for (var element = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
            element is not null;
            element = VisualTreeHelper.GetParent(element))
        {
            foreach (var ancestor in ancestors)
            {
                if (ReferenceEquals(element, ancestor))
                    return true;
            }
        }
        return false;
    }
}
