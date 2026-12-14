using Resesh.Core.Backend;
using Resesh.Core.Ssh;

namespace Resesh.App.ViewModels;

/// <summary>Each transport owns its handshake. Only SSH may defer a prompt until
/// the tab has left the connecting state.</summary>
internal sealed record TabTransports(Func<bool, Task> Local, Func<bool, Task> Telnet,
    Func<bool, Task> Serial, Func<bool, Task<Func<Task>?>> Ssh);

/// <summary>Owns the successive attempts of one tab. A startup reader needs a
/// reply path before the UI has adopted its backend (notably for ConPTY).</summary>
internal sealed class TabConnection(TabViewModel tab) : IDisposable
{
    private volatile ITerminalBackend? _reader;
    private bool _disposed;
    public TerminalConnectionLifetime Current { get; private set; } = new();
    public ITerminalBackend? Backend { get; private set; }
    public SshTerminalSession? Ssh => Backend as SshTerminalSession;
    public (int Columns, int Rows, int PixelWidth, int PixelHeight) Size { get; set; }
    public bool IsConnecting { get; private set; }
    public bool CanStart => !_disposed && !IsConnecting && !tab.IsInert && tab.State != TabConnectionState.Connected;

    public async Task RunAsync(TabTransports transports, bool reconnect, Action prepare, Action finished)
    {
        if (!CanStart || !tab.BeginConnecting())
            return;
        IsConnecting = true;
        Func<Task>? followUp = null;
        try
        {
            Stop();
            Current = new TerminalConnectionLifetime();
            prepare();
            var target = tab.Session;
            if (target.IsLocal)
                await transports.Local(reconnect);
            else if (target.IsTelnet)
                await transports.Telnet(reconnect);
            else if (target.IsSerial)
                await transports.Serial(reconnect);
            else
                followUp = await transports.Ssh(reconnect);
        }
        finally
        {
            IsConnecting = false;
            finished();
        }
        if (followUp is not null)
            await followUp();
    }

    public void Follow(ITerminalBackend backend) => _reader = backend;
    public void Adopt(ITerminalBackend backend) => Backend = backend;
    public void Write(byte[] data) => (Backend ?? _reader)?.Write(data);

    public void Resize((int Columns, int Rows, int PixelWidth, int PixelHeight) size)
    {
        if (Backend is { } backend && Size != size &&
            backend.Resize(size.Columns, size.Rows, size.PixelWidth, size.PixelHeight))
            Size = size;
    }

    public bool End(TerminalConnectionLifetime attempt, bool exited = false, int? exitCode = null)
    {
        if (attempt != Current || attempt.Token.IsCancellationRequested)
            return false;
        _reader = null;
        if (exited)
            tab.MarkExited(exitCode);
        else
            tab.MarkDisconnected();
        return true;
    }

    public void Stop()
    {
        Current.Dispose();
        Backend = null;
        _reader = null;
        Size = default;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
