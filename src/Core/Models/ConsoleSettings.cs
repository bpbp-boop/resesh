using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Resesh.Core.Models;

public enum AntiIdleMode
{
    /// <summary>Send a configured string as terminal input.</summary>
    String,

    /// <summary>Send a protocol-level keepalive (SSH IGNORE / Telnet NOP).</summary>
    NoOp,
}

/// <summary>How an otherwise quiet connection is kept alive for a device's exec timeout.</summary>
public sealed record AntiIdleSettings
{
    public bool Enabled { get; set; }

    public AntiIdleMode Mode { get; set; } = AntiIdleMode.String;

    public int IntervalSeconds { get; set; } = 300;

    /// <summary>String-mode payload with SendString escapes such as \r, \e and \x00.</summary>
    public string Text { get; set; } = " ";

    /// <summary>Why these settings cannot be used on <paramref name="kind"/>, or null.</summary>
    public string? Validate(SessionKind kind)
    {
        if (!Enabled)
            return null;
        if (IntervalSeconds is < 1 or > 86400)
            return "Enter an anti-idle interval between 1 and 86400 seconds.";
        if (Mode == AntiIdleMode.NoOp)
        {
            if (kind is not (SessionKind.Ssh or SessionKind.Telnet))
                return "Protocol NO-OP is available for SSH and Telnet only.";
            return null;
        }
        if (TerminalSendString.Validate(Text) is { } error)
            return error;
        return TerminalSendString.Decode(Text).Length == 0
            ? "Enter text to send, or choose Protocol NO-OP."
            : null;
    }
}

/// <summary>One Logon Action: wait for text on the session and reply with a string.</summary>
public sealed record LogonAction
{
    /// <summary>Text to wait for; empty sends immediately. Matching is ordinal and case-insensitive.</summary>
    public string Expect { get; set; } = "";

    /// <summary>String to send; escapes and \s (username), \w (password) are expanded.</summary>
    public string Send { get; set; } = "";

    /// <summary>Hide the send string in the editor (the stored value is not a secret).</summary>
    public bool Hidden { get; set; }
}

/// <summary>Legacy terminal translations SecureCRT exposes per session.</summary>
public sealed record TerminalCompatibility
{
    /// <summary>Echo typed bytes to the terminal locally (useful when the remote does not echo).</summary>
    public bool LocalEcho { get; set; }

    /// <summary>Clear the high bit on incoming bytes (7-bit terminals/devices).</summary>
    public bool StripEighthBit { get; set; }

    /// <summary>Turn a bare CR in incoming output into CRLF.</summary>
    public bool TranslateCrToCrLf { get; set; }

    /// <summary>Reply sent when the remote sends ENQ (0x05); empty disables the reply.</summary>
    public string Answerback { get; set; } = "";

    /// <summary>Ignore OSC 0/2 title changes sent by the remote program.</summary>
    public bool IgnoreTitleChanges { get; set; }

    [JsonIgnore]
    public bool IsEmpty =>
        !LocalEcho && !StripEighthBit && !TranslateCrToCrLf && !IgnoreTitleChanges && string.IsNullOrEmpty(Answerback);
}

/// <summary>Decoding for SecureCRT-style Send String values used by anti-idle and Logon Actions.</summary>
public static class TerminalSendString
{
    public static string? Validate(string? text, bool allowUsername = true, bool allowSecret = true)
    {
        try
        {
            Decode(text);
        }
        catch (FormatException exception)
        {
            return exception.Message;
        }
        if (!allowUsername && UsesToken(text, 's'))
            return "\\s needs a session username, which this session does not have.";
        if (!allowSecret && UsesToken(text, 'w'))
            return "\\w needs a session password, which this session does not have.";
        return null;
    }

    /// <summary>True when <paramref name="text"/> contains an unescaped credential token
    /// (not a literal backslash followed by the letter, hex, or octal escape).</summary>
    private static bool UsesToken(string? text, char token)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\\')
                continue;
            if (++index >= text.Length)
                return false;
            var escape = text[index];
            if (escape == token)
                return true;
            if (escape is 'x' or 'X')
                index += 2;
            else if (escape is >= '0' and <= '7')
            {
                var digits = 0;
                while (digits < 2 && index + 1 < text.Length && text[index + 1] is >= '0' and <= '7')
                {
                    index++;
                    digits++;
                }
            }
        }
        return false;
    }

    /// <summary>Decodes backslash escapes and credential tokens. \s is the username and \w
    /// the secret; omitted credentials expand to nothing.</summary>
    public static byte[] Decode(string? text, string? username = null, string? secret = null)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        var bytes = new List<byte>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c != '\\')
            {
                if (c < 0x80)
                    bytes.Add((byte)c);
                else
                {
                    var length = char.IsHighSurrogate(c) && index + 1 < text.Length
                        && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
                    bytes.AddRange(Encoding.UTF8.GetBytes(text.Substring(index, length)));
                    index += length - 1;
                }
                continue;
            }
            if (++index >= text.Length)
                throw new FormatException("The string ends with a backslash.");
            var escape = text[index];
            switch (escape)
            {
                case '\\': bytes.Add((byte)'\\'); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case 'n': bytes.Add((byte)'\n'); break;
                case 't': bytes.Add((byte)'\t'); break;
                case 'b': bytes.Add(0x08); break;
                case 'e': case 'E': bytes.Add(0x1B); break;
                case 's':
                    if (!string.IsNullOrEmpty(username))
                        bytes.AddRange(Encoding.UTF8.GetBytes(username));
                    break;
                case 'w':
                    if (!string.IsNullOrEmpty(secret))
                        bytes.AddRange(Encoding.UTF8.GetBytes(secret));
                    break;
                case 'x': case 'X':
                {
                    if (index + 2 >= text.Length
                        || !byte.TryParse(text.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                        throw new FormatException("\\x must be followed by two hexadecimal digits.");
                    bytes.Add(hex);
                    index += 2;
                    break;
                }
                default:
                    if (escape is >= '0' and <= '7')
                    {
                        var value = 0;
                        var count = 0;
                        while (count < 3 && index < text.Length && text[index] is >= '0' and <= '7')
                        {
                            value = (value << 3) + (text[index] - '0');
                            index++;
                            count++;
                        }
                        index--;
                        if (value > 0xFF)
                            throw new FormatException("An octal escape must fit in one byte.");
                        bytes.Add((byte)value);
                    }
                    else
                    {
                        throw new FormatException($"Unknown escape \\{escape}.");
                    }
                    break;
            }
        }
        return [.. bytes];
    }
}
