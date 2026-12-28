using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Renci.SshNet;

namespace Resesh.Core.Ssh;

/// <summary>
/// A loopback direct-tcpip forward that keeps the SSH channel alive after the local
/// client half-closes its sending side. SSH.NET's ForwardedPortLocal disposes the channel
/// when Bind returns, which drops a delayed destination reply; this port sends CHANNEL_EOF
/// instead and waits for the remote side to close.
/// </summary>
internal sealed class HalfCloseForwardedPort : ForwardedPort
{
    private const string ChannelTypeName = "Renci.SshNet.Channels.ChannelDirectTcpip";
    private const string SessionTypeName = "Renci.SshNet.ISession";
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const DynamicallyAccessedMemberTypes ChannelMembers = DynamicallyAccessedMemberTypes.PublicMethods
        | DynamicallyAccessedMemberTypes.NonPublicMethods | DynamicallyAccessedMemberTypes.PublicProperties
        | DynamicallyAccessedMemberTypes.NonPublicProperties;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties,
        typeof(ForwardedPort))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods,
        SessionTypeName, "Renci.SshNet")]
    [DynamicDependency(ChannelMembers, ChannelTypeName, "Renci.SshNet")]
    private static readonly PropertyInfo? SessionProperty = typeof(ForwardedPort).GetProperty("Session", InstanceMembers);
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)]
    private static readonly Type? SessionType = FindSessionType();
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods,
        SessionTypeName, "Renci.SshNet")]
    private static readonly MethodInfo? CreateChannelMethod = SessionType?.GetMethod("CreateChannelDirectTcpip",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    [DynamicallyAccessedMembers(ChannelMembers)]
    private static readonly Type? ChannelType = FindChannelType();
    [DynamicDependency(ChannelMembers, ChannelTypeName, "Renci.SshNet")]
    private static readonly MethodInfo? OpenMethod = ChannelType?.GetMethod("Open", InstanceMembers,
        [typeof(string), typeof(uint), typeof(IForwardedPort), typeof(Socket)]);
    [DynamicDependency(ChannelMembers, ChannelTypeName, "Renci.SshNet")]
    private static readonly MethodInfo? BindMethod = ChannelType?.GetMethod("Bind", InstanceMembers, []);
    [DynamicDependency(ChannelMembers, ChannelTypeName, "Renci.SshNet")]
    private static readonly MethodInfo? SendEofMethod = ChannelType?.GetMethod("SendEof", InstanceMembers, []);
    [DynamicDependency(ChannelMembers, ChannelTypeName, "Renci.SshNet")]
    private static readonly PropertyInfo? IsOpenProperty = ChannelType?.GetProperty("IsOpen", InstanceMembers);

    private readonly string _bindAddress;
    private readonly uint _bindPort;
    private readonly string _destinationHost;
    private readonly uint _destinationPort;
    private readonly object _gate = new();
    private readonly HashSet<Socket> _sockets = [];
    private Socket? _listener;
    private CancellationTokenSource? _cancellation;
    private Task? _acceptTask;
    private bool _started;
    private bool _disposed;

    public HalfCloseForwardedPort(string bindAddress, uint bindPort, string destinationHost, uint destinationPort)
    {
        _bindAddress = bindAddress;
        _bindPort = bindPort;
        _destinationHost = destinationHost;
        _destinationPort = destinationPort;
    }

    public override bool IsStarted => _started;

    public int BoundPort { get; private set; }

    private static bool Supported => SessionProperty is not null && CreateChannelMethod is not null
        && ChannelType is not null && OpenMethod is not null && BindMethod is not null
        && SendEofMethod is not null && IsOpenProperty is not null;

    [DynamicDependency(ChannelMembers, ChannelTypeName, "Renci.SshNet")]
    [DynamicDependency(ChannelMembers, "Renci.SshNet.Channels.Channel", "Renci.SshNet")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "DynamicDependency keeps the named type.")]
    [UnconditionalSuppressMessage("Trimming", "IL2073", Justification = "DynamicDependency keeps the type's methods.")]
    [return: DynamicallyAccessedMembers(ChannelMembers)]
    private static Type? FindChannelType() => typeof(SshClient).Assembly.GetType(ChannelTypeName);

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods,
        SessionTypeName, "Renci.SshNet")]
    [DynamicDependency("Renci.SshNet.ISession.CreateChannelDirectTcpip", "Renci.SshNet.Session", "Renci.SshNet")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "DynamicDependency keeps the named type.")]
    [UnconditionalSuppressMessage("Trimming", "IL2073", Justification = "DynamicDependency keeps the type's methods.")]
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)]
    private static Type? FindSessionType() => typeof(SshClient).Assembly.GetType(SessionTypeName);

    protected override void StartPort()
    {
        if (!Supported)
            throw new NotSupportedException("This SSH.NET version cannot forward without dropping half-closed connections.");
        var address = ResolveBindAddress(_bindAddress);
        var listener = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(new IPEndPoint(address, (int)_bindPort));
            listener.Listen(128);
            _listener = listener;
            BoundPort = ((IPEndPoint)listener.LocalEndPoint!).Port;
            _started = true;
            _cancellation = new CancellationTokenSource();
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _cancellation.Token));
        }
        catch
        {
            listener.Dispose();
            throw;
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

    private async Task AcceptLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }
            lock (_gate)
            {
                if (!_started || _disposed)
                {
                    client.Dispose();
                    return;
                }
                _sockets.Add(client);
            }
            _ = Task.Run(() => HandleConnectionAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(Socket client, CancellationToken cancellationToken)
    {
        object? channel = null;
        var bindStarted = false;
        try
        {
            var session = SessionProperty!.GetValue(this);
            if (session is null)
                return;
            channel = CreateChannelMethod!.Invoke(session, null);
            if (channel is null)
                return;
            OpenMethod!.Invoke(channel, [_destinationHost, _destinationPort, this, client]);
            bindStarted = true;
            try
            {
                BindMethod!.Invoke(channel, null);
            }
            catch (TargetInvocationException exception)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException ?? exception).Throw();
            }
            if (IsOpenProperty!.GetValue(channel) is true && !cancellationToken.IsCancellationRequested)
            {
                try { SendEofMethod!.Invoke(channel, null); }
                catch (TargetInvocationException) { }
            }
            // Keep the channel open while the destination sends its delayed reply.
            while (IsOpenProperty.GetValue(channel) is true && !cancellationToken.IsCancellationRequested)
                await Task.Delay(25, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (bindStarted && IsChannelClosed(channel))
        {
            // The destination closed while Bind was reading the local socket.
        }
        catch (Exception exception)
        {
            if (exception is TargetInvocationException { InnerException: { } inner })
                RaiseExceptionEvent(inner);
            else
                RaiseExceptionEvent(exception);
        }
        finally
        {
            if (channel is IDisposable disposable)
            {
                try { disposable.Dispose(); } catch (Exception) { }
            }
            try { client.Dispose(); } catch (ObjectDisposedException) { }
            lock (_gate)
                _sockets.Remove(client);
        }
    }

    private static bool IsChannelClosed(object? channel)
    {
        if (channel is null)
            return true;
        try
        {
            return IsOpenProperty?.GetValue(channel) is not true;
        }
        catch (Exception)
        {
            return true;
        }
    }

    protected override void StopPort(TimeSpan timeout)
    {
        bool wasStarted;
        lock (_gate)
        {
            wasStarted = _started;
            _started = false;
        }
        if (wasStarted)
            base.StopPort(timeout);
        _cancellation?.Cancel();
        _listener?.Dispose();
        Socket[] sockets;
        lock (_gate)
            sockets = [.. _sockets];
        foreach (var socket in sockets)
        {
            try { socket.Dispose(); } catch (ObjectDisposedException) { }
        }
        try { _acceptTask?.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
    }

    protected override void CheckDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(HalfCloseForwardedPort));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _disposed = true;
        base.Dispose(disposing);
        if (disposing)
        {
            _cancellation?.Dispose();
            _cancellation = null;
        }
    }
}
