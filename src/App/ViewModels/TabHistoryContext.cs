using Resesh.Core.History;
using Resesh.Core.Storage;

namespace Resesh.App.ViewModels;

/// <summary>Resolve the saved identity once when opening the tab. Keep the live
/// endpoint for commands that ran before an edit takes effect on reconnect.</summary>
internal sealed class TabHistoryContext(TabViewModel tab, SessionStore sessions)
{
    private readonly Guid? _savedId = sessions.Find(tab.Session.Id)?.Id;

    public CommandHistoryEntry NewEntry()
    {
        var ranOn = tab.ConnectedSession ?? tab.Session;
        return new CommandHistoryEntry
        {
            SessionId = _savedId,
            SessionName = ranOn.Name,
            Kind = ranOn.Kind,
            Target = CommandHistoryEntry.TargetOf(ranOn),
        };
    }
}
