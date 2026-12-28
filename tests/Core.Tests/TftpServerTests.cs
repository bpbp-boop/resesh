using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Resesh.Core.Tftp;

namespace Resesh.Core.Tests;

public sealed class TftpServerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tftp-tests").FullName;
    private TftpServer? _server;

    public void Dispose()
    {
        _server?.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private TftpServer Start(Action<string>? log = null, bool allowUpload = true, bool allowOverwrite = false)
    {
        _server = new TftpServer(new TftpServerOptions
        {
            BindAddress = IPAddress.Loopback,
            Port = 0,
            RootDirectory = _root,
            AllowUpload = allowUpload,
            AllowOverwrite = allowOverwrite,
            TransferTimeoutSeconds = 1,
            MaxRetries = 2,
            LogPath = Path.Combine(_root, "tftp.log"),
        }, log);
        _server.Start();
        return _server;
    }

    [Fact]
    public async Task DownloadNegotiatesBlockSizeTimeoutAndTsize()
    {
        var content = Enumerable.Range(0, 1300).Select(i => (byte)(i % 251)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_root, "firmware.bin"), content);
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Start(line =>
        {
            if (line.Contains("download firmware.bin 1300 bytes ok", StringComparison.Ordinal))
                logged.TrySetResult();
        });
        using var client = new TftpClient(server.Port);

        var response = await client.Request(1, "firmware.bin", "octet", "blksize", "512", "timeout", "2", "tsize", "0");
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(response));
        var options = ParseOptions(response.AsSpan(2));
        Assert.Equal("512", options["blksize"]);
        Assert.Equal("2", options["timeout"]);
        Assert.Equal("1300", options["tsize"]);
        await client.SendAck(0);

        var received = new List<byte>();
        ushort expected = 1;
        while (true)
        {
            var packet = await client.Receive();
            Assert.Equal(3, BinaryPrimitives.ReadUInt16BigEndian(packet));
            Assert.Equal(expected, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
            var payload = packet.AsSpan(4).ToArray();
            received.AddRange(payload);
            await client.SendAck(expected);
            if (payload.Length < 512)
                break;
            expected++;
        }
        Assert.Equal(content, received);
        await logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("download firmware.bin 1300 bytes ok", File.ReadAllText(Path.Combine(_root, "tftp.log")));
    }

    [Fact]
    public async Task WriteRetransmitsOackUntilFirstDataBlockArrives()
    {
        var server = Start();
        using var client = new TftpClient(server.Port);
        var content = "retry"u8.ToArray();

        var first = await client.Request(2, "retry.cfg", "octet", "blksize", "512", "tsize", content.Length.ToString());
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(first));

        var retransmitted = await client.Receive();
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(retransmitted));
        Assert.Equal(first, retransmitted);

        await client.SendData(1, content);
        var ack = await client.Receive();
        Assert.Equal(4, BinaryPrimitives.ReadUInt16BigEndian(ack));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(ack.AsSpan(2)));
        await WaitFor(() => File.Exists(Path.Combine(_root, "retry.cfg")));
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_root, "retry.cfg")));
    }

    [Fact]
    public async Task UploadWritesTheFileAndRejectsOverwriteWhenDisabled()
    {
        var logs = new List<string>();
        var server = Start(logs.Add);
        using var client = new TftpClient(server.Port);
        var content = Encoding.UTF8.GetBytes("router configuration\n");

        var oack = await client.Request(2, "backup.cfg", "octet", "blksize", "1024", "tsize", content.Length.ToString());
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(oack));
        await client.SendData(1, content);
        var ack = await client.Receive();
        Assert.Equal(4, BinaryPrimitives.ReadUInt16BigEndian(ack));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(ack.AsSpan(2)));
        await WaitFor(() => File.Exists(Path.Combine(_root, "backup.cfg")));
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_root, "backup.cfg")));

        using var second = new TftpClient(server.Port);
        var error = await second.Request(2, "backup.cfg", "octet");
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(error));
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(error.AsSpan(2)));
        await WaitFor(() => logs.Any(line => line.Contains("upload backup.cfg 21 bytes ok", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task StopCancelsPendingUploadWithoutPublishingFile()
    {
        var server = Start();
        using var client = new TftpClient(server.Port);
        var oack = await client.Request(2, "late.cfg", "octet", "blksize", "512");
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(oack));

        await Task.Run(server.Stop).WaitAsync(TimeSpan.FromSeconds(3));
        await client.SendData(1, "late"u8.ToArray());
        await Task.Delay(100);

        Assert.False(File.Exists(Path.Combine(_root, "late.cfg")));
    }

    [Fact]
    public async Task RefusedPathEscapesControlCharactersInTheTransferLog()
    {
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Start(line =>
        {
            if (line.Contains("path refused", StringComparison.Ordinal))
                logged.TrySetResult();
        });
        using var client = new TftpClient(server.Port);

        var error = await client.Request(2, "../bad\ninjected", "octet");
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(error));
        await logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var log = File.ReadAllText(Path.Combine(_root, "tftp.log"));
        Assert.Contains(@"../bad\x0Ainjected", log);
        Assert.DoesNotContain("../bad\ninjected", log);
    }

    [Fact]
    public async Task UploadsCanBeDisabledAndPathTraversalIsRefused()
    {
        var server = Start(allowUpload: false);
        using (var client = new TftpClient(server.Port))
        {
            var error = await client.Request(2, "new.cfg", "octet");
            Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(error));
            Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(error.AsSpan(2)));
        }
        _server!.Dispose();
        _server = null;

        var uploadServer = Start();
        using var traversal = new TftpClient(uploadServer.Port);
        var refused = await traversal.Request(2, "../outside.cfg", "octet");
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(refused));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(refused.AsSpan(2)));
    }

    private static Dictionary<string, string> ParseOptions(ReadOnlySpan<byte> payload)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < payload.Length)
        {
            var nameEnd = payload[index..].IndexOf((byte)0);
            if (nameEnd < 0)
                break;
            var name = Encoding.ASCII.GetString(payload.Slice(index, nameEnd));
            index += nameEnd + 1;
            var valueEnd = payload[index..].IndexOf((byte)0);
            if (valueEnd < 0)
                break;
            result[name] = Encoding.ASCII.GetString(payload.Slice(index, valueEnd));
            index += valueEnd + 1;
        }
        return result;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    private sealed class TftpClient : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly EndPoint _server;
        private EndPoint _peer;

        public TftpClient(int port)
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _socket.ReceiveTimeout = 3000;
            _server = _peer = new IPEndPoint(IPAddress.Loopback, port);
        }

        public async Task<byte[]> Request(ushort opcode, string name, string mode, params string[] options)
        {
            var packet = new List<byte>();
            packet.Add((byte)(opcode >> 8));
            packet.Add((byte)opcode);
            packet.AddRange(Encoding.ASCII.GetBytes(name));
            packet.Add(0);
            packet.AddRange(Encoding.ASCII.GetBytes(mode));
            packet.Add(0);
            for (var index = 0; index + 1 < options.Length; index += 2)
            {
                packet.AddRange(Encoding.ASCII.GetBytes(options[index]));
                packet.Add(0);
                packet.AddRange(Encoding.ASCII.GetBytes(options[index + 1]));
                packet.Add(0);
            }
            await _socket.SendToAsync(packet.ToArray(), SocketFlags.None, _server);
            return await Receive();
        }

        public async Task<byte[]> Receive()
        {
            var buffer = new byte[65536];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, _peer, timeout.Token);
            _peer = result.RemoteEndPoint;
            return buffer.AsSpan(0, result.ReceivedBytes).ToArray();
        }

        public Task SendAck(ushort block) => Send(4, block, []);
        public Task SendData(ushort block, byte[] payload) => Send(3, block, payload);

        private Task Send(ushort opcode, ushort block, byte[] payload)
        {
            var packet = new byte[4 + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(packet, opcode);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), block);
            payload.CopyTo(packet.AsSpan(4));
            return _socket.SendToAsync(packet, SocketFlags.None, _peer);
        }

        public void Dispose() => _socket.Dispose();
    }
}
