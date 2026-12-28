using Resesh.Core.Models;
using Resesh.Core.NetworkDevices;
using Resesh.Core.Ssh;

namespace Resesh.App.ViewModels;

/// <summary>The deadline belongs to the device. Reconnects to that device drop partial
/// lines but keep its deadline. A late reader cannot alter the next connection.</summary>
internal sealed class TabCommitMonitor(TabViewModel tab)
{
    private readonly Lock _gate = new();
    private readonly CommitConfirmedWatcher _watcher = new();
    private readonly Dictionary<Device, CommitTimer> _parked = [];
    private Device? _device;
    private CancellationToken _reader;
    private bool _failed;

    // Snapshot the actual dial route. A hop can change address without changing its
    // profile ID, and two sites can use the same private addresses behind different hops.
    private sealed record Hop(Guid Id, string Host, int Port, Hop? Via);
    private sealed record Device(SessionKind Kind, string Host, int Port, string Username, Hop? Via,
        ProxySettings? Proxy, string? ProxyCommand, string? FirstUsername)
    {
        public static Device From(Session target, IReadOnlyList<Session> jumps)
        {
            if (target.IsLocal)
                return new(target.Kind, "", 0, "", null, null, null, null);
            if (target.IsSerial)
                return new(target.Kind, SerialTarget.NormalizePortName(target.Serial?.PortName) ?? "", 0, "", null,
                    null, null, null);

            Hop? via = null;
            foreach (var hop in jumps)
                via = new(hop.Id, hop.Host.ToUpperInvariant(), SessionEndpoint.EffectivePort(hop), via);
            var first = jumps.Count == 0 ? target : jumps[0];
            var proxy = first.Kind == SessionKind.Ssh ? JumpRoute.ActiveProxy(first) : null;
            var command = first.Kind == SessionKind.Ssh ? JumpRoute.EffectiveProxyCommand(first) : null;
            return new(target.Kind, target.Host.ToUpperInvariant(), SessionEndpoint.EffectivePort(target),
                target.Username.Trim(), via,
                proxy is null ? null : proxy with { Host = proxy.Host.ToUpperInvariant(), Username = proxy.Username.Trim() },
                command, first.Username.Trim());
        }
    }

    public void Begin(Session session, IReadOnlyList<Session> jumps, CancellationToken reader)
    {
        var device = Device.From(session, jumps);
        lock (_gate)
        {
            // A dial can fail before a single byte arrives. Keep only the deadline,
            // never a previous reader's partial command or its output buffer.
            if (_device is not null && _watcher.Timer.Deadline is not null)
                _parked[_device] = _watcher.Timer;
            var cutoff = DateTimeOffset.UtcNow - CommitCountdown.Linger;
            foreach (var (key, timer) in _parked)
                if (timer.Deadline <= cutoff)
                    _parked.Remove(key);
            _watcher.ResetConnection(_parked.Remove(device, out var saved) ? saved : CommitTimer.None);
            _device = device;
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
    public bool Refresh(DateTimeOffset now, CancellationToken reader)
    {
        CommitTimer timer;
        lock (_gate)
            // Route resolution itself can fail before Begin runs for the new attempt.
            timer = reader == _reader ? _watcher.Timer : CommitTimer.None;
        tab.CommitTimer = timer;
        return tab.IsChromeVisible && tab.RefreshCommitCountdown(now);
    }
}
