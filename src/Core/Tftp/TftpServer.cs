using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Resesh.Core.Tftp;

/// <summary>Settings for the built-in TFTP server.</summary>
public sealed record TftpServerOptions
{
    public IPAddress BindAddress { get; set; } = IPAddress.Any;

    /// <summary>UDP port; 0 asks the OS for a free port (used by tests).</summary>
    public int Port { get; set; } = 69;

    public string RootDirectory { get; set; } = "";

    public bool AllowUpload { get; set; } = true;

    public bool AllowOverwrite { get; set; }

    public string? LogPath { get; set; }

    public int TransferTimeoutSeconds { get; set; } = 3;

    public int MaxRetries { get; set; } = 5;

    /// <summary>Maximum number of overlapped requests/transfers before new requests get a busy error.</summary>
    public int MaxConcurrentTransfers { get; set; } = 32;
}

/// <summary>
/// Minimal RFC 1350 TFTP server with RFC 2348 block-size and RFC 2349 timeout/tsize
/// negotiation. Serves one folder for config backups and firmware loads from devices that
/// only speak TFTP. Transfers run on their own UDP sockets and can overlap.
/// </summary>
public sealed class TftpServer : IDisposable
{
    private const int OpRrq = 1, OpWrq = 2, OpData = 3, OpAck = 4, OpError = 5, OpOack = 6;
    private const int ErrUndefined = 0, ErrAccess = 2, ErrNotFound = 1, ErrIllegal = 4, ErrExists = 6, ErrOption = 8, ErrUnknownTid = 5;

    private readonly TftpServerOptions _options;
    private readonly string _root;
    private readonly string _rootWithSeparator;
    private readonly Action<string>? _log;
    private readonly object _logGate = new();
    private readonly object _transfersGate = new();
    private readonly HashSet<Task> _transfers = [];
    private readonly object _commitGate = new();
    private readonly int _maxConcurrentTransfers;
    private int _activeTransfers;
    private bool _stopping;
    private CancellationTokenSource? _cancellation;
    private Socket? _listener;
    private Task? _receiveLoop;

    public TftpServer(TftpServerOptions options, Action<string>? log = null)
    {
        _options = options;
        _root = Path.GetFullPath(string.IsNullOrWhiteSpace(options.RootDirectory) ? "." : options.RootDirectory);
        _rootWithSeparator = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;
        _maxConcurrentTransfers = Math.Max(1, options.MaxConcurrentTransfers);
        _log = log;
    }

    /// <summary>The bound UDP port (useful after starting with port 0).</summary>
    public int Port { get; private set; }

    public void Start()
    {
        if (_listener is not null)
            throw new InvalidOperationException("The TFTP server is already running.");
        if (!Directory.Exists(_root))
            throw new DirectoryNotFoundException($"The TFTP root folder does not exist: {_root}");
        lock (_commitGate)
            _stopping = false;
        var family = _options.BindAddress.AddressFamily;
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(_options.BindAddress, _options.Port));
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        _listener = socket;
        _cancellation = new CancellationTokenSource();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(socket, _cancellation.Token));
    }

    private async Task ReceiveLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        EndPoint any = listener.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await listener.ReceiveFromAsync(buffer, SocketFlags.None, any, cancellationToken);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }
            if (received.RemoteEndPoint is not IPEndPoint remote)
                continue;
            if (Interlocked.Increment(ref _activeTransfers) > _maxConcurrentTransfers)
            {
                Interlocked.Decrement(ref _activeTransfers);
                _ = RejectBusyAsync(remote, cancellationToken);
                continue;
            }
            byte[] packet;
            Task transfer;
            try
            {
                packet = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                transfer = Task.Run(() => HandleRequestAsync(packet, remote, cancellationToken), CancellationToken.None);
            }
            catch
            {
                Interlocked.Decrement(ref _activeTransfers);
                throw;
            }
            lock (_transfersGate)
                _transfers.Add(transfer);
            _ = transfer.ContinueWith(completed =>
            {
                lock (_transfersGate)
                    _transfers.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task RejectBusyAsync(IPEndPoint client, CancellationToken cancellationToken)
    {
        try
        {
            await SendErrorOnNewSocketAsync(client, ErrUndefined, "Server busy.", cancellationToken);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task HandleRequestAsync(byte[] packet, IPEndPoint client, CancellationToken cancellationToken)
    {
        try
        {
            await HandleRequestCoreAsync(packet, client, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _activeTransfers);
        }
    }

    private async Task HandleRequestCoreAsync(byte[] packet, IPEndPoint client, CancellationToken cancellationToken)
    {
        if (packet.Length < 4)
            return;
        var opcode = BinaryPrimitives.ReadUInt16BigEndian(packet);
        var offset = 2;
        var fileName = ReadCString(packet, ref offset);
        var mode = ReadCString(packet, ref offset);
        if (fileName is null || mode is null)
            return;
        if (opcode is not (OpRrq or OpWrq))
        {
            await SendErrorOnNewSocketAsync(client, ErrIllegal, "Only RRQ and WRQ are supported.", cancellationToken);
            return;
        }
        if (!mode.Equals("octet", StringComparison.OrdinalIgnoreCase))
        {
            await SendErrorOnNewSocketAsync(client, ErrIllegal, "Only octet mode is supported.", cancellationToken);
            return;
        }
        if (!TryParseOptions(packet, offset, out var options, out var optionError))
        {
            await SendErrorOnNewSocketAsync(client, ErrOption, optionError, cancellationToken);
            return;
        }
        if (!TryResolvePath(fileName, out var path))
        {
            await SendErrorOnNewSocketAsync(client, ErrAccess, "Access violation.", cancellationToken);
            Log(opcode == OpRrq ? "download" : "upload", fileName, client, 0, false, "path refused");
            return;
        }
        try
        {
            if (opcode == OpRrq)
                await ServeReadAsync(path, fileName, client, options, cancellationToken);
            else
                await ServeWriteAsync(path, fileName, client, options, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SocketException
            or OperationCanceledException or ObjectDisposedException)
        {
            Log(opcode == OpRrq ? "download" : "upload", fileName, client, 0, false, exception.Message);
        }
    }

    private async Task ServeReadAsync(string path, string fileName, IPEndPoint client,
        TransferOptions options, CancellationToken cancellationToken)
    {
        if (!TryResolvePath(fileName, out _))
        {
            await SendErrorOnNewSocketAsync(client, ErrAccess, "Access violation.", cancellationToken);
            Log("download", fileName, client, 0, false, "path refused");
            return;
        }
        if (!File.Exists(path))
        {
            await SendErrorOnNewSocketAsync(client, ErrNotFound, "File not found.", cancellationToken);
            Log("download", fileName, client, 0, false, "file not found");
            return;
        }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        using var transfer = CreateTransferSocket();
        var negotiation = await NegotiateAsync(transfer, client, options, file.Length, isWrite: false, cancellationToken);
        if (!negotiation.Accepted)
            return;
        var blockSize = options.BlockSize;
        var data = new byte[blockSize];
        var block = (ushort)1;
        long sentTotal = 0;
        var previousAck = (ushort)0;
        var eof = false;
        while (!eof)
        {
            var read = await file.ReadAsync(data.AsMemory(0, blockSize), cancellationToken);
            eof = read < blockSize;
            var packet = new byte[4 + read];
            BinaryPrimitives.WriteUInt16BigEndian(packet, OpData);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), block);
            data.AsSpan(0, read).CopyTo(packet.AsSpan(4));
            if (!await SendDataAndWaitForAckAsync(transfer, client, packet, block, previousAck, options, cancellationToken))
            {
                Log("download", fileName, client, sentTotal, false, "no acknowledgment");
                return;
            }
            sentTotal += read;
            previousAck = block;
            block = unchecked((ushort)(block + 1));
        }
        Log("download", fileName, client, sentTotal, true);
    }

    private async Task ServeWriteAsync(string path, string fileName, IPEndPoint client,
        TransferOptions options, CancellationToken cancellationToken)
    {
        if (!TryResolvePath(fileName, out _))
        {
            await SendErrorOnNewSocketAsync(client, ErrAccess, "Access violation.", cancellationToken);
            Log("upload", fileName, client, 0, false, "path refused");
            return;
        }
        if (!_options.AllowUpload)
        {
            await SendErrorOnNewSocketAsync(client, ErrAccess, "Uploads are disabled.", cancellationToken);
            Log("upload", fileName, client, 0, false, "uploads disabled");
            return;
        }
        if (File.Exists(path) && !_options.AllowOverwrite)
        {
            await SendErrorOnNewSocketAsync(client, ErrExists, "File already exists.", cancellationToken);
            Log("upload", fileName, client, 0, false, "file exists");
            return;
        }
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            await SendErrorOnNewSocketAsync(client, ErrNotFound, "Folder not found.", cancellationToken);
            Log("upload", fileName, client, 0, false, "folder not found");
            return;
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tftp";
        FileStream? file = null;
        using var transfer = CreateTransferSocket();
        try
        {
            file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            var negotiation = await NegotiateAsync(transfer, client, options, options.TransmitSize, isWrite: true, cancellationToken);
            if (!negotiation.Accepted)
                return;
            var initialResponse = negotiation.Response ?? AckPacket(0);
            var blockSize = options.BlockSize;
            var buffer = new byte[65536];
            var expected = (ushort)1;
            var lastAck = (ushort)0;
            var firstBlockReceived = false;
            ushort finalBlock = 0;
            long receivedTotal = 0;
            var retries = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var received = await ReceiveWithTimeoutAsync(transfer, buffer, client,
                    TimeSpan.FromSeconds(options.TimeoutSeconds), cancellationToken);
                if (received is null)
                {
                    if (++retries > _options.MaxRetries)
                    {
                        Log("upload", fileName, client, receivedTotal, false, "timeout");
                        return;
                    }
                    var retryResponse = firstBlockReceived ? AckPacket(lastAck) : initialResponse;
                    await SendAsync(transfer, retryResponse, client, cancellationToken);
                    continue;
                }
                retries = 0;
                var result = received.Value;
                if (result.RemoteEndPoint is not IPEndPoint remote)
                    continue;
                if (!remote.Equals(client))
                {
                    var unknown = new IPEndPoint(remote.Address, remote.Port);
                    await SendErrorAsync(transfer, unknown, ErrUnknownTid, "Unknown transfer ID.", cancellationToken);
                    continue;
                }
                var packet = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
                if (packet.Length < 4)
                    continue;
                var opcode = BinaryPrimitives.ReadUInt16BigEndian(packet);
                if (opcode == OpError)
                    return;
                if (opcode != OpData)
                    continue;
                var block = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
                var payloadLength = packet.Length - 4;
                if (block == expected)
                {
                    await file.WriteAsync(packet.AsMemory(4), cancellationToken);
                    receivedTotal += payloadLength;
                    firstBlockReceived = true;
                    if (payloadLength < blockSize)
                    {
                        finalBlock = block;
                        break;
                    }
                    lastAck = block;
                    await SendAckAsync(transfer, client, block, cancellationToken);
                    expected = unchecked((ushort)(expected + 1));
                }
                else if (block == unchecked((ushort)(expected - 1)))
                {
                    // The previous ACK was lost; acknowledge the duplicate without writing it twice.
                    await SendAckAsync(transfer, client, block, cancellationToken);
                }
            }
            await file.DisposeAsync();
            file = null;
            if (!_options.AllowOverwrite && File.Exists(path))
            {
                await SendErrorAsync(transfer, client, ErrExists, "File already exists.", cancellationToken);
                Log("upload", fileName, client, receivedTotal, false, "file exists");
                return;
            }
            if (!IsContainedWithoutReparse(path))
                throw new IOException("Access violation.");
            bool stopped;
            lock (_commitGate)
            {
                stopped = _stopping || cancellationToken.IsCancellationRequested;
                if (!stopped)
                    File.Move(temporary, path, _options.AllowOverwrite);
            }
            if (stopped)
            {
                Log("upload", fileName, client, receivedTotal, false, "server stopped");
                return;
            }
            await SendAckAsync(transfer, client, finalBlock, cancellationToken);
            Log("upload", fileName, client, receivedTotal, true);
            await DallyAfterFinalAckAsync(transfer, client, finalBlock, options, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SocketException
            or OperationCanceledException or ObjectDisposedException)
        {
            Log("upload", fileName, client, 0, false, exception.Message);
        }
        finally
        {
            if (file is not null)
                await file.DisposeAsync();
            try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>After acknowledging the final block, keep the transfer socket open for a fixed
    /// deadline so a client whose final ACK was lost can retransmit the final DATA and receive
    /// another ACK. Retransmits never re-commit the file or log another result.</summary>
    private async Task DallyAfterFinalAckAsync(Socket transfer, IPEndPoint client, ushort finalBlock,
        TransferOptions options, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + Math.Clamp(options.TimeoutSeconds * 2, 1, 30) * 1000L;
        var buffer = new byte[1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                    return;
                var received = await ReceiveWithTimeoutAsync(transfer, buffer, client,
                    TimeSpan.FromMilliseconds(remaining), cancellationToken);
                if (received is null)
                    return;
                var result = received.Value;
                if (result.ReceivedBytes < 4 || result.RemoteEndPoint is not IPEndPoint remote)
                    continue;
                if (!remote.Equals(client))
                {
                    await SendErrorAsync(transfer, remote, ErrUnknownTid, "Unknown transfer ID.", cancellationToken);
                    continue;
                }
                var opcode = BinaryPrimitives.ReadUInt16BigEndian(buffer);
                if (opcode == OpError)
                    return;
                if (opcode != OpData)
                    continue;
                if (BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2)) == finalBlock)
                    await SendAckAsync(transfer, client, finalBlock, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException
            or ObjectDisposedException or IOException)
        {
        }
    }

    private async Task<Negotiation> NegotiateAsync(Socket transfer, IPEndPoint client, TransferOptions options,
        long size, bool isWrite, CancellationToken cancellationToken)
    {
        var hasOack = options.BlockSizeRequested || options.TimeoutRequested || options.TransmitSizeRequested;
        if (!hasOack)
        {
            if (!isWrite)
                return new Negotiation(true, null);
            var ack = AckPacket(0);
            await SendAsync(transfer, ack, client, cancellationToken);
            return new Negotiation(true, ack);
        }
        var response = new List<byte> { 0, OpOack };
        if (options.BlockSizeRequested)
            AddOption(response, "blksize", options.BlockSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (options.TimeoutRequested)
            AddOption(response, "timeout", options.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (options.TransmitSizeRequested)
            AddOption(response, "tsize", (isWrite ? options.TransmitSize : size).ToString(System.Globalization.CultureInfo.InvariantCulture));
        var responseBytes = response.ToArray();
        await SendAsync(transfer, responseBytes, client, cancellationToken);
        if (isWrite)
            return new Negotiation(true, responseBytes);
        // RRQ waits for ACK of block 0 after OACK.
        var buffer = new byte[1024];
        for (var attempt = 0; attempt <= _options.MaxRetries; attempt++)
        {
            var received = await ReceiveWithTimeoutAsync(transfer, buffer, client,
                TimeSpan.FromSeconds(options.TimeoutSeconds), cancellationToken);
            if (received is null)
            {
                await SendAsync(transfer, responseBytes, client, cancellationToken);
                continue;
            }
            var result = received.Value;
            if (result.ReceivedBytes < 4 || result.RemoteEndPoint is not IPEndPoint remote || !remote.Equals(client))
                continue;
            var opcode = BinaryPrimitives.ReadUInt16BigEndian(buffer);
            if (opcode == OpError)
                return new Negotiation(false, null);
            if (opcode == OpAck && BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2)) == 0)
                return new Negotiation(true, null);
        }
        return new Negotiation(false, null);
    }

    private async Task<bool> SendDataAndWaitForAckAsync(Socket transfer, IPEndPoint client, byte[] packet,
        ushort block, ushort previousBlock, TransferOptions options, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        for (var attempt = 0; attempt <= _options.MaxRetries; attempt++)
        {
            await SendAsync(transfer, packet, client, cancellationToken);
            while (true)
            {
                var received = await ReceiveWithTimeoutAsync(transfer, buffer, client,
                    TimeSpan.FromSeconds(options.TimeoutSeconds), cancellationToken);
                if (received is null)
                    break;
                var result = received.Value;
                if (result.ReceivedBytes < 4 || result.RemoteEndPoint is not IPEndPoint remote)
                    continue;
                if (!remote.Equals(client))
                {
                    await SendErrorAsync(transfer, remote, ErrUnknownTid, "Unknown transfer ID.", cancellationToken);
                    continue;
                }
                var opcode = BinaryPrimitives.ReadUInt16BigEndian(buffer);
                if (opcode == OpError)
                    return false;
                if (opcode != OpAck)
                    continue;
                var ack = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
                if (ack == block)
                    return true;
                if (ack != previousBlock)
                    continue;
            }
        }
        return false;
    }

    private async Task SendAckAsync(Socket socket, IPEndPoint client, ushort block, CancellationToken cancellationToken) =>
        await SendAsync(socket, AckPacket(block), client, cancellationToken);

    private static byte[] AckPacket(ushort block)
    {
        var packet = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(packet, OpAck);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), block);
        return packet;
    }

    /// <summary>Receives one datagram with a per-attempt timeout token. The timed-out receive
    /// is cancelled and settled before the caller retries, so no old wait can steal a retransmit.</summary>
    private static async Task<SocketReceiveFromResult?> ReceiveWithTimeoutAsync(Socket socket, Memory<byte> buffer,
        EndPoint remote, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(timeout);
        try
        {
            var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, attempt.Token);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task SendAsync(Socket socket, byte[] packet, IPEndPoint endpoint, CancellationToken cancellationToken) =>
        await socket.SendToAsync(packet, SocketFlags.None, endpoint, cancellationToken);

    private static async Task SendErrorAsync(Socket socket, IPEndPoint endpoint, int code, string message,
        CancellationToken cancellationToken)
    {
        var text = Encoding.ASCII.GetBytes(message);
        var packet = new byte[4 + text.Length + 1];
        BinaryPrimitives.WriteUInt16BigEndian(packet, OpError);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)code);
        text.CopyTo(packet.AsSpan(4));
        await SendAsync(socket, packet, endpoint, cancellationToken);
    }

    private async Task SendErrorOnNewSocketAsync(IPEndPoint client, int code, string message, CancellationToken cancellationToken)
    {
        using var socket = CreateTransferSocket();
        await SendErrorAsync(socket, client, code, message, cancellationToken);
    }

    private Socket CreateTransferSocket()
    {
        var family = _options.BindAddress.AddressFamily;
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(_options.BindAddress, 0));
        return socket;
    }

    private static string? ReadCString(byte[] packet, ref int offset)
    {
        if (offset >= packet.Length)
            return null;
        var end = Array.IndexOf(packet, (byte)0, offset);
        if (end < 0)
            return null;
        var text = Encoding.ASCII.GetString(packet, offset, end - offset);
        offset = end + 1;
        return text;
    }

    private bool TryParseOptions(byte[] packet, int offset, out TransferOptions options, out string error)
    {
        options = new TransferOptions
        {
            BlockSize = 512,
            TimeoutSeconds = _options.TransferTimeoutSeconds,
        };
        error = "";
        while (offset < packet.Length)
        {
            var name = ReadCString(packet, ref offset);
            if (name is null)
                break;
            var value = ReadCString(packet, ref offset);
            if (value is null)
                break;
            switch (name.ToLowerInvariant())
            {
                case "blksize":
                    if (!int.TryParse(value, out var blockSize) || blockSize is < 8 or > 65464)
                    {
                        error = "Invalid blksize option.";
                        return false;
                    }
                    options.BlockSize = blockSize;
                    options.BlockSizeRequested = true;
                    break;
                case "timeout":
                    if (!int.TryParse(value, out var timeout) || timeout is < 1 or > 255)
                    {
                        error = "Invalid timeout option.";
                        return false;
                    }
                    options.TimeoutSeconds = timeout;
                    options.TimeoutRequested = true;
                    break;
                case "tsize":
                    if (!long.TryParse(value, out var size) || size < 0)
                    {
                        error = "Invalid tsize option.";
                        return false;
                    }
                    options.TransmitSize = size;
                    options.TransmitSizeRequested = true;
                    break;
            }
        }
        return true;
    }

    private bool TryResolvePath(string fileName, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOf('\0') >= 0)
            return false;
        var normalized = fileName.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            return false;
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".."))
            return false;
        var candidate = Path.GetFullPath(Path.Combine(_root, string.Join(Path.DirectorySeparatorChar, parts)));
        if (!candidate.StartsWith(_rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!IsContainedWithoutReparse(candidate))
            return false;
        path = candidate;
        return true;
    }

    /// <summary>Lexical containment is not enough: a junction or symlink below the root can
    /// redirect an open or a temporary file outside it. Reject any reparse-point component
    /// on the path from the root to the target.</summary>
    private bool IsContainedWithoutReparse(string candidate)
    {
        try
        {
            if (!candidate.StartsWith(_rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                return false;
            var relative = candidate[_rootWithSeparator.Length..];
            var current = _root;
            foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void AddOption(List<byte> packet, string name, string value)
    {
        packet.AddRange(Encoding.ASCII.GetBytes(name));
        packet.Add(0);
        packet.AddRange(Encoding.ASCII.GetBytes(value));
        packet.Add(0);
    }

    private void Log(string operation, string fileName, IPEndPoint client, long bytes, bool success, string? detail = null)
    {
        var safeName = EscapeForLog(fileName);
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {client.Address}:{client.Port} {operation} {safeName} {bytes} bytes {(success ? "ok" : "failed")}"
            + (detail is null ? "" : $" ({EscapeForLog(detail)})");
        lock (_logGate)
        {
            if (!string.IsNullOrWhiteSpace(_options.LogPath))
            {
                try
                {
                    var directory = Path.GetDirectoryName(_options.LogPath);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);
                    File.AppendAllText(_options.LogPath, line + Environment.NewLine);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            _log?.Invoke(line);
        }
    }

    private static string EscapeForLog(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\r' or '\n' or '\t' || char.IsControl(c))
                builder.Append($"\\x{(int)c:X2}");
            else
                builder.Append(c);
        }
        return builder.ToString();
    }

    public void Stop()
    {
        CancellationTokenSource? cancellation;
        lock (_commitGate)
        {
            _stopping = true;
            cancellation = Interlocked.Exchange(ref _cancellation, null);
        }
        cancellation?.Cancel();
        Interlocked.Exchange(ref _listener, null)?.Dispose();
        try { _receiveLoop?.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        _receiveLoop = null;
        Task[] pending;
        lock (_transfersGate)
            pending = [.. _transfers];
        try { Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        cancellation?.Dispose();
    }

    public void Dispose() => Stop();

    private sealed record Negotiation(bool Accepted, byte[]? Response);

    private sealed class TransferOptions
    {
        public int BlockSize { get; set; } = 512;
        public int TimeoutSeconds { get; set; } = 3;
        public long TransmitSize { get; set; }
        public bool BlockSizeRequested { get; set; }
        public bool TimeoutRequested { get; set; }
        public bool TransmitSizeRequested { get; set; }
    }

}
