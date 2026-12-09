using Resesh.App.ViewModels;
using Resesh.Core.Models;

namespace Resesh.AppLogic.Tests;

public sealed class TerminalFocusCoordinatorTests
{
    private static TabViewModel MakeTab(string name = "cmd") =>
        new(new Session { Name = name, Kind = SessionKind.Local }, new ViewModelEnvironment
        {
            CurrentTheme = () => "dark",
            ResolveTheme = theme => theme,
            ShowAgentIcons = () => true,
            IsSessionVisible = _ => true,
            ApplySessionSettings = _ => { },
            ReportError = _ => { },
        });

    [Fact]
    public void RequestBeforeLoad_DefersUntilTerminalReady_ThenFocusesAndSettles()
    {
        var tab = MakeTab();
        var loaded = false;
        var focused = false;
        var attempts = 0;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                attempts++;
                if (!loaded)
                    return false;
                focused = true;
                return true;
            });

        // Request while unloaded: tries once, stays pending.
        var initial = coordinator.Request(tab, userInitiated: true);
        Assert.Equal(TerminalFocusOutcome.Deferred, initial.Outcome);
        Assert.True(initial.ScheduleSettle);
        Assert.Same(tab, coordinator.PendingTab);
        Assert.Equal(1, attempts);

        // Settle runs before Loaded: still unloaded, stays pending without spinning.
        var earlySettle = coordinator.OnSettle(initial.Generation);
        Assert.Equal(TerminalFocusOutcome.Deferred, earlySettle.Outcome);
        Assert.False(earlySettle.ScheduleSettle);
        Assert.Same(tab, coordinator.PendingTab);

        // Terminal finishes loading -> FocusReady fires -> focus succeeds immediately!
        loaded = true;
        var ready = coordinator.OnTerminalReady(tab);
        Assert.Equal(TerminalFocusOutcome.Focused, ready.Outcome);
        Assert.True(ready.ScheduleSettle);
        Assert.True(focused);

        // Low-priority settle verifies focus held and clears pending state.
        var finalSettle = coordinator.OnSettle(ready.Generation);
        Assert.Equal(TerminalFocusOutcome.Focused, finalSettle.Outcome);
        Assert.Null(coordinator.PendingTab);
    }

    [Fact]
    public void LaunchingControlStealsFocusBack_SettleRestoresFocusToTerminal()
    {
        var tab = MakeTab();
        var focused = false;
        var attempts = 0;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                attempts++;
                focused = true;
                return true;
            });

        var initial = coordinator.Request(tab, userInitiated: true);
        Assert.Equal(TerminalFocusOutcome.Focused, initial.Outcome);
        Assert.True(initial.ScheduleSettle);
        Assert.Equal(1, attempts);

        // AutoSuggestBox / ListViewItem / TabViewItem steals focus back right after handler returns.
        focused = false;

        var settle = coordinator.OnSettle(initial.Generation);
        Assert.Equal(TerminalFocusOutcome.Focused, settle.Outcome);
        Assert.True(focused);
        Assert.Equal(2, attempts);
        Assert.Null(coordinator.PendingTab);
    }

    [Fact]
    public void BlockingPopupOpen_DefersUntilPopupClosesAndSettles()
    {
        var tab = MakeTab();
        var popupOpen = true;
        var focused = false;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => popupOpen,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                focused = true;
                return true;
            });

        var initial = coordinator.Request(tab, userInitiated: true);
        Assert.Equal(TerminalFocusOutcome.Deferred, initial.Outcome);
        Assert.True(initial.ObservePopups);
        Assert.False(initial.ScheduleSettle);
        Assert.False(focused);

        // MenuFlyout / AutoSuggestBox dropdown closes and triggers settle.
        popupOpen = false;
        var settleGen = coordinator.OnPopupClosed();
        Assert.Equal(initial.Generation, settleGen);

        var settled = coordinator.OnSettle(settleGen!.Value);
        Assert.Equal(TerminalFocusOutcome.Focused, settled.Outcome);
        Assert.True(focused);
        Assert.Null(coordinator.PendingTab);
    }

    [Fact]
    public void DoubleClickPointerHeld_ReassertsFocusAfterPointerRelease()
    {
        var tab = MakeTab();
        var focused = false;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                focused = true;
                return true;
            });

        // DoubleTapped fires on 2nd PointerPressed while button is still held.
        var initial = coordinator.Request(tab, userInitiated: true, waitForPointerRelease: true);
        Assert.Equal(TerminalFocusOutcome.Focused, initial.Outcome);
        Assert.True(coordinator.AwaitingPointerRelease);

        // First settle runs while mouse button is still held -> stays armed for release.
        var midSettle = coordinator.OnSettle(initial.Generation);
        Assert.Equal(TerminalFocusOutcome.Focused, midSettle.Outcome);
        Assert.Same(tab, coordinator.PendingTab);
        Assert.True(coordinator.AwaitingPointerRelease);

        // User lifts finger -> TreeViewItem steals focus on PointerReleased.
        focused = false;
        var releaseGen = coordinator.OnPointerReleased();
        Assert.NotNull(releaseGen);
        Assert.False(coordinator.AwaitingPointerRelease);

        var afterRelease = coordinator.OnSettle(releaseGen!.Value);
        Assert.Equal(TerminalFocusOutcome.Focused, afterRelease.Outcome);
        Assert.True(focused);
        Assert.Null(coordinator.PendingTab);
    }

    [Fact]
    public void FastConnectWhileUserInitiatedPending_DoesNotDowngradeToPassive()
    {
        var tab = MakeTab();
        var filterHasFocus = true;
        var popupOpen = true;
        var focused = false;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, userInitiated) => userInitiated || !filterHasFocus,
            hasBlockingPopup: () => popupOpen,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                focused = true;
                return true;
            });

        // User clicked "Open" in context menu while FilterBox had focus; popup still closing.
        var initial = coordinator.Request(tab, userInitiated: true);
        Assert.Equal(TerminalFocusOutcome.Deferred, initial.Outcome);
        Assert.True(coordinator.PendingUserInitiated);

        // Fast cmd.exe finishes launching before the MenuFlyout finishes closing!
        var connected = coordinator.OnTabConnected(tab);
        Assert.Equal(TerminalFocusOutcome.Deferred, connected.Outcome);
        Assert.True(coordinator.PendingUserInitiated);

        // Popup finishes closing -> still userInitiated, so FilterBox does NOT block it!
        popupOpen = false;
        var gen = coordinator.OnPopupClosed();
        Assert.NotNull(gen);
        var settled = coordinator.OnSettle(gen!.Value);
        Assert.Equal(TerminalFocusOutcome.Focused, settled.Outcome);
        Assert.True(focused);
    }

    [Fact]
    public void RedundantPassiveRequestForSamePendingTab_PreservesUserInitiatedAndPointerRelease()
    {
        var tab = MakeTab();
        var focused = false;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, userInitiated) => userInitiated,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                focused = true;
                return true;
            });

        coordinator.Request(tab, userInitiated: true, waitForPointerRelease: true);

        // TabView.SelectionChanged arrives asynchronously with userInitiated: false.
        var redundant = coordinator.Request(tab, userInitiated: false);
        Assert.Equal(TerminalFocusOutcome.Focused, redundant.Outcome);
        Assert.True(coordinator.PendingUserInitiated);
        Assert.True(coordinator.AwaitingPointerRelease);
    }

    [Fact]
    public void BackgroundTabFinishingConnect_DoesNotStealFocusWhenIneligible()
    {
        var activeTab = MakeTab("active");
        var backgroundTab = MakeTab("ssh");
        var focusedTab = activeTab;
        var focusCalls = 0;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (tab, _) => ReferenceEquals(tab, activeTab),
            hasBlockingPopup: () => false,
            isTerminalFocused: tab => ReferenceEquals(tab, focusedTab),
            tryFocus: tab =>
            {
                focusCalls++;
                focusedTab = tab;
                return true;
            });

        var result = coordinator.OnTabConnected(backgroundTab);
        Assert.Equal(TerminalFocusOutcome.Dropped, result.Outcome);
        Assert.Equal(0, focusCalls);
        Assert.Same(activeTab, focusedTab);
    }

    [Fact]
    public void SlowConnectWhileUserTypesInSearch_DoesNotStealFocus()
    {
        var tab = MakeTab("ssh");
        var typingInSearch = false;
        var focused = false;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, userInitiated) => userInitiated || !typingInSearch,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                focused = true;
                return true;
            });

        // Tab opens and gets focus initially.
        var open = coordinator.Request(tab, userInitiated: true);
        coordinator.OnSettle(open.Generation);
        Assert.True(focused);

        // User moves focus to FilterBox / QuickConnect / CommandPalette while SSH connects.
        focused = false;
        typingInSearch = true;
        coordinator.Cancel();

        // SSH finishes connecting seconds later -> passive connect must leave search alone!
        var connected = coordinator.OnTabConnected(tab);
        Assert.Equal(TerminalFocusOutcome.Dropped, connected.Outcome);
        Assert.False(focused);
    }

    [Fact]
    public void ExplicitCancel_PreventsLateTerminalReadyFromStealingFocus()
    {
        var tab = MakeTab();
        var loaded = false;
        var focused = false;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => focused,
            tryFocus: _ =>
            {
                if (!loaded)
                    return false;
                focused = true;
                return true;
            });

        var initial = coordinator.Request(tab, userInitiated: true);
        Assert.Equal(TerminalFocusOutcome.Deferred, initial.Outcome);

        // User opens Command Palette / clicks FilterBox before tab finishes loading.
        coordinator.Cancel();

        loaded = true;
        var lateReady = coordinator.OnTerminalReady(tab);
        Assert.Equal(TerminalFocusOutcome.Dropped, lateReady.Outcome);
        Assert.False(focused);

        var staleSettle = coordinator.OnSettle(initial.Generation);
        Assert.Equal(TerminalFocusOutcome.Dropped, staleSettle.Outcome);
        Assert.False(focused);
    }

    [Fact]
    public void SupersedingTab_PreventsOlderTabFromTakingFocusOnReady()
    {
        var first = MakeTab("first");
        var second = MakeTab("second");
        var focusedTab = (TabViewModel?)null;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (tab, _) => ReferenceEquals(tab, second),
            hasBlockingPopup: () => false,
            isTerminalFocused: tab => ReferenceEquals(tab, focusedTab),
            tryFocus: tab =>
            {
                if (ReferenceEquals(tab, first))
                    return false;
                focusedTab = tab;
                return true;
            });

        coordinator.Request(first, userInitiated: true);
        var secondResult = coordinator.Request(second, userInitiated: true);
        Assert.Equal(TerminalFocusOutcome.Focused, secondResult.Outcome);
        Assert.Same(second, focusedTab);

        // First tab finishes loading later: ignored.
        var lateFirst = coordinator.OnTerminalReady(first);
        Assert.Equal(TerminalFocusOutcome.Dropped, lateFirst.Outcome);
        Assert.Same(second, focusedTab);
    }

    [Fact]
    public void BackgroundTabFinishingConnect_DoesNotClobberAnotherTabsPendingFocus()
    {
        var background = MakeTab("ssh");
        var opened = MakeTab("cmd");
        var loaded = false;
        var focusedTab = (TabViewModel?)null;

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (tab, _) => ReferenceEquals(tab, opened),
            hasBlockingPopup: () => false,
            isTerminalFocused: tab => ReferenceEquals(tab, focusedTab),
            tryFocus: tab =>
            {
                if (!loaded)
                    return false;
                focusedTab = tab;
                return true;
            });

        // User opens cmd; its text input has not loaded yet.
        var initial = coordinator.Request(opened, userInitiated: true, waitForPointerRelease: true);
        Assert.Equal(TerminalFocusOutcome.Deferred, initial.Outcome);

        // Background SSH tab finishes connecting while cmd is still waiting to load.
        var bgConnect = coordinator.OnTabConnected(background);
        Assert.Equal(TerminalFocusOutcome.Dropped, bgConnect.Outcome);
        Assert.Same(opened, coordinator.PendingTab);
        Assert.True(coordinator.PendingUserInitiated);
        Assert.True(coordinator.AwaitingPointerRelease);

        // cmd finishes loading and receives focus as expected.
        loaded = true;
        var ready = coordinator.OnTerminalReady(opened);
        Assert.Equal(TerminalFocusOutcome.Focused, ready.Outcome);
        Assert.Same(opened, focusedTab);
    }

    [Fact]
    public void PassiveIneligibleRequest_DoesNotClobberAnotherTabsPendingFocus()
    {
        var background = MakeTab("ssh");
        var opened = MakeTab("cmd");

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (tab, _) => ReferenceEquals(tab, opened),
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => false,
            tryFocus: _ => false);

        coordinator.Request(opened, userInitiated: true);
        var passive = coordinator.Request(background, userInitiated: false);
        Assert.Equal(TerminalFocusOutcome.Dropped, passive.Outcome);
        Assert.Same(opened, coordinator.PendingTab);
    }

    [Fact]
    public void CancellationCount_IncrementsOnCancelNotOnRequest()
    {
        var tab = MakeTab();
        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => false,
            isTerminalFocused: _ => false,
            tryFocus: _ => true);

        Assert.Equal(0, coordinator.CancellationCount);
        coordinator.Request(tab, userInitiated: true);
        Assert.Equal(0, coordinator.CancellationCount);
        coordinator.Cancel();
        Assert.Equal(1, coordinator.CancellationCount);
        coordinator.Request(tab, userInitiated: true);
        Assert.Equal(1, coordinator.CancellationCount);
    }

    [Fact]
    public void CancelForClosedTab_ClearsOnlyMatchingTab()
    {
        var first = MakeTab("first");
        var second = MakeTab("second");

        var coordinator = new TerminalFocusCoordinator(
            isEligible: (_, _) => true,
            hasBlockingPopup: () => true,
            isTerminalFocused: _ => false,
            tryFocus: _ => true);

        coordinator.Request(first, userInitiated: true);
        coordinator.CancelFor(second);
        Assert.Same(first, coordinator.PendingTab);

        coordinator.CancelFor(first);
        Assert.Null(coordinator.PendingTab);
    }
}
