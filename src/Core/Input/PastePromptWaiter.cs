using System.Text;

namespace Resesh.Core.Input;

/// <summary>Waits for a prompt string in a connection's output while a paced paste sends its
/// lines one at a time. The reader thread feeds output; the paste task waits with a timeout.</summary>
public sealed class PastePromptWaiter
{
    private readonly byte[] _expect;
    private readonly object _gate = new();
    private readonly List<byte> _buffered = [];
    private TaskCompletionSource<bool>? _waiter;
    private bool _matched;

    public PastePromptWaiter(string expect)
    {
        _expect = Encoding.UTF8.GetBytes(expect);
    }

    /// <summary>Forgets text seen before the next line is sent.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _buffered.Clear();
            _matched = false;
        }
    }

    /// <summary>Feeds output from the connection. Matching is ordinal and case-insensitive.
    /// A complete match is recorded before the buffer is trimmed, whether or not a wait is
    /// active yet; otherwise only a suffix that could begin a match is retained.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (_expect.Length == 0 || data.Length == 0)
            return;
        lock (_gate)
        {
            _buffered.AddRange(data);
            if (Find() >= 0)
            {
                _buffered.Clear();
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
                return;
            }
            RetainPartialSuffix();
        }
    }

    private void RetainPartialSuffix()
    {
        var keep = Math.Min(_expect.Length - 1, _buffered.Count);
        for (var length = keep; length > 0; length--)
        {
            if (!SuffixMatchesPrefix(length))
                continue;
            if (length < _buffered.Count)
                _buffered.RemoveRange(0, _buffered.Count - length);
            return;
        }
        _buffered.Clear();
    }

    private bool SuffixMatchesPrefix(int length)
    {
        var start = _buffered.Count - length;
        for (var index = 0; index < length; index++)
        {
            var left = _buffered[start + index];
            var right = _expect[index];
            if (left is >= (byte)'A' and <= (byte)'Z')
                left += 32;
            if (right is >= (byte)'A' and <= (byte)'Z')
                right += 32;
            if (left != right)
                return false;
        }
        return true;
    }

    /// <summary>Waits until the prompt appears or <paramref name="timeout"/> expires. A prompt
    /// already buffered since the previous wait completes immediately.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task<bool> wait;
        lock (_gate)
        {
            if (_matched || Find() >= 0)
            {
                _matched = false;
                _buffered.Clear();
                return true;
            }
            _waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _waiter.Task;
        }
        try
        {
            return await wait.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            lock (_gate)
            {
                _waiter = null;
                _buffered.Clear();
            }
            return false;
        }
    }

    private int Find()
    {
        var limit = _buffered.Count - _expect.Length;
        for (var start = 0; start <= limit; start++)
        {
            var match = true;
            for (var offset = 0; offset < _expect.Length; offset++)
            {
                var left = _buffered[start + offset];
                var right = _expect[offset];
                if (left is >= (byte)'A' and <= (byte)'Z')
                    left += 32;
                if (right is >= (byte)'A' and <= (byte)'Z')
                    right += 32;
                if (left != right)
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return start;
        }
        return -1;
    }
}
