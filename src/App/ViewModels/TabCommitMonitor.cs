using Resesh.Core.Models;
using Resesh.Core.NetworkDevices;

namespace Resesh.App.ViewModels;

/// <summary>The deadline belongs to the device. Reconnects to that device drop partial
/// lines but keep its deadline. A late reader cannot alter the next connection.</summary>
internal sealed class TabCommitMonitor(TabViewModel tab)
{
    private readonly Lock _gate = new();
    private CommitConfirmedWatcher _watcher = new();
    private (SessionKind Kind, string Host, int Port, string? Serial)? _endpoint;
    private CancellationToken _reader;
    private bool _failed;

    public void Begin(Session session, CancellationToken reader)
    {
        var endpoint = (session.Kind, session.Host.ToUpperInvariant(), session.Port, session.Serial?.PortName);
        lock (_gate)
        {
            if (_endpoint != endpoint)
                _watcher = new();
            else
                _watcher.ResetConnection();
            _endpoint = endpoint;
            _reader = reader;
            _failed = false;
        }
    }

    public bool Feed(ReadOnlySpan<byte> data, CancellationToken reader)
    {
        lock (_gate)
        {
            if (_failed || reader != _reader || reader.IsCancellationRequested)
                return false;
            try { return _watcher.Feed(data); }
            catch
            {
                _failed = true; // Report once without interrupting terminal output.
                throw;
            }
        }
    }

    /// <summary>Read the latest state on the UI thread, including after a hidden interval.
    /// Returns whether the header needs another tick.</summary>
    public bool Refresh(DateTimeOffset now)
    {
        CommitTimer timer;
        lock (_gate)
            timer = _watcher.Timer;
        tab.CommitTimer = timer;
        return tab.IsChromeVisible && tab.RefreshCommitCountdown(now);
    }
}
