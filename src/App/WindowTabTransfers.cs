using Microsoft.UI.Xaml;
using Resesh.App.Controls;
using Resesh.App.ViewModels;

namespace Resesh.App;

/// <summary>Moves the live terminal with its tab. Layout restoration and zoom can
/// place tabs without focusing panes or collapsing a temporarily empty source.</summary>
internal sealed class WindowTabTransfers(
    ITabGroupHost host,
    IReadOnlyDictionary<TabGroupViewModel, TabGroupView> views,
    Action<TabGroupViewModel> collapseIfEmpty)
{
    public void MoveTabBetweenGroups(TabViewModel tab, TabGroupViewModel targetGroup, int targetIndex, bool userInitiated = false)
    {
        var source = host.ViewModel.GroupOf(tab);
        if (source == targetGroup)
            return;

        PlaceTab(tab, targetGroup, targetIndex, select: true);
        host.FocusGroup(targetGroup, userInitiated);
        // The setter no-ops when targetGroup was already focused; the moved tab still
        // needs its group-focus flag refreshed.
        host.ViewModel.SyncGroupFocus();
        collapseIfEmpty(source);
    }

    public void TransferTabToGroup(
        TabViewModel tab,
        ITabGroupHost sourceHost,
        TabGroupViewModel targetGroup,
        int targetIndex)
    {
        if (ReferenceEquals(sourceHost, host))
        {
            MoveTabBetweenGroups(tab, targetGroup, targetIndex);
            return;
        }

        if (targetGroup.Window != host.ViewModel)
            throw new ArgumentException("Group does not belong to this window.", nameof(targetGroup));

        sourceHost.DetachTabForTransfer(tab);
        host.ViewModel.AttachTab(tab, targetGroup, targetIndex);
        if (tab.View is UIElement view)
            views[targetGroup].AddTerminal(view);

        host.FocusGroup(targetGroup);
        host.ViewModel.SyncGroupFocus();
    }

    /// <summary>Places a tab in a pane of this window, its own or another,
    /// with its view. The pane it leaves picks a neighbour (<see cref="TabGroupViewModel.RemoveTab"/>);
    /// focus, and collapsing a pane left empty, are the caller's, as is the target's selection
    /// unless <paramref name="select"/> asks for the moved tab.</summary>
    public void PlaceTab(TabViewModel tab, TabGroupViewModel target, int index, bool select = false)
    {
        var source = host.ViewModel.PlaceTab(tab, target, index, select);
        if (ReferenceEquals(source, target))
            return;
        if (tab.View is UIElement view)
        {
            views[source].RemoveTerminal(view);
            views[target].AddTerminal(view);
        }
    }
}
