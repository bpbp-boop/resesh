using Resesh.Core.Models;

namespace Resesh.Core.Backend;

/// <summary>
/// Optional legacy byte translations for a connection's incoming stream. One instance lives
/// per connection; its reader thread is the only caller. Returns null when nothing changed so
/// ordinary sessions pay no per-chunk allocation.
/// </summary>
public sealed class TerminalCompatibilityFilter
{
    private readonly bool _stripEighthBit;
    private readonly bool _translateCr;
    private readonly byte[] _answerback;
    private bool _suppressLf;
    public bool IgnoreTitleChanges { get; }

    public TerminalCompatibilityFilter(TerminalCompatibility? options)
    {
        _stripEighthBit = options?.StripEighthBit == true;
        _translateCr = options?.TranslateCrToCrLf == true;
        IgnoreTitleChanges = options?.IgnoreTitleChanges == true;
        _answerback = options is { Answerback.Length: > 0 }
            ? TerminalSendString.Decode(options.Answerback)
            : [];
    }

    /// <summary>Transforms one incoming chunk. <paramref name="answerback"/> is a reply to
    /// send when the chunk contained ENQ and answerback is configured.</summary>
    public byte[]? Output(ReadOnlySpan<byte> data, out byte[]? answerback)
    {
        answerback = null;
        if (!_stripEighthBit && !_translateCr && _answerback.Length == 0 && !_suppressLf)
            return null;
        var output = new List<byte>(data.Length + 8);
        List<byte>? replies = null;
        foreach (var raw in data)
        {
            var b = _stripEighthBit ? (byte)(raw & 0x7F) : raw;
            if (b == 0x05 && _answerback.Length > 0)
                (replies ??= []).AddRange(_answerback);
            if (!_translateCr)
            {
                output.Add(b);
                continue;
            }
            if (_suppressLf)
            {
                _suppressLf = false;
                if (b == (byte)'\n')
                    continue;
            }
            if (b == (byte)'\r')
            {
                output.Add((byte)'\r');
                output.Add((byte)'\n');
                _suppressLf = true;
            }
            else
            {
                output.Add(b);
            }
        }
        if (replies is not null)
            answerback = [.. replies];
        return [.. output];
    }
}
