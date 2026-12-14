namespace Resesh.App.ViewModels;

internal enum PaneAction { None, Drop, Reset, Refresh }

/// <summary>A hidden pane releases a stale channel too, but connects lazily when shown.</summary>
internal sealed class FilePaneConnection
{
    private bool _connected;

    public PaneAction Change(TabConnectionState state, bool visible)
    {
        var wasConnected = _connected;
        _connected = state == TabConnectionState.Connected;
        if (wasConnected && !_connected)
            return state == TabConnectionState.Connecting ? PaneAction.Reset : PaneAction.Drop;
        return !wasConnected && _connected && visible ? PaneAction.Refresh : PaneAction.None;
    }
}
