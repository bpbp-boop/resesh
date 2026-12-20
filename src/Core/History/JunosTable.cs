using System.Net;
using System.Text.RegularExpressions;

namespace Resesh.Core.History;

public sealed record JunosRow(string Name, string State)
{
    public string AutonomousSystem { get; init; } = "";
    public string Flaps { get; init; } = "";
    public string LastUpDown { get; init; } = "";
    public string Admin { get; init; } = "";
    public string Networks { get; init; } = "";

    public bool IsUp => State is "Established" or "up";
}

public enum JunosChange { Unchanged, Added, Removed, Changed, Lost, Recovered }

public sealed record JunosDifference(JunosRow? Before, JunosRow? After, JunosChange Change);

/// <summary>Read only complete, recognisable Junos listings. A skipped row could look like
/// a removed neighbour or interface when the user compares two runs.</summary>
public sealed partial class JunosTable
{
    private JunosTable(bool bgp, IReadOnlyList<JunosRow> rows) => (IsBgp, Rows) = (bgp, rows);

    public bool IsBgp { get; }
    public IReadOnlyList<JunosRow> Rows { get; }

    public static JunosTable? Parse(CommandHistoryEntry? entry)
    {
        if (entry is null || entry.Failed || entry.OutputLost || entry.OutputTruncated)
            return null;
        var command = entry.CommandKey.ToLowerInvariant();
        if (command.StartsWith("run ", StringComparison.Ordinal))
            command = command[4..];
        const string noMore = "| no-more";
        if (command.EndsWith(noMore, StringComparison.Ordinal))
            command = command[..^noMore.Length].TrimEnd();
        if (command is not ("show bgp summary" or "show interfaces terse") || entry.LooksPaged)
            return null;

        var lines = entry.Output.Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0).ToArray();
        if (lines.Length == 0)
            return null;
        return command == "show bgp summary" ? Peers(lines) : Interfaces(lines);
    }

    /// <summary>Match on identity, independent of display order. Elapsed time and packet
    /// counters advance on healthy sessions too. A flap, AS or address change matters.</summary>
    public IReadOnlyList<JunosDifference> CompareTo(JunosTable newer)
    {
        if (IsBgp != newer.IsBgp)
            throw new ArgumentException("The two commands must match.", nameof(newer));
        var old = Rows.ToDictionary(row => row.Name, StringComparer.Ordinal);
        var result = new List<JunosDifference>();
        foreach (var row in newer.Rows)
        {
            old.Remove(row.Name, out var prior);
            var change = prior switch
            {
                null => JunosChange.Added,
                { IsUp: true } when !row.IsUp => JunosChange.Lost,
                { IsUp: false } when row.IsUp => JunosChange.Recovered,
                _ when (prior with { LastUpDown = row.LastUpDown }) == row => JunosChange.Unchanged,
                _ => JunosChange.Changed,
            };
            result.Add(new(prior, row, change));
        }
        foreach (var removed in old.Values)
            result.Add(new(removed, null, JunosChange.Removed));
        return result;
    }

    private static JunosTable? Peers(string[] lines)
    {
        var first = lines[0].StartsWith("Threading mode:", StringComparison.Ordinal) && lines.Length > 1 ? 1 : 0;
        var counts = PeerCounts().Match(lines[first]);
        if (!counts.Success || !int.TryParse(counts.Groups[1].Value, out var total)
            || !int.TryParse(counts.Groups[2].Value, out var down))
            return null;
        var header = Array.FindIndex(lines, line => CommandHistoryEntry.NormalizeCommand(line)
            .StartsWith("Peer AS InPkt OutPkt OutQ Flaps Last Up/Dwn State", StringComparison.Ordinal));
        if (header < 0)
            return null;

        var rows = new List<JunosRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines.AsSpan(header + 1))
        {
            if (rows.Count > 0 && RoutingTable().IsMatch(line.TrimStart()))
                continue;
            var fields = Words(line);
            if (fields.Length < 8 || (!fields[0].Contains(':') && fields[0].Count(c => c == '.') != 3)
                || !IPAddress.TryParse(fields[0], out var ip)
                || !seen.Add(ip.ToString()) || !AsNumber().IsMatch(fields[1])
                || !Digits(fields[2]) || !Digits(fields[3]) || !Digits(fields[4]) || !Digits(fields[5]))
                return null;

            // In the main routing table Junos can print route counts in place of Establ.
            var stateIndex = fields.Length > 8 && fields[6].EndsWith('d') && fields[7].Contains(':') ? 8 : 7;
            var state = fields[stateIndex];
            if (state is "Establ" or "Established" || RouteCounts().IsMatch(state))
                state = "Established";
            else if (state is not ("Idle" or "Active" or "Connect" or "OpenSent" or "OpenConfirm" or "IdleHidden"))
                return null;
            rows.Add(new(ip.ToString(), state)
            {
                AutonomousSystem = fields[1],
                Flaps = fields[5],
                LastUpDown = string.Join(' ', fields, 6, stateIndex - 6),
            });
        }
        return rows.Count == total && rows.Count(row => !row.IsUp) == down ? new(true, rows) : null;
    }

    private static JunosTable? Interfaces(string[] lines)
    {
        if (CommandHistoryEntry.NormalizeCommand(lines[0]) != "Interface Admin Link Proto Local Remote")
            return null;
        var rows = new List<JunosRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var networks = new List<string>();
        void Finish()
        {
            if (rows.Count == 0)
                return;
            rows[^1] = rows[^1] with { Networks = string.Join('\n', networks) };
            networks.Clear();
        }

        foreach (var line in lines.AsSpan(1))
        {
            var fields = Words(line);
            var start = 0;
            if (fields.Length >= 3 && fields[1] is "up" or "down" && fields[2] is "up" or "down")
            {
                if (!seen.Add(fields[0]))
                    return null;
                Finish();
                rows.Add(new(fields[0], fields[2]) { Admin = fields[1] });
                start = 3;
            }
            else if (rows.Count == 0 || networks.Count == 0 || !char.IsWhiteSpace(line[0]))
                return null;

            if (start == fields.Length)
                continue;
            // Extra addresses are printed underneath their protocol with the name omitted.
            if (!Protocol().IsMatch(fields[start])
                && !(start == 0 && IPAddress.TryParse(fields[0].Split('/')[0], out _)))
                return null;
            networks.Add(string.Join(' ', fields, start, fields.Length - start));
        }
        Finish();
        return rows.Count > 0 ? new(false, rows) : null;
    }

    private static string[] Words(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool Digits(string field) => field.All(char.IsAsciiDigit);

    [GeneratedRegex(@"^Groups:\s+\d+\s+Peers:\s+(\d+)\s+Down peers:\s+(\d+)\s*$")]
    private static partial Regex PeerCounts();

    [GeneratedRegex(@"^\d+(?:\.\d+)?$")]
    private static partial Regex AsNumber();

    [GeneratedRegex(@"^\d+/\d+/\d+(?:/\d+)?$")]
    private static partial Regex RouteCounts();

    [GeneratedRegex(@"^\S+:\s+\d+/\d+/\d+(?:/\d+)?$")]
    private static partial Regex RoutingTable();

    [GeneratedRegex(@"^[a-z][a-z0-9-]*$")]
    private static partial Regex Protocol();
}
