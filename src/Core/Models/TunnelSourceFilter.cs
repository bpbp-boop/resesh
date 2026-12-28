using System.Net;
using System.Net.Sockets;

namespace Resesh.Core.Models;

/// <summary>One parsed SecureCRT-style source filter entry.</summary>
internal sealed record TunnelSourceRule(bool Allow, byte[] Network, byte[] Mask, AddressFamily Family, int Port)
{
    public bool Matches(IPAddress address, AddressFamily family, int bindPort)
    {
        if (Family != family || (Port != 0 && Port != bindPort))
            return false;
        var bytes = address.GetAddressBytes();
        for (var index = 0; index < bytes.Length; index++)
        {
            if ((bytes[index] & Mask[index]) != Network[index])
                return false;
        }
        return true;
    }
}

/// <summary>
/// SecureCRT's first-match source filter syntax for a port forward:
/// <c>allow,127.0.0.0/8,0 deny,0.0.0.0/0,0</c>, or the more readable
/// <c>allow 10.0.0.0/8; deny 0.0.0.0/0</c>. An empty filter allows every source.
/// When at least one rule is present an unmatched source is denied.
/// </summary>
internal static class TunnelSourceFilter
{
    private static readonly char[] Separators = [' ', '\t', '\r', '\n', ',', ';', '[', ']'];

    public static bool TryParse(string? text, out IReadOnlyList<TunnelSourceRule> rules, out string? error)
    {
        rules = [];
        error = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var tokens = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var parsed = new List<TunnelSourceRule>();
        for (var index = 0; index < tokens.Length;)
        {
            var access = tokens[index++];
            var allow = access.Equals("allow", StringComparison.OrdinalIgnoreCase);
            if (!allow && !access.Equals("deny", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Expected allow or deny before \"{access}\".";
                return false;
            }
            if (index >= tokens.Length || tokens[index].Equals("allow", StringComparison.OrdinalIgnoreCase)
                || tokens[index].Equals("deny", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Enter an address after \"{access}\".";
                return false;
            }
            if (!TryParseAddress(tokens[index++], out var network, out var mask, out var family, out var addressError))
            {
                error = addressError;
                return false;
            }
            var port = 0;
            if (index < tokens.Length && !tokens[index].Equals("allow", StringComparison.OrdinalIgnoreCase)
                && !tokens[index].Equals("deny", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(tokens[index++], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 0 or > 65535)
                {
                    error = "A filter port must be between 0 and 65535 (0 means all ports).";
                    return false;
                }
            }
            parsed.Add(new TunnelSourceRule(allow, network, mask, family, port));
        }
        rules = parsed;
        return true;
    }

    /// <summary>Whether <paramref name="address"/> may reach a tunnel listening on
    /// <paramref name="bindPort"/>. Callers pass the parsed rules once per tunnel start.</summary>
    public static bool Allows(IReadOnlyList<TunnelSourceRule> rules, IPAddress address, int bindPort)
    {
        if (rules.Count == 0)
            return true;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        foreach (var rule in rules)
        {
            if (rule.Matches(address, address.AddressFamily, bindPort))
                return rule.Allow;
        }
        return false;
    }

    /// <summary>Validates the filter text for the editor and for saved profiles.</summary>
    public static string? Validate(string? text) =>
        TryParse(text, out _, out var error) ? null : error;

    private static bool TryParseAddress(string token, out byte[] network, out byte[] mask,
        out AddressFamily family, out string? error)
    {
        network = mask = [];
        family = AddressFamily.Unspecified;
        error = null;
        var slash = token.IndexOf('/');
        var addressText = slash < 0 ? token : token[..slash];
        if (!IPAddress.TryParse(addressText, out var parsed))
        {
            error = $"\"{token}\" is not an IP address, subnet or CIDR range.";
            return false;
        }
        // Peers are normalized with MapToIPv4; mapped rules must follow the same family
        // or a deny ::ffff:127.0.0.1 rule would silently stop matching a loopback peer.
        var mapped = parsed.IsIPv4MappedToIPv6;
        var originalBits = parsed.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var address = mapped ? parsed.MapToIPv4() : parsed;
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = bits;
        if (slash >= 0)
        {
            var suffix = token[(slash + 1)..];
            if (int.TryParse(suffix, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsedPrefix))
            {
                if (parsedPrefix is < 0 || parsedPrefix > originalBits)
                {
                    error = $"\"{token}\" has a prefix outside 0-{originalBits}.";
                    return false;
                }
                if (mapped && parsedPrefix is > 80 and < 96)
                {
                    error = $"\"{token}\" has a mapped IPv6 prefix that does not cover IPv4.";
                    return false;
                }
                prefix = mapped ? (parsedPrefix <= 80 ? 0 : parsedPrefix - 96) : parsedPrefix;
                if (prefix > bits)
                    prefix = bits;
            }
            else if (IPAddress.TryParse(suffix, out var netmask) && netmask.AddressFamily == parsed.AddressFamily)
            {
                var maskBytes = netmask.GetAddressBytes();
                var originalPrefix = 0;
                var seenZero = false;
                foreach (var value in maskBytes.SelectMany(value => new[]
                         {
                             (byte)((value >> 7) & 1), (byte)((value >> 6) & 1), (byte)((value >> 5) & 1), (byte)((value >> 4) & 1),
                             (byte)((value >> 3) & 1), (byte)((value >> 2) & 1), (byte)((value >> 1) & 1), (byte)(value & 1),
                         }))
                {
                    if (value == 0)
                        seenZero = true;
                    else if (seenZero)
                    {
                        error = $"\"{token}\" has a non-contiguous netmask.";
                        return false;
                    }
                    else
                        originalPrefix++;
                }
                if (mapped && originalPrefix is > 80 and < 96)
                {
                    error = $"\"{token}\" has a mapped IPv6 prefix that does not cover IPv4.";
                    return false;
                }
                prefix = mapped ? (originalPrefix <= 80 ? 0 : originalPrefix - 96) : originalPrefix;
                if (prefix > bits)
                    prefix = bits;
            }
            else
            {
                error = $"\"{token}\" has an invalid prefix or netmask.";
                return false;
            }
        }
        var addressBytes = address.GetAddressBytes();
        var maskBytesResult = new byte[addressBytes.Length];
        var networkBytes = new byte[addressBytes.Length];
        for (var index = 0; index < addressBytes.Length; index++)
        {
            var remaining = prefix - index * 8;
            var maskByte = remaining >= 8 ? (byte)0xFF : remaining <= 0 ? (byte)0 : (byte)(0xFF << (8 - remaining));
            maskBytesResult[index] = maskByte;
            networkBytes[index] = (byte)(addressBytes[index] & maskByte);
        }
        network = networkBytes;
        mask = maskBytesResult;
        family = address.AddressFamily;
        return true;
    }
}
