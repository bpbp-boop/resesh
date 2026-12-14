namespace Resesh.App.ViewModels;

/// <summary>A parked workspace stops drawing without changing the host window's state.
/// Its tabs already track workspace membership for header animation.</summary>
internal readonly record struct TabPresentation(bool Parked, bool Hidden, bool Active, bool Suspended)
{
    public bool TerminalActive => Active && !Hidden && !Parked;
    public bool Paused(bool selected) => !selected || Hidden || Parked;

    public void UpdateHeaders(TabGroupViewModel group)
    {
        foreach (var tab in group.Tabs)
        {
            tab.IsWindowHidden = Hidden;
            tab.IsWindowActive = Active;
        }
    }
}
