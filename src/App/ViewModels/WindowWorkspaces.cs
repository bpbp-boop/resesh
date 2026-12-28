using Resesh.Core.Layout;

namespace Resesh.App.ViewModels;

/// <summary>One window owns both its visible split and the parked splits. Move
/// the actual groups so terminals, selection and subscriptions survive a switch.</summary>
internal sealed class WindowWorkspaces(MainViewModel window)
{
    /// <summary>A workspace the window holds but does not show: its groups in layout order,
    /// the split that arranges and sizes them, and the pane that had focus.</summary>
    internal sealed class ParkedWorkspace(
        SplitLayout<TabGroupViewModel> layout,
        TabGroupViewModel focusedGroup)
    {
        public SplitLayout<TabGroupViewModel> Layout { get; } = layout;
        public TabGroupViewModel FocusedGroup { get; set; } = focusedGroup;
        public IReadOnlyList<TabGroupViewModel> Groups => Layout.Values;
        public IEnumerable<TabViewModel> Tabs => Groups.SelectMany(group => group.Tabs);
    }

    private readonly Dictionary<Guid, ParkedWorkspace> _parked = [];
    public IReadOnlyDictionary<Guid, ParkedWorkspace> Parked => _parked;
    public Guid Shown { get; private set; } = WorkspaceParking.Home;
    public SplitLayout<TabGroupViewModel> Layout { get; set; } = new(window.Groups[0]);

    public IEnumerable<TabViewModel> HomeTabs => Shown == WorkspaceParking.Home ? window.ShownTabs
        : _parked.TryGetValue(WorkspaceParking.Home, out var home) ? home.Tabs : [];

    public bool IsOpen(Guid id) => id != WorkspaceParking.Home && (Shown == id || _parked.ContainsKey(id));

    public Guid? ParkedWorkspaceOf(TabGroupViewModel group) =>
        _parked.FirstOrDefault(entry => entry.Value.Groups.Contains(group)) is { Value: not null } found
            ? found.Key : null;

    /// <summary>Call after removing the old visual tree. The caller attaches the new
    /// pane or reveals the restored panes before giving focus back to the user.</summary>
    public (bool Restored, TabGroupViewModel Focus) SwitchTo(Guid id)
    {
        if (id == Shown)
            throw new InvalidOperationException("This workspace is already shown.");
        var previous = new ParkedWorkspace(Layout, window.FocusedGroup);
        window.Groups.Clear();
        foreach (var group in previous.Groups)
            window.BackgroundGroups.Add(group);
        _parked.Add(Shown, previous);
        var restore = _parked.Remove(id, out var parked);
        Shown = id;
        if (restore && parked is not null)
        {
            foreach (var group in parked.Groups)
            {
                window.BackgroundGroups.Remove(group);
                window.Groups.Add(group);
            }
            Layout = parked.Layout;
            var focus = window.Groups.Contains(parked.FocusedGroup) ? parked.FocusedGroup : window.Groups[0];
            window.FocusedGroup = focus;
            return (true, focus);
        }

        var empty = new TabGroupViewModel();
        window.Groups.Add(empty);
        Layout = new SplitLayout<TabGroupViewModel>(empty);
        window.FocusedGroup = empty;
        return (false, empty);
    }

    public TabGroupViewModel AdoptHome(Guid id)
    {
        if (id == WorkspaceParking.Home || !WorkspaceParking.CanAdoptShownAsNew(Shown, _parked))
            throw new InvalidOperationException("Only Home can become a new workspace.");
        var empty = new TabGroupViewModel();
        window.BackgroundGroups.Add(empty);
        _parked.Add(WorkspaceParking.Home, new ParkedWorkspace(new SplitLayout<TabGroupViewModel>(empty), empty));
        Shown = id;
        return empty;
    }

    public bool Prune(TabGroupViewModel group)
    {
        if (group.Tabs.Count != 0 || ParkedWorkspaceOf(group) is not { } id)
            return false;
        var parked = _parked[id];
        if (parked.Groups.Count <= 1 || !parked.Layout.Remove(group))
            return false;
        window.BackgroundGroups.Remove(group);
        if (ReferenceEquals(parked.FocusedGroup, group))
            parked.FocusedGroup = parked.Groups[0];
        return true;
    }

    public ParkedWorkspace? TakeParked(Guid id) => _parked.Remove(id, out var parked) ? parked : null;

    public TabGroupViewModel Split(TabGroupViewModel target, SplitDirection direction)
    {
        var group = new TabGroupViewModel();
        Layout.Split(target, group, direction);
        window.Groups.Add(group);
        SyncOrder();
        return group;
    }

    public void SyncOrder()
    {
        var ordered = Layout.Values;
        for (var index = 0; index < ordered.Count; index++)
        {
            var current = window.Groups.IndexOf(ordered[index]);
            if (current != index)
                window.Groups.Move(current, index);
        }
    }
}
