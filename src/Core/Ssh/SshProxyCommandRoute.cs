using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Resesh.Core.Models;
using Session = Resesh.Core.Models.Session;

namespace Resesh.Core.Ssh;

/// <summary>
/// Runs a local ProxyCommand and exposes its stdin/stdout as a loopback TCP endpoint so
/// SSH.NET can connect to it unchanged. One process carries one connection; the process
/// and listener live exactly as long as the client using this route.
/// </summary>
internal sealed class SshProxyCommandRoute : IDisposable
{
    private const int MaxStderrCharacters = 2048;
    private static readonly TimeSpan StderrDrainWait = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StdoutDrainWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ExitPublicationWait = TimeSpan.FromSeconds(1);

    private readonly Process _process;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource<string?> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _acceptTask;
    private readonly Task _stderrTask;
    private readonly Task _exitHandled;
    private readonly object _stderrGate = new();
    private readonly StringBuilder _stderr = new();
    private TcpClient? _client;
    private volatile bool _relayEnded;
    private int _disposed;

    private SshProxyCommandRoute(Process process, TcpListener listener)
    {
        _process = process;
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _stderrTask = DrainStderrAsync(process.StandardError.BaseStream);
        _acceptTask = AcceptLoopAsync();
        _exitHandled = WatchExitAsync();
    }

    public string Host => Tunnel.Loopback;

    public int Port { get; }

    /// <summary>Why the command ended or could not start, once known.</summary>
    public string? Failure
    {
        get
        {
            // Pipe EOF can precede the process exit notification. Only wait on a failed
            // relay, never on a live command (for example after an SSH login rejection).
            if (!_failure.Task.IsCompleted && (_relayEnded || _acceptTask.IsCompleted))
                _failure.Task.Wait(ExitPublicationWait);
            return _failure.Task.IsCompletedSuccessfully ? _failure.Task.Result : null;
        }
    }

    public static SshProxyCommandRoute? Open(Session session, CancellationToken cancellationToken)
    {
        if (JumpRoute.ActiveProxyCommand(session) is not { } template)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        var commandLine = Expand(template, session.Host, SessionEndpoint.EffectivePort(session), session.Username);
        var (fileName, arguments) = SplitCommandLine(commandLine);
        if (fileName.Length == 0)
            throw new SshSessionException(SshFailureKind.Other, "The proxy command is empty. Enter a command such as cloudflared.");
        TcpListener? listener = null;
        Process? process = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            process = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }) ?? throw new InvalidOperationException($"Could not start {fileName}.");
            cancellationToken.ThrowIfCancellationRequested();
            return new SshProxyCommandRoute(process, listener);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException
            or IOException or ObjectDisposedException or OperationCanceledException)
        {
            try { process?.Kill(entireProcessTree: true); } catch (Exception) { }
            process?.Dispose();
            listener?.Stop();
            if (exception is OperationCanceledException)
                throw;
            throw new SshSessionException(
                SshFailureKind.HostUnreachable,
                $"The proxy command could not start: {exception.Message}", exception);
        }
    }

    /// <summary>Expands the OpenSSH ProxyCommand substitutions resesh supports:
    /// %h target host, %p target port, %r remote username, %% literal percent.</summary>
    internal static string Expand(string template, string host, int port, string username)
    {
        if (template.IndexOf('%') < 0)
            return template;
        var builder = new StringBuilder(template.Length + 32);
        for (var index = 0; index < template.Length; index++)
        {
            if (template[index] == '%' && index + 1 < template.Length)
            {
                var replacement = template[index + 1] switch
                {
                    '%' => "%",
                    'h' => host,
                    'p' => port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    'r' => username,
                    _ => null,
                };
                if (replacement is not null)
                {
                    builder.Append(replacement);
                    index++;
                    continue;
                }
            }
            builder.Append(template[index]);
        }
        return builder.ToString();
    }

    /// <summary>Splits a Windows command line into the executable (which may be quoted) and
    /// the argument string passed to CreateProcess.</summary>
    internal static (string FileName, string Arguments) SplitCommandLine(string commandLine)
    {
        var line = commandLine.Trim();
        if (line.Length == 0)
            return ("", "");
        var name = new StringBuilder();
        var index = 0;
        if (line[0] == '"')
        {
            index = 1;
            while (index < line.Length)
            {
                if (line[index] == '\\' && index + 1 < line.Length && line[index + 1] == '"')
                {
                    name.Append('"');
                    index += 2;
                }
                else if (line[index] == '"')
                {
                    index++;
                    break;
                }
                else
                {
                    name.Append(line[index++]);
                }
            }
        }
        else
        {
            while (index < line.Length && !char.IsWhiteSpace(line[index]))
                name.Append(line[index++]);
        }
        var arguments = index >= line.Length ? "" : line[index..].TrimStart();
        return (name.ToString(), arguments);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(_cancellation.Token).ConfigureAwait(false);
            Volatile.Write(ref _client, client);
            _listener.Stop();
            using var network = client.GetStream();
            using var stdin = _process.StandardInput.BaseStream;
            using var stdout = _process.StandardOutput.BaseStream;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
            var toProcess = PumpAsync(network, stdin, flush: true, stop.Token);
            var toClient = PumpAsync(stdout, network, flush: false, stop.Token);
            var first = await Task.WhenAny(toProcess, toClient).ConfigureAwait(false);
            // A broken stdin pipe does not mean the command's last reply has drained.
            // A client disconnect, on the other hand, leaves nobody to drain it to.
            if (first == toProcess && await toProcess.ConfigureAwait(false))
                await toClient.WaitAsync(StdoutDrainWait).ConfigureAwait(false);
            _relayEnded = true;
            stop.Cancel();
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException
            or ObjectDisposedException or IOException or TimeoutException)
        {
        }
    }

    /// <summary>Returns true when the destination closed, false on source EOF or cancellation.</summary>
    private static async Task<bool> PumpAsync(Stream source, Stream destination, bool flush, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        var writing = false;
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0)
                    return false;
                writing = true;
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                if (flush)
                    await destination.FlushAsync(token).ConfigureAwait(false);
                writing = false;
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException
            or OperationCanceledException or ObjectDisposedException)
        {
            return writing && !token.IsCancellationRequested;
        }
    }

    private async Task DrainStderrAsync(Stream stream)
    {
        var buffer = new byte[512];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0)
                    return;
                var text = Encoding.UTF8.GetString(buffer, 0, read);
                lock (_stderrGate)
                {
                    _stderr.Append(text);
                    if (_stderr.Length > MaxStderrCharacters)
                        _stderr.Remove(0, _stderr.Length - MaxStderrCharacters);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task WatchExitAsync()
    {
        var token = _cancellation.Token;
        try
        {
            await _process.WaitForExitAsync(token).ConfigureAwait(false);
            _listener.Stop();
            try { await _stderrTask.WaitAsync(StderrDrainWait, token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            string detail;
            lock (_stderrGate)
                detail = _stderr.ToString().Trim();
            _failure.TrySetResult($"The proxy command ended (exit code {_process.ExitCode})"
                + (detail.Length > 0 ? $": {detail}" : "."));

            // The accept task owns the client through the last stdout write, even when
            // the process exits between accepting the connection and starting the pumps.
            try { await _acceptTask.WaitAsync(StdoutDrainWait, token).ConfigureAwait(false); }
            catch (TimeoutException) { Interlocked.Exchange(ref _client, null)?.Dispose(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _failure.TrySetResult(null);
        _cancellation.Cancel();
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
        Interlocked.Exchange(ref _client, null)?.Dispose();
        try { _process.StandardInput.BaseStream.Close(); } catch (Exception) { }
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
        try { _process.WaitForExit(1500); } catch (Exception) { }
        try { _acceptTask.Wait(TimeSpan.FromMilliseconds(200)); } catch (Exception) { }
        try { _exitHandled.Wait(TimeSpan.FromMilliseconds(500)); } catch (Exception) { }
        try { _process.Dispose(); } catch (Exception) { }
        _cancellation.Dispose();
    }
}
