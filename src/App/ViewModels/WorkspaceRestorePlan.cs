using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.App.ViewModels;

/// <summary>Resolve every tab before changing the visible groups. On restore, each
/// existing connection can be reused once. Adding a workspace leaves live tabs alone.</summary>
internal sealed record WorkspaceRestorePlan(
    IReadOnlyList<WorkspaceRestorePlan.Pane> Panes, IReadOnlyList<TabViewModel> Close, IReadOnlyList<Guid> Missing)
{
    internal sealed record Placement(Session Session, TabViewModel? Existing, bool Pinned);
    internal sealed record Pane(IReadOnlyList<Placement> Tabs, int ActiveIndex);

    internal static WorkspaceRestorePlan Create(WorkspaceLayout layout, IEnumerable<TabViewModel> shown,
        Func<Guid, Session?> find, bool additive)
    {
        var originals = additive ? [] : shown.ToList();
        var available = originals.Where(tab => !tab.IsInert).GroupBy(tab => tab.Session.Id)
            .ToDictionary(group => group.Key, group => new Queue<TabViewModel>(group));
        var used = new HashSet<TabViewModel>();
        var missing = new List<Guid>();
        var panes = new List<Pane>();
        foreach (var group in layout.Groups)
        {
            var placements = new List<Placement>();
            var active = 0;
            for (var i = 0; i < group.Tabs.Count; i++)
            {
                var saved = group.Tabs[i];
                if (find(saved.SessionId) is not { } session)
                {
                    missing.Add(saved.SessionId);
                    continue;
                }
                TabViewModel? live = null;
                if (available.TryGetValue(saved.SessionId, out var candidates) && candidates.TryDequeue(out live))
                    used.Add(live);
                if (i < group.ActiveTabIndex)
                    active++;
                placements.Add(new(session, live, saved.Pinned));
            }
            // If the active tab disappeared, prefer its successor, then the last survivor.
            panes.Add(new(placements, Math.Min(active, placements.Count - 1)));
        }
        if (!additive && panes.Count == 0)
            panes.Add(new([], -1));
        return new(panes, originals.Where(tab => !used.Contains(tab)).ToList(), missing);
    }
}
