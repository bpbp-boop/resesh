using Resesh.Core.History;

namespace Resesh.Core.Tests;

public sealed class JunosTableTests
{
    private static readonly CommandHistoryEntry Bgp = new()
    {
        Command = "show bgp summary",
        Output = """
            Groups: 2 Peers: 3 Down peers: 1
            Table Tot Paths Act Paths Suppressed History Damp State Pending
            inet.0
                        50 42 0 0 0 0
            Peer AS InPkt OutPkt OutQ Flaps Last Up/Dwn State|#Active/Received/Accepted/Damped...
            192.0.2.1 64501 100 200 0 2 6d 04:12:51 Establ
              inet.0: 42/50/50/0
            192.0.2.2 64502 150 222 0 0 0:12 Active
            2001:db8::1 64503 160 240 0 0 41w3d3h 4/5/5/0
            """,
    };

    private static readonly CommandHistoryEntry Interfaces = new()
    {
        Command = "show interfaces terse",
        Output = """
            Interface               Admin Link Proto    Local                 Remote
            ge-0/0/0                up    down
            ge-0/0/0.0              up    up   aenet    --> ae0.0
            ae0.0                   up    up   inet     192.0.2.1/31
                                               mpls
            lo0.0                   up    up   inet     10.0.0.1    --> 0/0
                                                        127.0.0.1   --> 0/0
                                               inet6    2001:db8::1/128
            """,
    };

    private static JunosTable Read(CommandHistoryEntry entry) => Assert.IsType<JunosTable>(JunosTable.Parse(entry));

    [Fact]
    public void RecognizesRouteCountsAndElapsedDays()
    {
        var table = Read(Bgp with { Command = " run SHOW   bgp summary | no-more ", Output = Bgp.Output.ReplaceLineEndings("\r\n") });
        Assert.True(table.IsBgp);
        Assert.Equal(["Established", "Active", "Established"], table.Rows.Select(r => r.State));
        Assert.Equal("6d 04:12:51", table.Rows[0].LastUpDown);
        Assert.Equal("2001:db8::1", table.Rows[2].Name);
    }

    [Fact]
    public void AcceptsThreadingHeaderButRejectsInvalidAddressesAndDownCounts()
    {
        Assert.Equal(3, Read(Bgp with { Output = "Threading mode: BGP I/O\n" + Bgp.Output }).Rows.Count);
        Assert.Null(JunosTable.Parse(Bgp with { Output = Bgp.Output.Replace("192.0.2.1", "1") }));
        Assert.Null(JunosTable.Parse(Bgp with { Output = Bgp.Output.Replace("Down peers: 1", "Down peers: 2") }));
    }

    [Fact]
    public void MatchesPeersByAddressAndIgnoresPacketAndTimeChanges()
    {
        var next = Read(Bgp with
        {
            Output = """
                Groups: 2 Peers: 3 Down peers: 1
                Peer AS InPkt OutPkt OutQ Flaps Last Up/Dwn State
                2001:0db8::1 64503 212 280 0 0 41w4d3h 4/5/5/0
                192.0.2.2 64502 230 234 0 1 0:01 Establ
                192.0.2.1 64501 101 203 0 3 0:02 Active
                """,
        });
        var changes = Read(Bgp).CompareTo(next);
        Assert.Equal([JunosChange.Unchanged, JunosChange.Recovered, JunosChange.Lost], changes.Select(c => c.Change));
        Assert.Equal("2", changes[2].Before!.Flaps);
        Assert.Equal("3", changes[2].After!.Flaps);
    }

    [Fact]
    public void PreservesNumericChangesAndDistinguishesRemovedPeers()
    {
        var next = Read(Bgp with { Output = Bgp.Output.Replace("64501", "64504").Replace("192.0.2.2", "192.0.2.3")
            .Replace("240 0 0", "240 0 1") });
        Assert.Equal([JunosChange.Changed, JunosChange.Added, JunosChange.Changed, JunosChange.Removed],
            Read(Bgp).CompareTo(next).Select(c => c.Change));
    }

    [Fact]
    public void GroupsProtocolsAndAddressesAndDetectsInterfaceChanges()
    {
        var table = Read(Interfaces);
        Assert.False(table.IsBgp);
        Assert.Equal(4, table.Rows.Count);
        Assert.Equal("aenet --> ae0.0", table.Rows[1].Networks);
        Assert.Equal("inet 192.0.2.1/31\nmpls", table.Rows[2].Networks);
        Assert.Equal("inet 10.0.0.1 --> 0/0\n127.0.0.1 --> 0/0\ninet6 2001:db8::1/128", table.Rows[3].Networks);
        var next = Read(Interfaces with { Output = Interfaces.Output.Replace("up    down", "up    up")
            .Replace("up    up   aenet", "down  down aenet").Replace("1/31", "2/31") });
        Assert.Equal([JunosChange.Recovered, JunosChange.Lost, JunosChange.Changed, JunosChange.Unchanged],
            table.CompareTo(next).Select(c => c.Change));
    }

    [Fact]
    public void RejectsIncompleteOrAmbiguousOutput()
    {
        foreach (var entry in new[] { Bgp, Interfaces })
        {
            Assert.Null(JunosTable.Parse(entry with { OutputTruncated = true }));
            Assert.Null(JunosTable.Parse(entry with { OutputLost = true }));
            Assert.Null(JunosTable.Parse(entry with { ExitCode = 1 }));
            Assert.Null(JunosTable.Parse(entry with { Command = entry.Command + " | match up" }));
            Assert.Null(JunosTable.Parse(entry with { Output = entry.Output + "\n---(more 50%)---" }));
            Assert.Null(JunosTable.Parse(entry with { Output = entry.Output + "\nunexpected row" }));
            Assert.Null(JunosTable.Parse(entry with { Output = "error: permission denied" }));
        }
        Assert.Null(JunosTable.Parse(Bgp with { Output = Bgp.Output.Replace("Peers: 3", "Peers: 4") }));
        Assert.Null(JunosTable.Parse(Bgp with { Output = Bgp.Output.Replace("192.0.2.2", "192.0.2.1") }));
        Assert.Null(JunosTable.Parse(Interfaces with { Output = Interfaces.Output.Replace("lo0.0", "ae0.0") }));
    }
}
