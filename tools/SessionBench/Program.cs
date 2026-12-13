using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Resesh.Core.History;
using Resesh.Core.NetworkDevices;
using Resesh.Core.Telnet;
using Resesh.Terminal.Native;

// Build the x64 app first. This measures live backends and native terminal buffers,
// excluding WinUI, Direct2D surfaces, and any external network or SSH handshake.
if (GhosttyNative.TryLoad() is { } error)
    throw new InvalidOperationException(error);

const int count = 100;
var line = Encoding.UTF8.GetBytes("2026-12-14 08:00:00 INFO interface ethernet1 link up 10000 Mbps\r\n");
var payload = Enumerable.Range(0, 512).SelectMany(_ => line).ToArray();
using var process = Process.GetCurrentProcess();
void Memory(string phase)
{
    process.Refresh();
    Console.WriteLine($"{phase}: private {process.PrivateMemorySize64 / 1048576.0:F1} MiB, working set {process.WorkingSet64 / 1048576.0:F1} MiB");
}

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
var sessions = new List<Channel>();
Memory("Baseline");
try
{
    var clock = Stopwatch.StartNew();
    for (var i = 0; i < count; i++)
    {
        var channel = new Channel();
        sessions.Add(channel);
        channel.Backend.Connect("127.0.0.1", port, "xterm", 120, 36);
        channel.Peer = listener.AcceptTcpClient();
    }
    Console.WriteLine($"{sessions.Count(s => s.Backend.IsConnected)} sessions connected in {clock.Elapsed.TotalMilliseconds:F0} ms");
    Memory("Connected");
    const int batches = 32;
    var bytes = batches * payload.Length;
    clock.Restart();
    Parallel.ForEach(sessions, session =>
    {
        var stream = session.Peer!.GetStream();
        stream.WriteTimeout = 15000;
        for (var batch = 0; batch < batches; batch++)
            stream.Write(payload);
    });
    while (sessions.Any(s => s.Bytes < bytes))
    {
        if (clock.Elapsed > TimeSpan.FromSeconds(60))
            throw new TimeoutException("Incomplete output");
        Thread.Sleep(1);
    }
    Console.WriteLine($"{count * bytes / 1048576.0:F1} MiB through Telnet, VT and commit watchers at {count * bytes / 1048576.0 / clock.Elapsed.TotalSeconds:F1} MiB/s");
    Memory("After output");
}
finally
{
    foreach (var session in sessions)
        session.Dispose();
}
var directory = Directory.CreateTempSubdirectory("resesh-bench-");
var history = new CommandHistoryStore(directory.FullName);
try
{
    var clock = Stopwatch.StartNew();
    var start = DateTimeOffset.UtcNow;
    for (var i = 0; i < 20000; i++)
        history.Append(new CommandHistoryEntry
        {
            Target = $"edge-{i % count}", Command = "show interfaces", StartedAt = start.AddSeconds(i),
            Output = $"ethernet{i} {(i % 101 == 0 ? "down" : "up")} 10000 Mbps {i * 11} packets",
        });
    Console.WriteLine($"20,000 entries in {clock.Elapsed.TotalSeconds:F2}s, {history.SizeOnDisk() / 1048576.0:F1} MiB");
    foreach (var term in new[] { "down", "up", "host:edge-12" })
    {
        var query = new CommandHistoryQuery { Text = term };
        var result = history.Search(query);
        var samples = new List<double>();
        for (var i = 0; i < 21; i++)
        {
            clock.Restart();
            history.Search(query);
            samples.Add(clock.Elapsed.TotalMilliseconds);
        }
        samples.Sort();
        Console.WriteLine($"{term} ({result.TotalMatches} hits) median {samples[10]:F2} ms, p95 {samples[19]:F2} ms");
    }
    Memory("After history");
}
finally
{
    history.Clear();
    directory.Delete();
}

sealed unsafe class Channel : IDisposable
{
    private readonly CommitConfirmedWatcher _watcher = new();
    private nint _terminal = GhosttyNative.rvt_new(120, 36, 10000, null, 0);
    private int _bytes;
    private readonly Lock _gate = new();
    public int Bytes => Volatile.Read(ref _bytes);
    public TelnetTerminalSession Backend { get; } = new();
    public TcpClient? Peer { get; set; }

    public Channel()
    {
        if (_terminal == 0)
            throw new InvalidOperationException("Native terminal creation failed");
        Backend.OutputReceived += data =>
        {
            lock (_gate)
            {
                if (_terminal == 0)
                    return;
                fixed (byte* input = data)
                    GhosttyNative.rvt_write(_terminal, input, (nuint)data.Length);
                _watcher.Feed(data);
                Interlocked.Add(ref _bytes, data.Length);
            }
        };
    }

    public void Dispose()
    {
        Backend.Dispose();
        Peer?.Dispose();
        lock (_gate)
        {
            GhosttyNative.rvt_free(_terminal);
            _terminal = 0;
        }
    }
}
