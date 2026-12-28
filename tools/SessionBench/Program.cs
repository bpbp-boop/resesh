using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Resesh.Core.History;
using Resesh.Core.NetworkDevices;
using Resesh.Core.Telnet;
using Resesh.Terminal.Native;

// Build the x64 app first. This measures live backends and native terminal buffers,
// excluding WinUI, Direct2D surfaces, and any external network or SSH handshake.
if (GhosttyNative.TryLoad() is { } error)
    throw new InvalidOperationException(error);

string? jsonPath = null;
for (var i = 0; i < args.Length - 1; i++)
    if (args[i] == "--json") jsonPath = args[i + 1];

const int count = 100;
var line = Encoding.UTF8.GetBytes("2026-12-14 08:00:00 INFO interface ethernet1 link up 10000 Mbps\r\n");
var payload = Enumerable.Range(0, 512).SelectMany(_ => line).ToArray();
using var process = Process.GetCurrentProcess();
var memorySamples = new Dictionary<string, (double PrivateMiB, double WorkingSetMiB)>();
double connectMs = 0, throughputMiBps = 0, historyWriteSec = 0, historySizeMiB = 0;
var queryMetrics = new List<(string Term, int Hits, double MedianMs, double P95Ms)>();

void Memory(string phase)
{
    process.Refresh();
    var priv = process.PrivateMemorySize64 / 1048576.0;
    var ws = process.WorkingSet64 / 1048576.0;
    memorySamples[phase] = (Math.Round(priv, 1), Math.Round(ws, 1));
    Console.WriteLine($"{phase}: private {priv:F1} MiB, working set {ws:F1} MiB");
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
    connectMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
    Console.WriteLine($"{sessions.Count(s => s.Backend.IsConnected)} sessions connected in {connectMs:F0} ms");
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
    throughputMiBps = Math.Round(count * bytes / 1048576.0 / clock.Elapsed.TotalSeconds, 2);
    Console.WriteLine($"{count * bytes / 1048576.0:F1} MiB through Telnet, VT and commit watchers at {throughputMiBps:F1} MiB/s");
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
    historyWriteSec = Math.Round(clock.Elapsed.TotalSeconds, 2);
    historySizeMiB = Math.Round(history.SizeOnDisk() / 1048576.0, 2);
    Console.WriteLine($"20,000 entries in {historyWriteSec:F2}s, {historySizeMiB:F1} MiB");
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
        queryMetrics.Add((term, result.TotalMatches, Math.Round(samples[10], 2), Math.Round(samples[19], 2)));
        Console.WriteLine($"{term} ({result.TotalMatches} hits) median {samples[10]:F2} ms, p95 {samples[19]:F2} ms");
    }
    Memory("After history");
}
finally
{
    history.Clear();
    directory.Delete();
}

if (jsonPath is not null)
{
    var dir = Path.GetDirectoryName(jsonPath);
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    using var stream = File.Create(jsonPath);
    using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
    writer.WriteStartObject();
    writer.WriteNumber("sessions", count);
    writer.WriteNumber("connect_ms", connectMs);
    writer.WriteNumber("throughput_mib_s", throughputMiBps);
    writer.WriteNumber("history_write_s", historyWriteSec);
    writer.WriteNumber("history_size_mib", historySizeMiB);
    writer.WriteStartObject("memory_mib");
    foreach (var (phase, (priv, ws)) in memorySamples)
    {
        writer.WriteStartObject(phase);
        writer.WriteNumber("private", priv);
        writer.WriteNumber("working_set", ws);
        writer.WriteEndObject();
    }
    writer.WriteEndObject();
    writer.WriteStartArray("queries");
    foreach (var (term, hits, med, p95) in queryMetrics)
    {
        writer.WriteStartObject();
        writer.WriteString("term", term);
        writer.WriteNumber("hits", hits);
        writer.WriteNumber("median_ms", med);
        writer.WriteNumber("p95_ms", p95);
        writer.WriteEndObject();
    }
    writer.WriteEndArray();
    writer.WriteEndObject();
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
