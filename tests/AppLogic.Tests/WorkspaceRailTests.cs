using Resesh.App.ViewModels;
using Resesh.Core.Agents;
using Resesh.Core.Credentials;
using Resesh.Core.Models;
using Resesh.Core.Layout;
using Resesh.Core.Storage;

namespace Resesh.AppLogic.Tests;

public sealed class WorkspaceRailTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("resesh-rail-tests-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private static readonly ViewModelEnvironment Environment = new()
    {
        CurrentTheme = () => "dark",
        ResolveTheme = theme => theme,
        ShowAgentIcons = () => true,
        IsSessionVisible = _ => true,
        ApplySessionSettings = _ => { },
        ReportError = _ => { },
    };

    private MainViewModel Window() => new(
        new SessionStore(Path.Combine(_directory, Guid.NewGuid() + ".json")), new Credentials(), Environment);

    private static TabViewModel Tab(TabConnectionState state = TabConnectionState.Connected) =>
        new TabViewModel(new Session { Id = Guid.NewGuid(), Name = "edge" }, Environment).MoveTo(state);

    [Fact]
    public void ADragCannotReselectADetachedTabOrSplitASingleTabAroundItself()
    {
        using var window = Window();
        var group = window.FocusedGroup;
        var first = window.Connect(new Session());
        Assert.False(group.CanSplitAround(group));
        Assert.True(group.CanSplitAround(new TabGroupViewModel()));
        var second = window.Connect(new Session());
        Assert.True(group.CanSplitAround(group));
        Assert.True(group.Reorder(first, 1, select: true));
        Assert.Same(first, group.SelectedTab);
        Assert.Same(first, group.Tabs[1]);
        window.DetachTab(first);
        Assert.False(group.Reorder(first, 0, select: true));
        Assert.Same(second, group.SelectedTab);
    }

    [Theory]
    [InlineData(false, false, true, false, true)]
    [InlineData(true, false, true, true, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(false, false, false, false, false)]
    public void PaneRenderingFollowsSelectionParkingAndWindowState(
        bool parked, bool hidden, bool active, bool paused, bool terminalActive)
    {
        using var window = Window();
        var tab = window.Connect(new Session());
        var presentation = new TabPresentation(parked, hidden, active, Suspended: false);
        presentation.UpdateHeaders(window.FocusedGroup);
        Assert.Equal(hidden, tab.IsWindowHidden);
        Assert.Equal(active, tab.IsWindowActive);
        Assert.Equal(paused, presentation.Paused(selected: true));
        Assert.True(presentation.Paused(selected: false));
        Assert.Equal(terminalActive, presentation.TerminalActive);
    }

    [Fact]
    public void SwitchingPreservesTheLiveSplitAndPrunesOnlyEmptyParkedPanes()
    {
        using var window = Window();
        var workspaces = new WindowWorkspaces(window);
        var home = window.FocusedGroup;
        var first = window.Connect(new Session());
        var second = workspaces.Split(home, SplitDirection.Right);
        var next = window.Connect(new Session(), second);
        window.FocusedGroup = second;
        var id = Guid.NewGuid();
        var saved = workspaces.SwitchTo(id);
        Assert.False(saved.Restored);
        Assert.Same(saved.Focus, window.Groups.Single());
        Assert.True(window.IsBackgroundGroup(second));
        Assert.Equal([first, next], workspaces.HomeTabs);
        Assert.False(workspaces.Prune(second));

        var restored = workspaces.SwitchTo(WorkspaceParking.Home);
        Assert.True(restored.Restored);
        Assert.Same(second, restored.Focus);
        Assert.Same(second, window.FocusedGroup);
        Assert.Same(next, second.SelectedTab);
        Assert.Equal([home, second], window.Groups);
        workspaces.SwitchTo(id);
        window.DetachTab(next);
        Assert.True(workspaces.Prune(second));
        Assert.Null(second.Window);
        Assert.Same(home, workspaces.SwitchTo(WorkspaceParking.Home).Focus);
        Assert.Same(first, window.ShownTabs.Single());
        Assert.False(workspaces.Parked.ContainsKey(workspaces.Shown));
    }

    [Fact]
    public void AdoptingHomeLeavesOneEmptyHomeAndRefusesASecondAdoption()
    {
        using var window = Window();
        var workspaces = new WindowWorkspaces(window);
        var tab = window.Connect(new Session());
        var id = Guid.NewGuid();
        var parked = workspaces.AdoptHome(id);
        Assert.Same(tab, window.ShownTabs.Single());
        Assert.Empty(workspaces.HomeTabs);
        Assert.False(workspaces.Prune(parked));
        Assert.Throws<InvalidOperationException>(() => workspaces.AdoptHome(Guid.NewGuid()));
        Assert.Same(parked, workspaces.SwitchTo(WorkspaceParking.Home).Focus);
        Assert.Same(tab, workspaces.Parked[id].Tabs.Single());
    }

    [Fact]
    public void RestoreReusesEachLiveTabOnceAndRepairsAMissingSelection()
    {
        var first = Tab();
        var unused = Tab();
        var id = first.Session.Id;
        var layout = new WorkspaceLayout
        {
            Groups = [new WorkspaceGroup
            {
                ActiveTabIndex = 1,
                Tabs = [new() { SessionId = id, Pinned = true }, new() { SessionId = Guid.NewGuid() }, new() { SessionId = id }],
            }],
        };
        Session? Find(Guid key) => key == id ? first.Session : null;
        var plan = WorkspaceRestorePlan.Create(layout, [first, unused], Find, additive: false);
        var pane = Assert.Single(plan.Panes);
        Assert.Equal(1, pane.ActiveIndex);
        Assert.Single(plan.Missing);
        Assert.Same(first, pane.Tabs[0].Existing);
        Assert.True(pane.Tabs[0].Pinned);
        Assert.Null(pane.Tabs[1].Existing);
        Assert.Same(unused, Assert.Single(plan.Close));

        var added = WorkspaceRestorePlan.Create(layout, [first, unused], Find, additive: true);
        Assert.Empty(added.Close);
        Assert.All(added.Panes[0].Tabs, placement => Assert.Null(placement.Existing));
    }

    [Fact]
    public void MovingATabPreservesTheSourceNeighborAndRejectsAnotherWindow()
    {
        using var window = Window();
        using var other = Window();
        var source = window.FocusedGroup;
        var first = window.Connect(new Session());
        var second = window.Connect(new Session());
        var target = new TabGroupViewModel();
        window.Groups.Add(target);
        Assert.Throws<ArgumentException>(() => window.PlaceTab(second, other.FocusedGroup, 0, true));
        Assert.Same(source, window.PlaceTab(second, target, 0, true));
        Assert.Same(first, source.SelectedTab);
        Assert.Same(second, target.SelectedTab);
        Assert.Same(target, window.GroupOf(second));
    }

    [Fact]
    public void Summarize_ReportsTheMostUrgentAlert()
    {
        var quiet = Tab();
        var busy = Tab();
        busy.NotifyOutputActivity();
        var dropped = Tab(TabConnectionState.Disconnected);
        var waiting = Tab();
        waiting.Agent = new AgentSnapshot("claude", AgentAttention.NeedsApproval, null, AgentSource.Structured);

        Assert.Equal(WorkspaceAlert.None, WorkspaceAlerts.Summarize([quiet]));
        Assert.Equal(WorkspaceAlert.Activity, WorkspaceAlerts.Summarize([quiet, busy]));
        Assert.Equal(WorkspaceAlert.Disconnected, WorkspaceAlerts.Summarize([busy, dropped]));
        Assert.Equal(WorkspaceAlert.Attention, WorkspaceAlerts.Summarize([dropped, waiting, busy]));
    }

    [Fact]
    public void Summarize_IgnoresAppPagesAndPlaybackThatAreNeverConnected()
    {
        var settings = TabViewModel.CreateAppPage(AppPage.Settings, Environment);
        var playback = Tab(TabConnectionState.Playback);
        // Neither can be marked disconnected: both are inert.
        Assert.False(settings.MarkDisconnected());
        Assert.False(playback.MarkDisconnected());

        Assert.Equal(WorkspaceAlert.None, WorkspaceAlerts.Summarize([settings, playback]));
    }

    [Fact]
    public void BackgroundTab_CollectsUnseenOutputUntilItsWorkspaceIsShown()
    {
        var tab = Tab();
        tab.IsActive = true;
        tab.NotifyOutputActivity();
        Assert.False(tab.HasUnseenOutput);

        tab.IsInBackgroundWorkspace = true;
        Assert.False(tab.IsOnScreen);
        tab.NotifyOutputActivity();
        Assert.True(tab.HasUnseenOutput);

        tab.IsInBackgroundWorkspace = false;
        Assert.True(tab.IsOnScreen);
        Assert.False(tab.HasUnseenOutput);
    }

    [Fact]
    public void BackgroundGroups_BelongToTheWindowButAreNotShown()
    {
        var window = Window();
        var shown = window.Connect(new Session { Id = Guid.NewGuid(), Name = "shown" });
        var parked = new TabGroupViewModel();
        var hidden = new TabViewModel(new Session { Id = Guid.NewGuid(), Name = "hidden" }, Environment);
        parked.Tabs.Add(hidden);
        window.BackgroundGroups.Add(parked);

        Assert.Equal([shown, hidden], window.AllTabs);
        Assert.Equal([shown], window.ShownTabs);
        Assert.Same(parked, window.GroupOf(hidden));
        Assert.True(window.IsBackgroundGroup(parked));
        Assert.False(window.IsBackgroundGroup(window.FocusedGroup));

        window.CloseAllTabs();
        Assert.Empty(window.AllTabs);
    }

    [Fact]
    public void TabChanged_ReportsPropertiesOfTabsInTheWindow()
    {
        var window = Window();
        var tab = window.Connect(new Session { Id = Guid.NewGuid() });
        var changes = new List<string?>();
        window.TabChanged += (changed, property) =>
        {
            Assert.Same(tab, changed);
            changes.Add(property);
        };

        tab.MarkDisconnected();

        Assert.Contains(nameof(TabViewModel.State), changes);
    }

    [Fact]
    public void RailItem_ShowsStateMarkerAndAlertOnlyInTheBackground()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Prod incident", Icon = "warning" };
        var item = WorkspaceRailItemViewModel.For(workspace);

        Assert.Equal("PI", item.Monogram);
        Assert.Equal(WorkspaceAppearance.Find("warning")!.Glyph, item.Glyph);
        Assert.True(item.HasIcon);
        Assert.Equal(0, item.MarkerHeight);
        Assert.True(item.TileOpacity < 1);

        item.SetState(isOpen: true, isActive: false, isOpenElsewhere: false, WorkspaceAlert.Attention, position: 2);
        Assert.Equal(8, item.MarkerHeight);
        Assert.True(item.HasAlert);
        Assert.Equal("Prod incident — open, an agent needs you (Ctrl+Shift+2)", item.Tooltip);
        Assert.Equal("Open in the background", item.StatusText);
        Assert.Equal("An agent needs you", item.AlertText);
        Assert.Equal("Ctrl+Shift+2", item.ShortcutText);

        item.SetState(isOpen: true, isActive: true, isOpenElsewhere: false, WorkspaceAlert.Attention, position: 2);
        Assert.Equal(0, item.MarkerHeight); // the list's selection pill marks it
        Assert.False(item.HasAlert);
        Assert.Equal(1.0, item.TileOpacity);

        item.SetState(isOpen: false, isActive: false, isOpenElsewhere: true, WorkspaceAlert.None, position: 12);
        Assert.True(item.IsOpenElsewhere);
        Assert.Equal("Prod incident — open in another window", item.Tooltip);
        Assert.Equal("Open in another window", item.StatusText);
        Assert.Equal("", item.AlertText);
        Assert.Equal("", item.ShortcutText);
    }

    [Fact]
    public void RailItem_UpdateFollowsRenameAndCustomisation()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Lab" };
        var item = WorkspaceRailItemViewModel.For(workspace);
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        item.Update(workspace with { Name = "Core network", Initials = "cor" });
        Assert.Equal("cor", item.Monogram);
        Assert.False(item.HasCaption); // no icon: the initials are the button

        item.Update(workspace with { Name = "Core network", Initials = "cor", Icon = "database", LabelIcon = true });
        Assert.Equal("cor", item.Caption);
        item.Update(workspace with { Name = "Core network", Icon = "database", LabelIcon = false });
        Assert.Equal("", item.Caption);

        item.Update(workspace with { Name = "Core network", Icon = "server" });

        Assert.Equal("Core network", item.Name);
        Assert.Equal("CN", item.Monogram);
        Assert.True(item.HasIcon);
        Assert.Contains(nameof(WorkspaceRailItemViewModel.Monogram), changed);
        Assert.Contains(nameof(WorkspaceRailItemViewModel.Glyph), changed);
        Assert.Contains(nameof(WorkspaceRailItemViewModel.HasIcon), changed);

        item.Update(workspace with { Icon = "database" });
        Assert.Equal("", item.Glyph);
        Assert.Equal(WorkspaceAppearance.Find("database")!.Path, item.IconPath);
        Assert.True(item.HasIcon);

        // A brand mark is drawn from the session tree's images.
        item.Update(workspace with { Icon = "mysql" });
        Assert.Equal("mysql", item.BrandKey);
        Assert.True(item.HasIcon);

        // A key this build does not know falls back to the initials.
        item.Update(workspace with { Icon = "unknown-icon" });
        Assert.Equal("", item.Glyph);
        Assert.Equal("", item.IconPath);
        Assert.Equal("", item.BrandKey);
        Assert.False(item.HasIcon);
    }

    [Fact]
    public void RailItem_ShowsUnsavedChangesUnlessAnotherWindowHasIt()
    {
        var item = WorkspaceRailItemViewModel.For(new Workspace { Id = Guid.NewGuid(), Name = "Lab" });

        item.SetState(isOpen: true, isActive: false, isOpenElsewhere: false, WorkspaceAlert.None, position: 2, hasUnsavedChanges: true);
        Assert.True(item.ShowsUnsavedMark);
        Assert.Equal("Open in the background · unsaved changes", item.StatusText);
        Assert.Equal("Lab — open, unsaved changes (Ctrl+Shift+2)", item.Tooltip);

        item.SetState(isOpen: false, isActive: false, isOpenElsewhere: true, WorkspaceAlert.None, position: 2, hasUnsavedChanges: true);
        Assert.True(item.HasUnsavedChanges);
        Assert.False(item.ShowsUnsavedMark);

        var home = WorkspaceRailItemViewModel.CreateHome();
        home.SetState(true, true, false, WorkspaceAlert.None, 1, hasUnsavedChanges: true);
        Assert.False(home.HasUnsavedChanges);
    }

    [Fact]
    public void HomeItem_IsAlwaysOpenAndHasNoWorkspace()
    {
        var home = WorkspaceRailItemViewModel.CreateHome();
        home.SetState(isOpen: false, isActive: false, isOpenElsewhere: false, WorkspaceAlert.Activity, position: 1);

        Assert.True(home.IsHome);
        Assert.Null(home.Workspace);
        Assert.True(home.IsOpen);
        Assert.Equal(WorkspaceAppearance.HomeGlyph, home.Glyph);
        Assert.Equal("Home — tabs outside saved workspaces, new output (Ctrl+Shift+1)", home.Tooltip);
    }

    private sealed class Credentials : ICredentialService
    {
        public string? Read(Guid sessionId) => null;
        public void Write(Guid sessionId, string secret) { }
        public void Delete(Guid sessionId) { }
    }
}
