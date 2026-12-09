namespace Resesh.App.ViewModels;

/// <summary>Result of attempting to place keyboard focus into a tab's terminal.</summary>
public enum TerminalFocusOutcome
{
    /// <summary>The target terminal now holds keyboard focus.</summary>
    Focused,

    /// <summary>Focus cannot land right now (the terminal has not loaded yet, is hidden, or
    /// an interactive menu/dropdown/dialog popup is open); the intent stays armed until ready.</summary>
    Deferred,

    /// <summary>The request no longer applies (superseded, tab closed/unselected/unfocused,
    /// or held elsewhere for a passive request) and was cleared.</summary>
    Dropped,
}

/// <summary>Action the host window should take after a coordinator transition.</summary>
public readonly record struct TerminalFocusAction(
    int Generation,
    TerminalFocusOutcome Outcome,
    bool ScheduleSettle,
    bool ObservePopups);

/// <summary>
/// Single coordinator for keyboard focus on a window's terminals.
///
/// Focus requests arrive before a newly added terminal's text input is loaded, while a launching
/// menu or AutoSuggestBox popup is still closing, or while a double-click's pointer button is
/// still held down. Rather than firing one-shot focus calls that silently fail or get overwritten
/// when the launching control settles, this tracks one active focus intent by generation:
///
/// - User-initiated requests (opening a session, clicking a tab, switching/splitting/closing)
///   override search/filter focus and wait for readiness, closing popups, and pointer release.
/// - Passive requests (an async connection finishing, background restore) never steal focus
///   from another tab, another pane, an overlay, a search box, or the tab's own find/file UI.
/// - Any newer focus intent or explicit user focus move elsewhere bumps the generation and
///   cancels the previous request, so a late load or popup close never steals focus back.
/// </summary>
public sealed class TerminalFocusCoordinator(
    Func<TabViewModel, bool, bool> isEligible,
    Func<bool> hasBlockingPopup,
    Func<TabViewModel, bool> isTerminalFocused,
    Func<TabViewModel, bool> tryFocus)
{
    private TabViewModel? _pendingTab;
    private bool _pendingUserInitiated;
    private bool _awaitingPointerRelease;
    private bool _settleScheduled;
    private int _generation;
    private int _cancellationCount;

    public TabViewModel? PendingTab => _pendingTab;
    public bool PendingUserInitiated => _pendingUserInitiated;
    public bool AwaitingPointerRelease => _awaitingPointerRelease;
    public int Generation => _generation;
    /// <summary>Counts explicit cancellations (<see cref="Cancel"/>), independent of new
    /// requests, so queued callbacks can tell whether focus was explicitly moved elsewhere.</summary>
    public int CancellationCount => _cancellationCount;

    /// <summary>Requests keyboard focus for <paramref name="tab"/>.</summary>
    public TerminalFocusAction Request(
        TabViewModel tab,
        bool userInitiated,
        bool waitForPointerRelease = false)
    {
        // A passive, ineligible request for another tab (e.g. background selection or connect)
        // must never clobber a different tab's pending focus intent.
        if (!userInitiated && _pendingTab is not null && !ReferenceEquals(_pendingTab, tab)
            && !isEligible(tab, false))
            return new(_generation, TerminalFocusOutcome.Dropped, ScheduleSettle: false, ObservePopups: false);

        // A redundant request for the same pending tab must not lose an active user-initiated
        // or pointer-release hold (for example, FocusGroup's low-priority re-assert landing
        // while a double-click's button is still down).
        var preserveUserInitiated = userInitiated
            || (ReferenceEquals(_pendingTab, tab) && _pendingUserInitiated);
        var preservePointerRelease = waitForPointerRelease
            || (ReferenceEquals(_pendingTab, tab) && _awaitingPointerRelease);

        var generation = ++_generation;
        _pendingTab = tab;
        _pendingUserInitiated = preserveUserInitiated;
        _awaitingPointerRelease = preservePointerRelease;
        _settleScheduled = false;

        return ApplyCore(generation, fromSettle: false);
    }

    /// <summary>
    /// A tab's backend finished connecting. Preserves an already-armed user-initiated request
    /// for the same tab instead of downgrading it to passive; otherwise requests passive focus
    /// only when the terminal does not already hold focus.
    /// </summary>
    public TerminalFocusAction OnTabConnected(TabViewModel tab)
    {
        if (ReferenceEquals(_pendingTab, tab))
            return ApplyCore(_generation, fromSettle: false);
        if (_pendingTab is not null)
            return new(_generation, TerminalFocusOutcome.Dropped, ScheduleSettle: false, ObservePopups: false);
        if (isTerminalFocused(tab))
            return new(_generation, TerminalFocusOutcome.Focused, ScheduleSettle: false, ObservePopups: false);
        return Request(tab, userInitiated: false);
    }

    /// <summary>
    /// Called when <paramref name="tab"/>'s terminal input enters the loaded, visible tree.
    /// Does nothing unless this tab is the current pending target.
    /// </summary>
    public TerminalFocusAction OnTerminalReady(TabViewModel tab)
    {
        if (!ReferenceEquals(_pendingTab, tab))
            return new(_generation, TerminalFocusOutcome.Dropped, ScheduleSettle: false, ObservePopups: false);
        return ApplyCore(_generation, fromSettle: false);
    }

    /// <summary>Runs the queued low-priority settle check for <paramref name="generation"/>.</summary>
    public TerminalFocusAction OnSettle(int generation)
    {
        if (generation != _generation || _pendingTab is null)
            return new(_generation, TerminalFocusOutcome.Dropped, ScheduleSettle: false, ObservePopups: false);
        _settleScheduled = false;
        return ApplyCore(generation, fromSettle: true);
    }

    /// <summary>
    /// An interactive popup (menu flyout, suggest dropdown, dialog) closed. Returns the
    /// generation to settle on low priority once the popup's own focus restoration finishes,
    /// or null when no focus intent is pending.
    /// </summary>
    public int? OnPopupClosed()
    {
        if (_pendingTab is null || _settleScheduled)
            return null;
        _settleScheduled = true;
        return _generation;
    }

    /// <summary>
    /// The pointer button that triggered a double-click open was released. Returns the
    /// generation to settle on low priority, or null when nothing was waiting on release.
    /// </summary>
    public int? OnPointerReleased()
    {
        if (!_awaitingPointerRelease || _pendingTab is null)
            return null;
        _awaitingPointerRelease = false;
        if (_settleScheduled)
            return null;
        _settleScheduled = true;
        return _generation;
    }

    /// <summary>Cancels any pending focus intent (e.g. the user explicitly focused search,
    /// quick connect, or an overlay).</summary>
    public void Cancel()
    {
        _cancellationCount++;
        _generation++;
        Clear();
    }

    /// <summary>Cancels any pending intent targeting <paramref name="tab"/> (closed or detached).</summary>
    public void CancelFor(TabViewModel tab)
    {
        if (ReferenceEquals(_pendingTab, tab))
            Cancel();
    }

    private TerminalFocusAction ApplyCore(int generation, bool fromSettle)
    {
        if (generation != _generation || _pendingTab is not { } tab)
            return new(_generation, TerminalFocusOutcome.Dropped, ScheduleSettle: false, ObservePopups: false);

        if (!isEligible(tab, _pendingUserInitiated))
        {
            Clear();
            return new(generation, TerminalFocusOutcome.Dropped, ScheduleSettle: false, ObservePopups: false);
        }

        if (hasBlockingPopup())
            return new(generation, TerminalFocusOutcome.Deferred, ScheduleSettle: false, ObservePopups: true);

        var focused = isTerminalFocused(tab) || tryFocus(tab);
        if (!focused)
        {
            // Not loaded or not visible yet: stay pending for OnTerminalReady. On the initial
            // call, also schedule one low-priority settle pass in case layout completes in this
            // frame without raising another Loaded event.
            var scheduleSettle = !fromSettle && !_settleScheduled;
            if (scheduleSettle)
                _settleScheduled = true;
            return new(generation, TerminalFocusOutcome.Deferred, ScheduleSettle: scheduleSettle, ObservePopups: false);
        }

        if (fromSettle)
        {
            if (!_awaitingPointerRelease)
                Clear();
            return new(generation, TerminalFocusOutcome.Focused, ScheduleSettle: false, ObservePopups: false);
        }

        // Keep armed for one low-priority settle pass on user-initiated or pointer-held requests
        // so synchronous post-event focus restoration (AutoSuggestBox, MenuFlyout, ListViewItem,
        // TabViewItem) cannot steal focus back after this handler returns.
        if (_pendingUserInitiated || _awaitingPointerRelease)
        {
            var scheduleSettle = !_settleScheduled;
            if (scheduleSettle)
                _settleScheduled = true;
            return new(generation, TerminalFocusOutcome.Focused, ScheduleSettle: scheduleSettle, ObservePopups: false);
        }

        Clear();
        return new(generation, TerminalFocusOutcome.Focused, ScheduleSettle: false, ObservePopups: false);
    }

    private void Clear()
    {
        _pendingTab = null;
        _pendingUserInitiated = false;
        _awaitingPointerRelease = false;
        _settleScheduled = false;
    }
}
