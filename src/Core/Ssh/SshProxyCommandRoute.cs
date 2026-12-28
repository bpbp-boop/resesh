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

    private readonly Process _process;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _acceptCancellation = new();
    private readonly Task _acceptTask;
    private readonly Task _stderrTask;
    private readonly Task<int> _exitTask;
    private readonly Task _exitHandled;
    private readonly object _stderrGate = new();
    private readonly StringBuilder _stderr = new();
    private TcpClient? _client;
    private volatile string? _failure;
    private int _disposed;

    private SshProxyCommandRoute(Process process, TcpListener listener)
    {
        _process = process;
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _stderrTask = DrainStderrAsync(process.StandardError.BaseStream);
        _exitTask = Task.Run(() =>
        {
            process.WaitForExit();
            return process.ExitCode;
        });
        _exitHandled = _exitTask.ContinueWith(task => OnProcessExited(task.Result), TaskScheduler.Default);
        _acceptTask = AcceptLoopAsync();
    }

    public string Host => Tunnel.Loopback;

    public int Port { get; }

    /// <summary>Why the command ended or could not start, once known.</summary>
    public string? Failure => _failure;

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
            using var client = await _listener.AcceptTcpClientAsync(_acceptCancellation.Token);
            if (Interlocked.CompareExchange(ref _client, client, null) is not null)
                return;
            _listener.Stop();
            using var streams = new LinkedStreams(client, _process);
            await streams.RunAsync(_acceptCancellation.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException or IOException)
        {
        }
    }

    /// <summary>Pumps bytes both ways between the SSH client and the command's pipes.</summary>
    private sealed class LinkedStreams : IDisposable
    {
        private readonly NetworkStream _clientStream;
        private readonly Stream _stdin;
        private readonly Stream _stdout;

        public LinkedStreams(TcpClient client, Process process)
        {
            _clientStream = client.GetStream();
            _stdin = process.StandardInput.BaseStream;
            _stdout = process.StandardOutput.BaseStream;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var toProcess = PumpAsync(_clientStream, _stdin, flush: true, deadline.Token);
            var toClient = PumpAsync(_stdout, _clientStream, flush: false, deadline.Token);
            await Task.WhenAny(toProcess, toClient);
            deadline.Cancel();
            try
            {
                await Task.WhenAll(toProcess, toClient).WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException
                or ObjectDisposedException or TimeoutException)
            {
            }
        }

        private static async Task PumpAsync(Stream source, Stream target, bool flush, CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken);
                if (read <= 0)
                    return;
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                if (flush)
                    await target.FlushAsync(cancellationToken);
            }
        }

        public void Dispose()
        {
            try { _stdin.Dispose(); } catch (ObjectDisposedException) { }
            try { _stdout.Dispose(); } catch (ObjectDisposedException) { }
            try { _clientStream.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task DrainStderrAsync(Stream stream)
    {
        var buffer = new byte[512];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer);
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

    private void OnProcessExited(int exitCode)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try { _stderrTask.Wait(TimeSpan.FromMilliseconds(200)); } catch (AggregateException) { }
        if (Volatile.Read(ref _disposed) != 0)
            return;
        string detail;
        lock (_stderrGate)
            detail = _stderr.ToString().Trim();
        _failure = $"The proxy command ended (exit code {exitCode})"
            + (detail.Length > 0 ? $": {detail}" : ".");
        Interlocked.Exchange(ref _client, null)?.Dispose();
        try { _acceptCancellation.Cancel(); } catch (ObjectDisposedException) { }
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _acceptCancellation.Cancel(); } catch (ObjectDisposedException) { }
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
        _acceptCancellation.Dispose();
    }
}
