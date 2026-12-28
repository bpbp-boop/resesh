using System.Text;

namespace Resesh.Core.Input;

/// <summary>Waits for a prompt string in a connection's output while a paced paste sends its
/// lines one at a time. The reader thread feeds output; the paste task waits with a timeout.</summary>
public sealed class PastePromptWaiter
{
    private readonly byte[] _expect;
    private readonly int[] _expectPrefix;
    private readonly object _gate = new();
    private TaskCompletionSource<bool>? _waiter;
    private bool _matched;
    private int _expectState;

    // The command echo to drop for the current line, as a KMP matcher. Pending bytes are a
    // prefix of the echo that has not been ruled out as its start; they are held briefly so
    // a prompt-looking character inside the echo cannot complete a wait.
    private byte[] _echo = [];
    private int[] _echoPrefix = [];
    private byte[] _echoPending = [];
    private int _echoLength;
    private int _echoState;
    private int _echoHead;
    private bool _echoActive;

    public PastePromptWaiter(string expect)
    {
        _expect = Lower(Encoding.UTF8.GetBytes(expect));
        _expectPrefix = BuildPrefix(_expect);
    }

    /// <summary>Forgets text seen before the next line is sent.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ResetMatch();
            _matched = false;
        }
    }

    /// <summary>Forgets text seen before the line whose command bytes are
    /// <paramref name="sentLine"/> is sent, and ignores that command's echo when it returns
    /// from the device.</summary>
    public void Reset(ReadOnlySpan<byte> sentLine)
    {
        lock (_gate)
        {
            ResetMatch();
            _matched = false;
            SetEcho(sentLine);
        }
    }

    /// <summary>Forgets text seen before the line whose command is
    /// <paramref name="sentLine"/> is sent, and ignores that command's echo.</summary>
    public void Reset(string sentLine)
    {
        var max = Encoding.UTF8.GetMaxByteCount(sentLine.Length);
        Span<byte> buffer = max <= 512 ? stackalloc byte[max] : new byte[max];
        var length = Encoding.UTF8.GetBytes(sentLine, buffer);
        lock (_gate)
        {
            ResetMatch();
            _matched = false;
            SetEcho(buffer[..length]);
        }
    }

    /// <summary>Starts prompt matching after the line's Enter has been sent. Output seen
    /// before the Enter cannot release the wait, while an echo still arriving is ignored.</summary>
    public void BeginPrompt()
    {
        lock (_gate)
        {
            _expectState = 0;
            _matched = false;
        }
    }

    /// <summary>Feeds output from the connection. Matching is ordinal and case-insensitive.
    /// A complete match is recorded whether or not a wait is active yet; a command echo armed
    /// by <see cref="Reset(ReadOnlySpan{byte})"/> is skipped first.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (_expect.Length == 0 || data.Length == 0)
            return;
        lock (_gate)
        {
            if (_matched)
                return;
            for (var index = 0; index < data.Length; index++)
            {
                if (FeedByte(data[index]))
                    return;
            }
        }
    }

    private bool FeedByte(byte original)
    {
        if (_echoActive)
        {
            var value = Lower(original);
            while (_echoState > 0 && value != _echo[_echoState])
            {
                var fallback = _echoPrefix[_echoState - 1];
                var emitCount = _echoState - fallback;
                for (var index = 0; index < emitCount; index++)
                {
                    var pending = _echoPending[_echoHead];
                    _echoHead = (_echoHead + 1) % _echoLength;
                    if (FeedPromptByte(pending))
                        return true;
                }
                _echoState = fallback;
            }
            if (value == _echo[_echoState])
            {
                _echoPending[(_echoHead + _echoState) % _echoLength] = original;
                _echoState++;
                if (_echoState == _echoLength)
                {
                    _echoActive = false;
                    _echoState = 0;
                    _echoHead = 0;
                }
                return false;
            }
        }
        return FeedPromptByte(original);
    }

    private bool FeedPromptByte(byte original)
    {
        var value = Lower(original);
        while (_expectState > 0 && value != _expect[_expectState])
            _expectState = _expectPrefix[_expectState - 1];
        if (value != _expect[_expectState])
            return false;
        _expectState++;
        if (_expectState < _expect.Length)
            return false;
        _expectState = 0;
        RecordMatch();
        return true;
    }

    private void RecordMatch()
    {
        _echoActive = false;
        _echoState = 0;
        _echoHead = 0;
        if (_waiter is not null)
        {
            var waiter = _waiter;
            _waiter = null;
            waiter.TrySetResult(true);
        }
        else
        {
            _matched = true;
        }
    }

    private void ResetMatch()
    {
        _expectState = 0;
        _echoActive = false;
        _echoState = 0;
        _echoHead = 0;
        _echoLength = 0;
    }

    private void SetEcho(ReadOnlySpan<byte> sentLine)
    {
        if (sentLine.Length == 0)
            return;
        if (_echo.Length < sentLine.Length)
        {
            _echo = new byte[sentLine.Length];
            _echoPrefix = new int[sentLine.Length];
            _echoPending = new byte[sentLine.Length];
        }
        _echoLength = sentLine.Length;
        for (var index = 0; index < _echoLength; index++)
            _echo[index] = Lower(sentLine[index]);
        _echoPrefix[0] = 0;
        for (int index = 1, matched = 0; index < _echoLength; index++)
        {
            while (matched > 0 && _echo[index] != _echo[matched])
                matched = _echoPrefix[matched - 1];
            if (_echo[index] == _echo[matched])
                matched++;
            _echoPrefix[index] = matched;
        }
        _echoState = 0;
        _echoHead = 0;
        _echoActive = true;
    }

    /// <summary>Waits until the prompt appears or <paramref name="timeout"/> expires. A prompt
    /// already seen since the previous wait completes immediately.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> waiter;
        lock (_gate)
        {
            if (_matched)
            {
                _matched = false;
                ResetMatch();
                return true;
            }
            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiter = waiter;
        }
        try
        {
            return await waiter.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_waiter, waiter))
                    _waiter = null;
                ResetMatch();
                _matched = false;
            }
            return false;
        }
    }

    private static byte[] Lower(byte[] pattern)
    {
        for (var index = 0; index < pattern.Length; index++)
            pattern[index] = Lower(pattern[index]);
        return pattern;
    }

    private static int[] BuildPrefix(byte[] pattern)
    {
        var prefix = new int[pattern.Length];
        for (int index = 1, matched = 0; index < pattern.Length; index++)
        {
            while (matched > 0 && pattern[index] != pattern[matched])
                matched = prefix[matched - 1];
            if (pattern[index] == pattern[matched])
                matched++;
            prefix[index] = matched;
        }
        return prefix;
    }

    private static byte Lower(byte value) =>
        value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;
}
