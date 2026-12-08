namespace Resesh.App.ViewModels;

/// <summary>UI-free partition tree backing the workspace layout thumbnail.</summary>
public sealed class WorkspaceLayoutIconNode
{
    public bool SplitIntoColumns { get; set; }
    public List<WorkspaceLayoutIconNode> Children { get; set; } = [];
}
