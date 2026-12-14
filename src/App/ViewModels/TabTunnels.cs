using Resesh.Core.Models;
using Resesh.Core.Ssh;

namespace Resesh.App.ViewModels;

/// <summary>Resolve the live connection for each operation so a reconnect cannot
/// leave the tunnels dialog holding the old transport.</summary>
internal sealed class TabTunnels(TabViewModel tab, TabConnection connection)
{
    public void NotifyChanged() => TunnelsChanged?.Invoke();

    internal static string? Summary(IReadOnlyList<TunnelStatus> tunnels)
    {
        var open = tunnels.Count(tunnel => tunnel.State == TunnelState.Listening);
        var failed = tunnels.Count(tunnel => tunnel.State == TunnelState.Failed);
        return (open, failed) switch
        {
            (0, 0) => null,
            (_, 0) => open == 1 ? "1 tunnel" : $"{open} tunnels",
            (0, _) => failed == 1 ? "1 tunnel failed" : $"{failed} tunnels failed",
            _ => $"{open} of {open + failed} tunnels open",
        };
    }

    /// <summary>Raised (UI thread) when a tunnel on this tab's connection starts, fails or stops.</summary>
    public event Action? TunnelsChanged;

    /// <summary>The tunnels on the live SSH connection; empty when there is none.</summary>
    public IReadOnlyList<TunnelStatus> Tunnels => connection.Ssh?.Tunnels ?? [];

    /// <summary>True while this tab has an SSH connection that can carry tunnels.</summary>
    public bool CanTunnel => connection.Ssh is { IsConnected: true };

    /// <summary>Starts a tunnel on the live connection. It lasts until the connection ends
    /// unless the caller also saves it with the session.</summary>
    public async Task<TunnelStatus> StartTunnelAsync(Tunnel tunnel)
    {
        var ssh = connection.Ssh;
        return ssh is null
            ? new TunnelStatus(tunnel, TunnelState.Failed, "The session is not connected.")
            : await Task.Run(() => ssh.StartTunnel(tunnel));
    }

    public async Task StopTunnelAsync(Guid tunnelId)
    {
        if (connection.Ssh is { } ssh)
            await Task.Run(() => ssh.StopTunnel(tunnelId));
    }

    /// <summary>Stops a tunnel and drops it from <see cref="Tunnels"/>.</summary>
    public async Task RemoveTunnelAsync(Guid tunnelId)
    {
        if (connection.Ssh is { } ssh)
            await Task.Run(() => ssh.RemoveTunnel(tunnelId));
        TunnelsChanged?.Invoke();
    }

    public static string TunnelNotice(TunnelStatus status) => status.State switch
    {
        TunnelState.Failed => $"Tunnel failed: {status.Tunnel.Describe()}. {status.Error}",
        TunnelState.Stopped => $"Tunnel closed: {status.Tunnel.Describe()}",
        _ => $"Tunnel open: {status.Tunnel.Describe()}",
    };

    /// <summary>Cipher, host key, and how the tunnels are doing, for the status bar; every
    /// negotiated algorithm for its tooltip.</summary>
    public void UpdateSshSummary()
    {
        if (connection.Ssh is not { } session)
            return;
        var tunnels = session.Tunnels;
        var open = tunnels.Count(tunnel => tunnel.State == TunnelState.Listening);
        var failed = tunnels.Count(tunnel => tunnel.State == TunnelState.Failed);
        var tunnelSummary = (open, failed) switch
        {
            (0, 0) => null,
            (_, 0) => open == 1 ? "1 tunnel" : $"{open} tunnels",
            (0, _) => failed == 1 ? "1 tunnel failed" : $"{failed} tunnels failed",
            _ => $"{open} of {open + failed} tunnels open",
        };
        var negotiated = session.Negotiated;
        tab.ConnectionDetails = negotiated?.Details(session.HostKeyFingerprint) ?? "";
        var legacy = negotiated?.UsesLegacy == true ? "legacy algorithms" : null;
        tab.ConnectionSummary = string.Join(" • ",
            new[] { session.Encryption, session.HostKeyFingerprint, legacy, tunnelSummary }.Where(s => !string.IsNullOrEmpty(s)));
    }
}
