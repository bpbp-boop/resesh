using System.Net;
using System.Net.Sockets;

namespace Resesh.Core.Models;

/// <summary>One parsed SecureCRT-style source filter entry.</summary>
internal sealed record TunnelSourceRule(bool Allow, IPNetwork Network, int Port);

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
            if (!TryParseAddress(tokens[index++], out var address, out var prefix, out error))
                return false;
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
            // A mapped prefix shorter than /96 spans both native IPv6 and all of IPv4.
            // Keep both halves at the same position in the first-match rule list.
            if (address.IsIPv4MappedToIPv6)
            {
                if (prefix < 96)
                    parsed.Add(new TunnelSourceRule(allow, new IPNetwork(address, prefix), port));
                address = address.MapToIPv4();
                prefix = Math.Max(0, prefix - 96);
            }
            parsed.Add(new TunnelSourceRule(allow, new IPNetwork(address, prefix), port));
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
            if ((rule.Port == 0 || rule.Port == bindPort) && rule.Network.Contains(address))
                return rule.Allow;
        }
        return false;
    }

    /// <summary>Validates the filter text for the editor and for saved profiles.</summary>
    public static string? Validate(string? text) =>
        TryParse(text, out _, out var error) ? null : error;

    private static bool TryParseAddress(string token, out IPAddress address, out int prefix, out string? error)
    {
        address = IPAddress.None;
        prefix = 0;
        error = null;
        var slash = token.IndexOf('/');
        if (!IPAddress.TryParse(slash < 0 ? token : token[..slash], out var parsed))
        {
            error = $"\"{token}\" is not an IP address, subnet or CIDR range.";
            return false;
        }
        address = parsed;
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (slash < 0)
        {
            prefix = bits;
            return true;
        }
        var suffix = token.AsSpan(slash + 1);
        if (int.TryParse(suffix, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out prefix))
        {
            if (prefix >= 0 && prefix <= bits)
                return true;
            error = $"\"{token}\" has a prefix outside 0-{bits}.";
            return false;
        }
        if (!IPAddress.TryParse(suffix, out var netmask) || netmask.AddressFamily != address.AddressFamily)
        {
            error = $"\"{token}\" has an invalid prefix or netmask.";
            return false;
        }
        var seenZero = false;
        foreach (var value in netmask.GetAddressBytes())
        {
            for (var bit = 128; bit != 0; bit >>= 1)
            {
                if ((value & bit) == 0)
                    seenZero = true;
                else if (seenZero)
                {
                    error = $"\"{token}\" has a non-contiguous netmask.";
                    return false;
                }
                else
                    prefix++;
            }
        }
        return true;
    }
}
