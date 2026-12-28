using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Resesh.Core.Models;

namespace Resesh.Core.Ssh;

/// <summary>
/// Owns the public listener for a filtered local or dynamic tunnel. SSH.NET's forwarded
/// port listens on a loopback port of its own; this front accepts on the tunnel's configured
/// address, applies the first-match source filter, and relays allowed connections to that
/// loopback port. Keeping the filter in front of SSH.NET also lets a refused connection close
/// without ever opening an SSH channel.
/// </summary>
internal sealed class TunnelFrontListener : IDisposable
{
    private readonly Tunnel _tunnel;
    private readonly IReadOnlyList<TunnelSourceRule> _rules;
    private readonly int _upstreamPort;
    private readonly object _gate = new();
    private readonly HashSet<Socket> _sockets = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _cancellation;
    private Task? _acceptTask;
    private bool _disposed;

    public TunnelFrontListener(Tunnel tunnel, IReadOnlyList<TunnelSourceRule> rules, int upstreamPort)
    {
        _tunnel = tunnel;
        _rules = rules;
        _upstreamPort = upstreamPort;
    }

    public void Start()
    {
        var address = ResolveBindAddress(_tunnel.BindAddress);
        var listener = new TcpListener(address, _tunnel.BindPort);
        try
        {
            listener.Start();
        }
        catch
        {
            listener.Dispose();
            throw;
        }
        lock (_gate)
        {
            if (_disposed)
            {
                listener.Dispose();
                throw new ObjectDisposedException(nameof(TunnelFrontListener));
            }
            _listener = listener;
            _cancellation = new CancellationTokenSource();
            _acceptTask = AcceptLoopAsync(listener, _cancellation.Token);
        }
    }

    private static IPAddress ResolveBindAddress(string bindAddress)
    {
        var text = bindAddress.Trim();
        if (text.StartsWith('[') && text.EndsWith(']'))
            text = text[1..^1];
        if (IPAddress.TryParse(text, out var address))
            return address;
        var addresses = Dns.GetHostAddresses(text);
        return addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault()
            ?? throw new SocketException((int)SocketError.HostNotFound);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }
            var remote = client.Client.RemoteEndPoint as IPEndPoint;
            if (remote is null || !TunnelSourceFilter.Allows(_rules, remote.Address, _tunnel.BindPort))
            {
                client.Dispose();
                continue;
            }
            _ = RelayAsync(client, cancellationToken);
        }
    }

    private async Task RelayAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            if (!Track(client.Client))
                return;
            TcpClient? upstream = null;
            try
            {
                upstream = new TcpClient();
                await upstream.ConnectAsync(IPAddress.Loopback, _upstreamPort, cancellationToken);
                if (!Track(upstream.Client))
                    return;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var clientStream = client.GetStream();
                using var upstreamStream = upstream.GetStream();
                var toUpstream = PumpAsync(clientStream, upstreamStream, upstream.Client, deadline, cancellationToken);
                var toClient = PumpAsync(upstreamStream, clientStream, client.Client, deadline, cancellationToken);
                await Task.WhenAll(toUpstream, toClient);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                Untrack(client.Client);
                if (upstream is not null)
                {
                    Untrack(upstream.Client);
                    upstream.Dispose();
                }
            }
        }
    }

    /// <summary>Copies one direction until EOF, then half-closes the destination's send side
    /// so the opposite direction can finish an upload or a delayed response.</summary>
    private static async Task PumpAsync(Stream source, Stream destination, Socket destinationSocket,
        CancellationTokenSource deadline, CancellationToken outerToken)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer, deadline.Token);
                if (read <= 0)
                    break;
                await destination.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
            }
            try { destinationSocket.Shutdown(SocketShutdown.Send); }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or InvalidOperationException) { }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException
            or ObjectDisposedException or InvalidOperationException)
        {
            if (!outerToken.IsCancellationRequested)
                deadline.Cancel();
        }
    }

    private bool Track(Socket socket)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                socket.Dispose();
                return false;
            }
            _sockets.Add(socket);
            return true;
        }
    }

    private void Untrack(Socket socket)
    {
        lock (_gate)
            _sockets.Remove(socket);
    }

    public void Dispose()
    {
        TcpListener? listener;
        CancellationTokenSource? cancellation;
        Task? accept;
        Socket[] sockets;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            listener = _listener;
            _listener = null;
            cancellation = _cancellation;
            _cancellation = null;
            accept = _acceptTask;
            _acceptTask = null;
            sockets = [.. _sockets];
            _sockets.Clear();
        }
        cancellation?.Cancel();
        listener?.Stop();
        foreach (var socket in sockets)
        {
            try { socket.Dispose(); } catch (ObjectDisposedException) { }
        }
        try { accept?.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        cancellation?.Dispose();
    }
}

/// <summary>The optional local program a local forward starts once it is listening.</summary>
internal static class TunnelApplication
{
    public static void Launch(Tunnel tunnel)
    {
        var application = tunnel.LaunchApplication.Trim();
        if (application.Length == 0)
            return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = application,
                Arguments = ExpandArguments(tunnel.LaunchArguments, tunnel),
                UseShellExecute = false,
            });
            if (process is null)
                throw new InvalidOperationException($"Could not launch {application}.");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or FileNotFoundException or InvalidOperationException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException($"Could not launch {application}: {exception.Message}", exception);
        }
    }

    /// <summary>%h is the reachable local address (loopback when the tunnel listens on a
    /// wildcard), %p is the listening port, and %% is a literal percent.</summary>
    internal static string ExpandArguments(string template, Tunnel tunnel)
    {
        if (template.Length == 0)
            return "";
        var host = tunnel.BindAddress switch
        {
            "0.0.0.0" => Tunnel.Loopback,
            "::" or "[::]" => "::1",
            _ => tunnel.BindAddress,
        };
        var builder = new System.Text.StringBuilder(template.Length + 16);
        for (var index = 0; index < template.Length; index++)
        {
            if (template[index] == '%' && index + 1 < template.Length)
            {
                switch (template[index + 1])
                {
                    case '%': builder.Append('%'); index++; continue;
                    case 'h': builder.Append(host); index++; continue;
                    case 'p': builder.Append(tunnel.BindPort.ToString(System.Globalization.CultureInfo.InvariantCulture)); index++; continue;
                }
            }
            builder.Append(template[index]);
        }
        return builder.ToString();
    }
}
