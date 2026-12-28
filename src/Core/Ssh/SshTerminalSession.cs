using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Resesh.Core.Models;
using Resesh.Core.ShellIntegration;
using Session = Resesh.Core.Models.Session;

namespace Resesh.Core.Ssh;

public sealed record HostKeyInfo(
    string Host, int Port, string KeyType, string Sha256Fingerprint, HostKeyVerdict Verdict,
    KnownHostEntry? Previous = null);

public enum SshFailureKind
{
    HostUnreachable,
    AuthenticationFailed,
    HostKeyRejected,
    HostKeyMismatch,
    Other,
}

public sealed class SshSessionException(SshFailureKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public SshFailureKind Kind { get; } = kind;

    /// <summary>The jump host session that failed, when the failure was on the way to the
    /// target rather than at it.</summary>
    public Guid? JumpSessionId { get; init; }
}

/// <summary>Outcome of a one-off exec-channel command (see <see cref="SshTerminalSession.RunCommand"/>).</summary>
public sealed record SshCommandResult(bool Success, string Output, string Error);

/// <summary>
/// One live SSH shell: SshClient + ShellStream plus a background reader.
/// All calls are safe from any thread; events fire on background threads.
/// </summary>
public sealed class SshTerminalSession : Backend.ITerminalBackend, Backend.IProtocolNoOp
{
    private readonly KnownHostsStore _knownHosts;
    private readonly Backend.BackendLifecycle _lifecycle = new();
    // Each resource is published by Interlocked.Exchange as soon as it exists and taken back
    // the same way by Teardown, so a Disconnect while Connect is still running tears down
    // whatever is already built, and Connect, finding the stop afterwards, tears down the rest.
    private SshClient? _client;
    private SshJumpChain? _jumpChain;
    private SshProxyCommandRoute? _proxyCommand;
    private SshTunnelSet? _tunnels;
    private ShellStream? _shell;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private IDisposable? _watchdog;
    private volatile bool _execOnly;

    public event Backend.TerminalOutputHandler? OutputReceived;

    /// <summary>Raised once when the connection ends, with null for a clean local disconnect.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>
    /// Called (on the connect thread) when a host key needs a user decision — an unknown
    /// key, or a CHANGED key (Verdict = Mismatch, with the previously trusted key in
    /// <see cref="HostKeyInfo.Previous"/>). Return true to trust and persist the key.
    /// No handler = deny.
    /// </summary>
    public Func<HostKeyInfo, bool>? HostKeyDecision { get; set; }

    /// <summary>Called (on the connect thread) before each host is dialled: every jump
    /// host in order, then the session itself. Prompts that follow are about that host.</summary>
    public Action<Session>? Connecting { get; set; }

    /// <summary>Diagnostic hook (DEBUG builds wire this to a trace log).</summary>
    public static Action<string>? TraceHook { get; set; }

    /// <summary>Optional setup diagnostics, delivered before the interactive stream starts.</summary>
    public Action<string>? ShellIntegrationNotice { get; set; }

    /// <summary>The shell is open. Always false for an <see cref="IsExecOnly"/> connection.</summary>
    public bool IsConnected => IsConnectionOpen(
        _client?.IsConnected == true,
        _shell is not null,
        _lifecycle.IsOpen);

    /// <summary>
    /// Connected with <c>openShell: false</c> (the session manager's connection): exec channels
    /// only. It has no shell, reader or watchdog, so it never raises <see cref="Closed"/> and
    /// <see cref="IsConnected"/> stays false; callers find a dead transport when a command fails.
    /// </summary>
    public bool IsExecOnly => _execOnly;

    /// <summary>The interactive shell can end while its SSH transport stays connected.</summary>
    internal static bool IsConnectionOpen(bool transportConnected, bool shellCreated, bool open) =>
        transportConnected && shellCreated && open;

    /// <summary>Negotiated server-to-client cipher, once connected.</summary>
    public string? Encryption => _client?.ConnectionInfo?.CurrentServerEncryption;

    /// <summary>Everything the connection agreed on with the host, once connected.</summary>
    public SshNegotiated? Negotiated => SshNegotiated.From(_client?.ConnectionInfo);

    /// <summary>"keytype SHA256:fingerprint" of the server key seen during connect.</summary>
    public string? HostKeyFingerprint { get; private set; }

    /// <summary>The server's SSH version banner (e.g. "SSH-2.0-OpenSSH_8.9p1 Ubuntu-…"),
    /// once connected; feeds the icon auto-suggestion.</summary>
    public string? ServerBanner => _client?.ConnectionInfo?.ServerVersion;

    public SshTerminalSession(KnownHostsStore knownHosts)
    {
        _knownHosts = knownHosts;
    }

    /// <summary>
    /// Connects and opens the shell. Blocking — run on a background thread.
    /// A non-null <paramref name="bootstrapCommand"/> is typed into the shell as its first
    /// input (persistent sessions use this to exec into tmux). A bootstrap factory runs
    /// after SSH authentication but before the shell opens, so it can inspect remote tmux
    /// state and ask the user which persistent shell to attach.
    /// </summary>
    public void Connect(Session session, string? secret, string terminalType, int columns, int rows,
        string? bootstrapCommand = null,
        Func<SshTerminalSession, string?>? bootstrapCommandFactory = null,
        Func<IReadOnlyList<KeyboardInteractivePrompt>, IReadOnlyList<string>?>? interactiveResponder = null,
        CancellationToken cancellationToken = default,
        bool openShell = true,
        IReadOnlyList<SshHop>? jumps = null,
        IReadOnlyList<Tunnel>? tunnels = null,
        string? proxyPassword = null,
        Func<SshHop, SshHop?>? resolveLogin = null,
        int pixelWidth = 0,
        int pixelHeight = 0,
        string? privateKeyPath = null)
    {
        if (bootstrapCommand is not null && bootstrapCommandFactory is not null)
            throw new ArgumentException("Specify either a bootstrap command or a bootstrap factory, not both.");
        if (!_lifecycle.TryBeginConnect())
            throw _lifecycle.CannotConnect();
        _execOnly = !openShell;

        ShellStream shell;
        SshClient client;
        try
        {
            ThrowIfAbandoned(cancellationToken);
            // Jump hosts connect first, each asking about its own host key and login.
            var via = jumps is { Count: > 0 }
                ? SshJumpChain.Open(jumps, session.Host, SessionEndpoint.EffectivePort(session), _knownHosts, HostKeyDecision, interactiveResponder, cancellationToken, Connecting, resolveLogin)
                : null;
            // Published now so a Disconnect during the rest of the connect closes the
            // jumps, which also cuts the target's handshake short.
            Interlocked.Exchange(ref _jumpChain, via);
            ThrowIfAbandoned(cancellationToken);

            Connecting?.Invoke(session);
            // The session's own login is asked for last, once the jump hosts are through.
            if (resolveLogin is not null)
            {
                var login = resolveLogin(new SshHop(session, secret, proxyPassword, privateKeyPath))
                    ?? throw new OperationCanceledException("No credential provided.");
                (session, secret, proxyPassword, privateKeyPath) = (login.Session, login.Secret, login.ProxyPassword, login.PrivateKeyPath);
                ThrowIfAbandoned(cancellationToken);
            }
            var commandRoute = via is null ? SshProxyCommandRoute.Open(session, cancellationToken) : null;
            Interlocked.Exchange(ref _proxyCommand, commandRoute);
            ThrowIfAbandoned(cancellationToken);
            var auth = SshConnectionFactory.BuildAuthMethods(session, secret, interactiveResponder, privateKeyPath);
            var connectionInfo = SshConnectionFactory.CreateConnectionInfo(
                session, auth, TimeSpan.FromMinutes(2), via, proxyPassword, _knownHosts, commandRoute);

            // Unreachable hosts fail in seconds; the rest of the connect gets a generous timeout
            // because the first-connect host key dialog sits inside the handshake.
            client = new SshClient(connectionInfo) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            var hostKey = SshConnectionFactory.VerifyHostKey(client, session, _knownHosts, HostKeyDecision, cancellationToken);
            try
            {
                SshConnectionFactory.Connect(client, session, via, TimeSpan.FromSeconds(10), cancellationToken, commandRoute);
            }
            catch (Exception ex)
            {
                client.Dispose();
                ThrowIfAbandoned(cancellationToken);
                if (hostKey.Failure is { } hostKeyFailure)
                    throw hostKeyFailure;
                throw ex as SshSessionException ?? SshConnectionFactory.Classify(ex, session, via, commandRoute);
            }
            finally
            {
                HostKeyFingerprint = hostKey.Fingerprint;
                SshConnectionFactory.DisposeAuthMethods(auth);
            }
            Interlocked.Exchange(ref _client, client);
            Interlocked.Exchange(ref _tunnels, new SshTunnelSet(client, status => TunnelChanged?.Invoke(status)));
            ThrowIfAbandoned(cancellationToken);

            // Before the shell, so what the tunnels report is not mixed into its output.
            // A connection without a shell (the session manager's) carries none.
            foreach (var tunnel in (openShell ? tunnels : null) ?? [])
            {
                ThrowIfAbandoned(cancellationToken);
                StartTunnel(tunnel);
            }
            // A session manager needs authenticated exec channels without attaching or
            // creating a persistent shell, including when the originating tab is detached.
            if (!openShell)
            {
                if (!_lifecycle.TryPublishOpen())
                    throw _lifecycle.CannotConnect();
                return;
            }
            bootstrapCommand = bootstrapCommandFactory?.Invoke(this) ?? bootstrapCommand;
            ThrowIfAbandoned(cancellationToken);
            // Persistent startup supplies the new pane's integrated command through its
            // bootstrap factory. A resumed pane never gets a new injection.
            string? initialCommand = null;
            if (!session.Persistent)
                initialCommand = PrepareShellIntegration(session.ShellIntegration, cancellationToken);
            else if (RemoteShellIntegration.IsSupported(session.ShellIntegration) &&
                session.ShellIntegration != ShellIntegrationMode.PowerShell && bootstrapCommand is not null && IntegratedShellStream.IsSupported)
                initialCommand = "sh -c " + RemoteShellIntegration.QuotePosix(bootstrapCommand);

            ShellStream? integrated = null;
            if (initialCommand is not null)
            {
                try
                {
                    integrated = IntegratedShellStream.Create(client, terminalType, columns, rows, initialCommand, cancellationToken, pixelWidth, pixelHeight);
                    bootstrapCommand = null; // no setup is typed into this terminal
                }
                catch (Exception ex) when (ex is SshException or IOException or NotSupportedException or InvalidOperationException)
                {
                    ThrowIfAbandoned(cancellationToken);
                    if (!client.IsConnected) throw;
                    ShellIntegrationNotice?.Invoke("Shell integration unavailable: the server rejected startup. Opening a normal shell.");
                    // Do not replay a bootstrap after an exec request may have run. A
                    // persistent pane, if created, can be selected on the next connection.
                    bootstrapCommand = null;
                }
            }
            // The same channel setup as integration, minus exec, so a plain shell also gets
            // the COLORTERM environment request. The public API is the fallback.
            shell = integrated ?? (IntegratedShellStream.IsShellSupported
                ? IntegratedShellStream.Create(client, terminalType, columns, rows, null, cancellationToken, pixelWidth, pixelHeight)
                : client.CreateShellStream(terminalType, (uint)columns, (uint)rows,
                    (uint)Math.Max(0, pixelWidth), (uint)Math.Max(0, pixelHeight), 64 * 1024));
            Interlocked.Exchange(ref _shell, shell);
            ThrowIfAbandoned(cancellationToken);
            if (bootstrapCommand is not null)
            {
                // The pty buffers this until the login shell reads stdin; its echo is short-lived
                // (the persistent-session bootstrap clears the screen as its first action).
                var bytes = System.Text.Encoding.UTF8.GetBytes(bootstrapCommand + "\n");
                shell.Write(bytes, 0, bytes.Length);
                shell.Flush();
            }
            if (!_lifecycle.TryPublishOpen())
                throw _lifecycle.CannotConnect();
        }
        catch
        {
            // A failed connect is final, like a disconnect: the instance is not reused.
            _lifecycle.BeginStop();
            Teardown();
            throw;
        }

        // Detectors start only once the connection is open: a close is reported through
        // Closed from here on, never while connecting (Connect throws for those).
        var readerCts = new CancellationTokenSource();
        Interlocked.Exchange(ref _readerCts, readerCts);
        Interlocked.Exchange(ref _readerTask, Task.Run(() => ReadLoop(shell, readerCts.Token)));

        // A dead peer is not always noticed by the blocked ShellStream read or the keepalive
        // (observed: a killed server left the session "connected" indefinitely), so:
        // 1. surface transport errors immediately, 2. poll the socket state as a fallback.
        client.ErrorOccurred += (_, e) =>
        {
            TraceHook?.Invoke($"ErrorOccurred: {e.Exception.Message}");
            RaiseClosed(e.Exception);
        };
        // A jump that dies can leave the forwarded socket this client dialled looking alive.
        if (Volatile.Read(ref _jumpChain) is { } chain)
            chain.Lost += reason => RaiseClosed(new SshSessionException(SshFailureKind.HostUnreachable, reason));
        Interlocked.Exchange(ref _watchdog, SshWatchdog.Register(() =>
        {
            if (_lifecycle.IsOpen && _client?.IsConnected != true)
            {
                TraceHook?.Invoke("watchdog: client no longer connected");
                RaiseClosed(null);
            }
        }))?.Dispose();
        // A Disconnect that landed after the publish may have run before these existed.
        if (_lifecycle.IsStopped)
            Teardown();
    }

    /// <summary>Stops a connect that was cancelled or disconnected meanwhile; the caller's
    /// catch tears down what it already built.</summary>
    private void ThrowIfAbandoned(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_lifecycle.IsStopped)
            throw new OperationCanceledException("The session was closed while it was connecting.");
    }

    /// <summary>Installs only the shell explicitly selected on this SSH profile. Disabled
    /// and local-only Automatic return before creating any exec channel.</summary>
    public string? PrepareShellIntegration(ShellIntegrationMode mode, CancellationToken token, bool tmux = false)
    {
        var directory = PrepareShellIntegrationDirectory(mode, token, tmux);
        return directory is null ? null : RemoteShellIntegration.LaunchCommand(mode, directory, tmux);
    }

    private string? PrepareShellIntegrationDirectory(ShellIntegrationMode mode, CancellationToken token, bool tmux)
    {
        if (mode == ShellIntegrationMode.Disabled) return null;
        if (!RemoteShellIntegration.IsSupported(mode) || (tmux && mode == ShellIntegrationMode.PowerShell))
        {
            ShellIntegrationNotice?.Invoke("Shell integration unavailable: select a supported remote shell. PowerShell requires persistence off.");
            return null;
        }
        if (!IntegratedShellStream.IsSupported)
        {
            ShellIntegrationNotice?.Invoke("Shell integration unavailable with this SSH transport version.");
            return null;
        }
        token.ThrowIfCancellationRequested();
        try
        {
            var client = _client ?? throw new InvalidOperationException("SSH is not connected.");
            var script = RemoteShellIntegration.BuildSetup(mode, Guid.NewGuid().ToString("N"));
            var commandLine = mode == ShellIntegrationMode.PowerShell
                ? "powershell.exe -NoLogo -NoProfile -NonInteractive -Command -" : "sh -s";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var command = client.CreateCommand(commandLine);
            command.CommandTimeout = TimeSpan.FromSeconds(10);
            using var cancel = deadline.Token.Register(() => command.Dispose());
            var execution = command.ExecuteAsync(deadline.Token);
            var output = Task.Run(() => ReadSetupOutput(command.OutputStream, command), CancellationToken.None);
            var error = Task.Run(() => ReadSetupOutput(command.ExtendedOutputStream, command), CancellationToken.None);
            {
                using var input = command.CreateInputStream();
                // stdin avoids cmd.exe's command-line limit on Windows OpenSSH.
                if (mode == ShellIntegrationMode.PowerShell)
                    script = "try { " + script.Replace("\r", "").Replace("\n", "; ") + " } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }; exit 0\n";
                input.Write(Encoding.UTF8.GetBytes(script));
            }
            Task.WhenAll(execution, output, error).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            var directory = command.ExitStatus == 0 ? RemoteShellIntegration.ParseDirectory(mode, output.Result) : null;
            if (directory is not null)
                return directory;
            var reason = RemoteShellIntegration.DescribeSetupFailure(command.ExitStatus, error.Result);
            ShellIntegrationNotice?.Invoke($"Shell integration unavailable: {reason}. Opening normally.");
        }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            ShellIntegrationNotice?.Invoke("Shell integration unavailable: remote setup failed or timed out. Opening normally.");
            TraceHook?.Invoke($"shell integration setup: {ex.GetType().Name}");
        }
        return null;
    }

    public string CreatePersistentBootstrap(Guid sessionId, int slot, ShellIntegrationMode mode, CancellationToken token,
        PersistenceBackend? backend = null)
    {
        var directory = PrepareShellIntegrationDirectory(mode, token, tmux: true);
        return BuildPersistentBootstrap(sessionId, slot, mode, directory, backend);
    }

    internal static string BuildPersistentBootstrap(Guid sessionId, int slot, ShellIntegrationMode mode, string? directory,
        PersistenceBackend? backend = null)
    {
        backend ??= PersistenceBackend.Tmux;
        // Only tmux needs the integration scripts to know about it: they wrap what it
        // would otherwise swallow. The agent forwards everything as it is.
        var launch = directory is null ? null : RemoteShellIntegration.LaunchCommand(mode, directory, tmux: backend.StatusRidesOnTitle);
        var useExec = IntegratedShellStream.IsSupported && RemoteShellIntegration.IsSupported(mode) && mode != ShellIntegrationMode.PowerShell;
        // On tmux absence or option rejection, an exec-based bootstrap must start its
        // own interactive fallback; there is no parent interactive shell to return to.
        // The selected integration shell may be absent (which is why preparation
        // failed). Use the account's absolute executable shell, never eval its value.
        // Reuse the successful staging without tmux framing if persistence is unavailable.
        var fallback = directory is not null ? RemoteShellIntegration.LaunchCommand(mode, directory, tmux: false)
            : useExec ? "sh -c " + RemoteShellIntegration.QuotePosix(
                "case \"${SHELL:-}\" in /*) if test -f \"$SHELL\" && test -x \"$SHELL\"; then exec \"$SHELL\" -l -i; fi;; esac; exec sh -i") : null;
        return backend.BootstrapCommand(sessionId, slot, launch, fallback);
    }

    private static string ReadSetupOutput(Stream stream, SshCommand command)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[1024];
        int count;
        while ((count = stream.Read(bytes, 0, bytes.Length)) > 0)
        {
            if (buffer.Length + count > 8192)
            {
                command.Dispose();
                throw new IOException("Shell integration setup returned too much output.");
            }
            buffer.Write(bytes, 0, count);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Closed fires exactly once, from whichever detector notices first, and never
    /// once a local disconnect has begun.</summary>
    private void RaiseClosed(Exception? failure) =>
        _lifecycle.TryRaiseRemoteClose(() =>
        {
            Interlocked.Exchange(ref _watchdog, null)?.Dispose();
            Closed?.Invoke(failure);
        });

    // Raw-stream trace (DEBUG diagnostics; capped per connection so trace.log stays sane).
#if DEBUG
    private int _tracedBytes;
    private const int TraceCap = 128 * 1024;
#endif

    private void ReadLoop(ShellStream shell, CancellationToken token)
    {
        var buffer = new byte[32 * 1024];
        Exception? failure = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var read = shell.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    break; // end of the shell channel; the SSH transport can remain connected
#if DEBUG
                if (TraceHook is not null && _tracedBytes < TraceCap)
                {
                    _tracedBytes += read;
                    TraceHook.Invoke("raw: " + EscapeControls(buffer.AsSpan(0, Math.Min(read, 4096))));
                }
#endif
                OutputReceived?.Invoke(buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            failure = ex;
        }

        if (!token.IsCancellationRequested)
        {
            TraceHook?.Invoke($"ReadLoop exit: failure={failure?.GetType().Name} {failure?.Message}; clientConnected={_client?.IsConnected}");
            RaiseClosed(failure);
        }
    }

#if DEBUG
    private static string EscapeControls(ReadOnlySpan<byte> data)
    {
        var sb = new System.Text.StringBuilder(data.Length + 64);
        foreach (var b in data)
        {
            if (b == 0x1b)
                sb.Append("\\e");
            else if (b is >= 0x20 and < 0x7f)
                sb.Append((char)b);
            else if (b == (byte)'\n')
                sb.Append("\\n");
            else if (b == (byte)'\r')
                sb.Append("\\r");
            else
                sb.Append($"\\x{b:x2}");
        }
        return sb.ToString();
    }
#endif

    private readonly object _writeGate = new();

    public void Write(byte[] data)
    {
        lock (_writeGate)
        {
            try
            {
                var shell = _shell;
                if (shell is null || _lifecycle.IsStopped || _client?.IsConnected != true)
                    return;
                shell.Write(data, 0, data.Length);
                shell.Flush();
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (SshException) { } // remote already gone ("Client not connected."); reader loop reports it
        }
    }

    public bool Resize(int columns, int rows, int pixelWidth = 0, int pixelHeight = 0) =>
        ShellStreamResizer.TryResize(_shell, columns, rows, pixelWidth, pixelHeight);

    /// <summary>Sends an SSH_MSG_IGNORE transport keepalive (anti-idle).</summary>
    public bool SendNoOp()
    {
        var client = _client;
        if (client?.IsConnected != true || _lifecycle.IsStopped)
            return false;
#pragma warning disable CS0618 // The public keepalive gesture still sends SSH_MSG_IGNORE.
        client.SendKeepAlive();
#pragma warning restore CS0618
        return true;
    }

    /// <summary>Runs a one-off command on its own channel (e.g. tmux kill-session). Blocking.</summary>
    public bool TryRunCommand(string command)
    {
        try
        {
            var client = _client;
            if (client?.IsConnected != true || _lifecycle.IsStopped)
                return false;
            using var cmd = client.CreateCommand(command);
            cmd.Execute();
            return cmd.ExitStatus == 0;
        }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Like <see cref="TryRunCommand"/> but captures stdout/stderr so callers can report
    /// WHY a query failed, not just that it did. Null when the channel is unavailable.
    /// Blocking; used for the tmux cwd query.
    /// </summary>
    public SshCommandResult? RunCommand(string command)
    {
        try
        {
            var client = _client;
            if (client?.IsConnected != true || _lifecycle.IsStopped)
                return null;
            using var cmd = client.CreateCommand(command);
            var output = cmd.Execute();
            return new SshCommandResult(cmd.ExitStatus == 0, output, cmd.Error);
        }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            TraceHook?.Invoke($"RunCommand failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Runs a command on its own channel with <paramref name="input"/> as its standard
    /// input, which is then closed: a script for <c>sh -s</c>, or a file for a command
    /// that reads one. Null when the channel is unavailable or the command did not finish
    /// within <paramref name="timeout"/>. Blocking.
    /// </summary>
    public SshCommandResult? RunCommand(string command, ReadOnlyMemory<byte> input, TimeSpan timeout)
    {
        try
        {
            var client = _client;
            if (client?.IsConnected != true || _lifecycle.IsStopped)
                return null;
            using var deadline = new CancellationTokenSource(timeout);
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = timeout;
            using var cancel = deadline.Token.Register(() => cmd.Dispose());
            var execution = cmd.ExecuteAsync(deadline.Token);
            // Read both streams while writing: a command that talks back before it has read
            // everything must not block on a full window.
            var output = Task.Run(() => new StreamReader(cmd.OutputStream, Encoding.UTF8).ReadToEnd(), CancellationToken.None);
            var error = Task.Run(() => new StreamReader(cmd.ExtendedOutputStream, Encoding.UTF8).ReadToEnd(), CancellationToken.None);
            using (var stdin = cmd.CreateInputStream())
            {
                stdin.Write(input.Span);
            }
            Task.WhenAll(execution, output, error).GetAwaiter().GetResult();
            return new SshCommandResult(cmd.ExitStatus == 0, output.Result, error.Result);
        }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException
            or InvalidOperationException or OperationCanceledException)
        {
            TraceHook?.Invoke($"RunCommand with input failed: {e.GetType().Name}");
            return null;
        }
    }

    /// <summary>Clean local disconnect: suppresses Closed, per the dispose-order plan.</summary>
    public void Disconnect()
    {
        // A local disconnect never raises Closed. During a connect this tears down what is
        // built so far (closing the jumps or client cuts a blocked handshake short); the
        // connect thread finds the stop and tears down the rest.
        if (!_lifecycle.BeginStop())
            return;
        TraceHook?.Invoke("Disconnect called");
        Teardown();
    }

    /// <summary>Releases whatever is published. Each field is taken by exchange, so a
    /// Disconnect and a failing or abandoned Connect can both call this, in any order.</summary>
    private void Teardown()
    {
        Interlocked.Exchange(ref _watchdog, null)?.Dispose();
        var readerCts = Interlocked.Exchange(ref _readerCts, null);
        readerCts?.Cancel();
        try { Interlocked.Exchange(ref _shell, null)?.Dispose(); } catch (ObjectDisposedException) { }
        var readerTask = Interlocked.Exchange(ref _readerTask, null);
        var readerExited = true;
        try { readerExited = readerTask is null || readerTask.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        if (readerExited)
            readerCts?.Dispose();

        Volatile.Read(ref _tunnels)?.Dispose(); // idempotent; kept so Tunnels still lists what ran
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
        {
            try
            {
                if (client.IsConnected)
                    client.Disconnect();
            }
            catch (Exception e) when (e is SshConnectionException or ObjectDisposedException or IOException) { }
            client.Dispose();
        }
        // After the client: the jumps and the proxy command carry its connection.
        Interlocked.Exchange(ref _jumpChain, null)?.Dispose();
        Interlocked.Exchange(ref _proxyCommand, null)?.Dispose();
    }

    // ---- tunnels ----

    /// <summary>Raised on a background thread when a tunnel starts, fails or stops.</summary>
    public event Action<TunnelStatus>? TunnelChanged;

    /// <summary>Every tunnel started on this connection, in the order it was started.</summary>
    public IReadOnlyList<TunnelStatus> Tunnels => _tunnels?.Snapshot() ?? [];

    /// <summary>Starts a port forward on this connection. Never throws for a tunnel that
    /// cannot start (port in use, refused by the server): the returned status says why. Blocking.</summary>
    public TunnelStatus StartTunnel(Tunnel tunnel) =>
        _tunnels is { } tunnels && !_lifecycle.IsStopped
            ? tunnels.Start(tunnel)
            : new TunnelStatus(tunnel, TunnelState.Failed, "The session is not connected.");

    /// <summary>Stops a tunnel started here, closing the connections it carries. Blocking.</summary>
    public void StopTunnel(Guid tunnelId) => _tunnels?.Stop(tunnelId);

    /// <summary>Stops a tunnel and forgets it, so it no longer appears in <see cref="Tunnels"/>. Blocking.</summary>
    public void RemoveTunnel(Guid tunnelId) => _tunnels?.Remove(tunnelId);

    /// <summary>ITerminalBackend: a user-initiated stop is a clean local disconnect.</summary>
    public void Stop() => Disconnect();

    public void Dispose() => Disconnect();
}
