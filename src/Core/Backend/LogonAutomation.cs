using System.Text;
using Resesh.Core.Models;

namespace Resesh.Core.Backend;

/// <summary>
/// Runs a session's ordered Logon Actions against the incoming byte stream. Output is still
/// shown by the terminal; this only watches for the current Expect string and replies with
/// Send (plus Enter) before moving on. All members are called from the backend reader thread.
/// </summary>
public sealed class LogonAutomation
{
    private const int MaxPending = 16 * 1024;

    private readonly IReadOnlyList<LogonAction> _actions;
    private readonly Action<byte[]> _send;
    private readonly string? _username;
    private readonly string? _secret;
    private readonly bool _initialCarriageReturn;
    private readonly List<byte> _pending = [];
    private readonly object _gate = new();
    private int _index;
    private bool _started;

    public LogonAutomation(IReadOnlyList<LogonAction> actions, bool initialCarriageReturn,
        Action<byte[]> send, string? username = null, string? secret = null)
    {
        _actions = actions;
        _initialCarriageReturn = initialCarriageReturn;
        _send = send;
        _username = username;
        _secret = secret;
    }

    /// <summary>True while there are still actions waiting for their Expect text.</summary>
    public bool IsActive => _index < _actions.Count;

    /// <summary>The index of the action currently waiting, for status and tests.</summary>
    public int NextAction => _index;

    /// <summary>Validates every action against the credentials this connection can supply,
    /// so a missing token is reported before the connection starts typing.</summary>
    public static string? Validate(IReadOnlyList<LogonAction> actions, string? username, string? secret)
    {
        for (var index = 0; index < actions.Count; index++)
        {
            var action = actions[index];
            var allowUsername = !string.IsNullOrEmpty(username);
            var allowSecret = !string.IsNullOrEmpty(secret);
            if (TerminalSendString.Validate(action.Expect, allowUsername: false, allowSecret: false) is { } expectError)
                return $"Logon action {index + 1} (expect): {expectError}";
            if (TerminalSendString.Validate(action.Send, allowUsername, allowSecret) is { } sendError)
                return $"Logon action {index + 1} (send): {sendError}";
        }
        return null;
    }

    /// <summary>Starts the script: optionally sends one CR, then runs leading actions with
    /// an empty Expect string.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
                return;
            _started = true;
            if (_initialCarriageReturn)
                _send([(byte)'\r']);
            Advance();
        }
    }

    /// <summary>Feeds connection output. Output that arrives before <see cref="Start"/> is
    /// buffered, so a prompt printed as the shell opens is not missed. Matching text can
    /// straddle chunks; bytes are consumed only up to the matched Expect.</summary>
    public void Receive(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return;
        lock (_gate)
        {
            if (!IsActive)
                return;
            _pending.AddRange(data);
            if (_started)
                Advance();
            if (_pending.Count > MaxPending && !TrimBeforeStart())
                _pending.RemoveRange(0, _pending.Count - MaxPending);
        }
    }

    /// <summary>Before Start, keep the first non-empty expectation intact while bounding
    /// unmatched data. Leading empty-Expect actions do not hide the following prompt.</summary>
    private bool TrimBeforeStart()
    {
        if (_started)
            return false;
        for (var actionIndex = _index; actionIndex < _actions.Count; actionIndex++)
        {
            byte[] expectation;
            try
            {
                expectation = TerminalSendString.Decode(_actions[actionIndex].Expect);
            }
            catch (FormatException)
            {
                continue;
            }
            if (expectation.Length == 0)
                continue;
            var match = Find(expectation);
            if (match < 0)
                return false;
            if (match > 0)
                _pending.RemoveRange(0, match);
            if (_pending.Count > MaxPending)
                _pending.RemoveRange(MaxPending, _pending.Count - MaxPending);
            return true;
        }
        return false;
    }

    private void Advance()
    {
        while (_index < _actions.Count)
        {
            var action = _actions[_index];
            byte[] expectation;
            try
            {
                expectation = TerminalSendString.Decode(action.Expect);
            }
            catch (FormatException)
            {
                expectation = Encoding.UTF8.GetBytes(action.Expect);
            }
            if (expectation.Length == 0)
            {
                Reply(action);
                _index++;
                continue;
            }
            var matched = Find(expectation);
            if (matched < 0)
                return;
            _pending.RemoveRange(0, matched + expectation.Length);
            Reply(action);
            _index++;
        }
    }

    private int Find(byte[] expectation)
    {
        var limit = _pending.Count - expectation.Length;
        for (var start = 0; start <= limit; start++)
        {
            var match = true;
            for (var offset = 0; offset < expectation.Length; offset++)
            {
                if (!SameLetter(_pending[start + offset], expectation[offset]))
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

    private static bool SameLetter(byte left, byte right)
    {
        if (left == right)
            return true;
        if (left is >= (byte)'A' and <= (byte)'Z')
            left += 32;
        if (right is >= (byte)'A' and <= (byte)'Z')
            right += 32;
        return left == right;
    }

    private void Reply(LogonAction action)
    {
        byte[] bytes;
        try
        {
            bytes = TerminalSendString.Decode(action.Send, _username, _secret);
        }
        catch (FormatException)
        {
            return;
        }
        if (bytes.Length == 0)
        {
            _send([(byte)'\r']);
            return;
        }
        // SecureCRT submits each Logon Action send as if Enter were pressed. Keep an
        // explicit trailing line ending from doubling it.
        if (bytes[^1] is (byte)'\r' or (byte)'\n')
            _send(bytes);
        else
        {
            var withEnter = new byte[bytes.Length + 1];
            bytes.CopyTo(withEnter, 0);
            withEnter[^1] = (byte)'\r';
            _send(withEnter);
        }
    }
}
