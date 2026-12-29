using CsCheck;
using Microsoft.Data.Sqlite;
using Resesh.Core.Agents;
using Resesh.Core.History;
using Resesh.Core.Layout;
using Resesh.Core.Models;
using Resesh.Core.Recording;
using Resesh.Core.Sftp;
using Resesh.Core.Telnet;

namespace Resesh.Core.Tests;

/// <summary>
/// Property-based, differential, and stateful model tests powered by CsCheck. Each test runs
/// deterministically with automatic shrinking to the smallest failing input.
/// </summary>
public sealed class PropertyTests
{
    private const int DefaultIterations = 200;

    private static Gen<T> OneOf<T>(params T[] items) =>
        Gen.Int[0, items.Length - 1].Select(i => items[i]);

    // ---- TelnetProtocol chunk-split invariance ----

    private static readonly Gen<byte[]> TelnetStreamGen = OneOf<byte>(
        (byte)'a', (byte)'\r', (byte)'\n', (byte)0,
        TelnetProtocol.Iac, TelnetProtocol.Will, TelnetProtocol.Wont,
        TelnetProtocol.Do, TelnetProtocol.Dont, TelnetProtocol.Sb,
        TelnetProtocol.Se, TelnetProtocol.Nop,
        TelnetProtocol.OptBinary, TelnetProtocol.OptEcho,
        TelnetProtocol.OptSga, TelnetProtocol.OptTerminalType, TelnetProtocol.OptNaws,
        (byte)42, (byte)200)
        .Array[0, 128];

    [Fact]
    public void TelnetProtocol_ChunkSplitMatchesWholeStream()
    {
        Gen.Select(TelnetStreamGen, Gen.Int[1, 17].Array[1, 20]).Sample((stream, sizes) =>
        {
            var whole = new TelnetProtocol("xterm-256color", 80, 24);
            var wholeData = new List<byte>();
            var wholeReplies = new List<byte>();
            whole.Receive(stream, wholeData, wholeReplies);

            var chunked = new TelnetProtocol("xterm-256color", 80, 24);
            var chunkData = new List<byte>();
            var chunkReplies = new List<byte>();
            var offset = 0;
            var sizeIndex = 0;
            while (offset < stream.Length)
            {
                var take = Math.Min(sizes[sizeIndex++ % sizes.Length], stream.Length - offset);
                chunked.Receive(stream.AsSpan(offset, take), chunkData, chunkReplies);
                offset += take;
            }

            Assert.Equal(wholeData, chunkData);
            Assert.Equal(wholeReplies, chunkReplies);
            Assert.Equal(whole.RemoteEcho, chunked.RemoteEcho);
            foreach (var opt in new[]
            {
                TelnetProtocol.OptBinary, TelnetProtocol.OptEcho,
                TelnetProtocol.OptSga, TelnetProtocol.OptTerminalType, TelnetProtocol.OptNaws,
            })
            {
                Assert.Equal(whole.IsLocalEnabled(opt), chunked.IsLocalEnabled(opt));
                Assert.Equal(whole.IsRemoteEnabled(opt), chunked.IsRemoteEnabled(opt));
            }
        }, iter: DefaultIterations);
    }

    // ---- AnsiPlainTextRenderer chunk-split invariance ----

    private static readonly Gen<string> AnsiTokenGen = OneOf(
        "hello", "world", " ", "\t", "\r", "\n", "\r\n", "\b",
        "\x1b[31m", "\x1b[0m", "\x1b[2K", "\x1b[1G", "\x1b[3;5H",
        "\x1b[A", "\x1b[B", "\x1b[C", "\x1b[D", "\x1b[K", "\x1b[s", "\x1b[u",
        "\x1b]0;title\a", "\x1b]7;file://host/tmp\x1b\\", "\x1bPignored\x1b\\",
        "\x1b[99999;99999H", "é", "🚀");

    [Fact]
    public void AnsiPlainTextRenderer_ChunkSplitMatchesWholeStream()
    {
        var epoch = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        Gen.Select(AnsiTokenGen.Array[0, 40], Gen.Int[1, 11].Array[1, 20]).Sample((tokens, sizes) =>
        {
            var text = string.Concat(tokens);

            var wholeRenderer = new AnsiPlainTextRenderer();
            var wholeLines = new List<string>();
            foreach (var line in wholeRenderer.Feed(text, epoch))
                wholeLines.Add(line.Text);
            foreach (var line in wholeRenderer.Flush())
                wholeLines.Add(line.Text);

            var chunkRenderer = new AnsiPlainTextRenderer();
            var chunkLines = new List<string>();
            var offset = 0;
            var sizeIndex = 0;
            while (offset < text.Length)
            {
                var take = Math.Min(sizes[sizeIndex++ % sizes.Length], text.Length - offset);
                foreach (var line in chunkRenderer.Feed(text.Substring(offset, take), epoch))
                    chunkLines.Add(line.Text);
                offset += take;
            }
            foreach (var line in chunkRenderer.Flush())
                chunkLines.Add(line.Text);

            Assert.Equal(wholeLines, chunkLines);
        }, iter: DefaultIterations);
    }

    // ---- RemotePath & WindowsDownloadPath security invariants ----

    private static readonly Gen<string> PathSegmentGen = OneOf(
        "", ".", "..", "a", "etc", "var", "log.txt", "file name", "\0", "\x1b", "\x7f", "\u0085");

    [Fact]
    public void RemotePath_NormalizeIsIdempotentAndCanonical()
    {
        PathSegmentGen.Array[0, 10].Sample(segments =>
        {
            var raw = string.Join("/", segments);
            var normalized = RemotePath.Normalize(raw);

            Assert.StartsWith("/", normalized, StringComparison.Ordinal);
            if (normalized != "/")
                Assert.False(normalized.EndsWith('/'));
            Assert.DoesNotContain("//", normalized, StringComparison.Ordinal);
            Assert.DoesNotContain("/./", normalized + "/", StringComparison.Ordinal);
            Assert.DoesNotContain("/../", normalized + "/", StringComparison.Ordinal);
            Assert.Equal(normalized, RemotePath.Normalize(normalized));
        }, iter: DefaultIterations);
    }

    [Fact]
    public void RemotePath_FromUntrustedRejectsRelativeAndControlChars()
    {
        Gen.Select(Gen.Bool, PathSegmentGen.Array[0, 8]).Sample((leadingSlash, segments) =>
        {
            var raw = (leadingSlash ? "/" : "") + string.Join("/", segments);
            var parsed = RemotePath.FromUntrusted(raw);

            if (!raw.StartsWith('/') || raw.Any(char.IsControl))
            {
                Assert.Null(parsed);
            }
            else
            {
                Assert.NotNull(parsed);
                Assert.StartsWith("/", parsed, StringComparison.Ordinal);
                Assert.DoesNotContain(parsed, char.IsControl);
                Assert.Equal(parsed, RemotePath.Normalize(parsed));
            }
        }, iter: DefaultIterations);
    }

    [Fact]
    public void WindowsDownloadPath_CombineNeverEscapesRootOrAcceptsUnsafeNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "resesh-download-root");
        var sub = Path.Combine(root, "nested");
        var nameGen = Gen.OneOf(
            OneOf(
                "", ".", "..", "CON", "con.txt", "PRN", "AUX", "NUL", "COM1", "com9.log", "LPT1", "CONIN$", "CONOUT$",
                "a/b", @"a\b", "a:b", "a*b", "a?b", "a\"b", "a<b", "a>b", "a|b",
                "trail.", "trail ", "ctrl\x01x", "ok.txt", "report-2026.log", "dir.name"),
            Gen.String[Gen.Char['\x00', '\x7f'], 0, 24]);

        nameGen.Sample(name =>
        {
            try
            {
                var combined = WindowsDownloadPath.Combine(root, sub, name);
                var expectedPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
                Assert.StartsWith(expectedPrefix, combined, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Path.GetFullPath(sub), Path.GetDirectoryName(combined));
                Assert.True(WindowsDownloadPath.IsValidName(name));
            }
            catch (InvalidDataException)
            {
                Assert.False(WindowsDownloadPath.IsValidName(name));
            }
        }, iter: DefaultIterations);
    }

    // ---- SessionMerge.Rebase algebraic 3-way laws ----

    private static readonly Gen<TerminalOverrides?> OverridesGen = Gen.Select(
        OneOf<string?>(null, "Dracula", "Nord"),
        OneOf<int?>(null, 14, 16))
        .Select((theme, fontSize) => theme is null && fontSize is null
            ? null
            : new TerminalOverrides { Theme = theme, FontSize = fontSize });

    private static readonly Gen<Session> SessionGen = Gen.Select(
        Gen.Select(
            OneOf("alpha", "beta", "gamma"),
            OneOf("10.0.0.1", "10.0.0.2", "edge.lan"),
            OneOf(22, 2222),
            OneOf("ops", "admin", "root"),
            OneOf(AuthMethod.Password, AuthMethod.PrivateKey, AuthMethod.None)),
        Gen.Select(
            OneOf<string?>(null, "ubuntu", "none"),
            OneOf<string?>(null, "claude", "none"),
            Gen.Bool,
            OneOf(SessionKeeper.Tmux, SessionKeeper.Agent, SessionKeeper.ExperimentalAgent),
            OverridesGen))
        .Select((a, b) => new Session
        {
            Id = Guid.Empty,
            Name = a.Item1,
            Host = a.Item2,
            Port = a.Item3,
            Username = a.Item4,
            AuthMethod = a.Item5,
            Icon = b.Item1,
            Agent = b.Item2,
            Persistent = b.Item3,
            Keeper = b.Item4,
            Overrides = b.Item5,
        });

    [Fact]
    public void SessionMerge_SatisfiesThreeWayAlgebraicLaws()
    {
        Gen.Select(SessionGen, SessionGen, SessionGen).Sample((original, edited, latest) =>
        {
            // No local edits: latest wins verbatim.
            Assert.True(SessionMerge.SameValue(latest, SessionMerge.Rebase(original, original, latest)));

            // No remote edits: edited wins verbatim.
            Assert.True(SessionMerge.SameValue(edited, SessionMerge.Rebase(original, edited, original)));

            // Idempotency: rebasing the same edit twice yields the exact same result.
            var once = SessionMerge.Rebase(original, edited, latest);
            var twice = SessionMerge.Rebase(original, edited, once);
            Assert.True(SessionMerge.SameValue(once, twice));

            // Coupled persistence group never mixes halves from edited and latest.
            var matchesEditedPersistence = once.Persistent == edited.Persistent
                && once.Keeper == edited.Keeper;
            var matchesLatestPersistence = once.Persistent == latest.Persistent
                && once.Keeper == latest.Keeper;
            Assert.True(matchesEditedPersistence || matchesLatestPersistence);
        }, iter: DefaultIterations);
    }

    // ---- SplitLayout<int> stateful model-based invariants ----

    private enum SplitOpKind { Split, Remove, ResizeValid, ResizeInvalid }

    [Fact]
    public void SplitLayout_MaintainsTreeAndWeightInvariantsAcrossRandomSequences()
    {
        var opGen = Gen.Select(
            Gen.Enum<SplitOpKind>(),
            Gen.Int[0, 100],
            Gen.Enum<SplitDirection>(),
            Gen.Double[0.1, 10.0].Array[2, 5]);

        opGen.Array[1, 40].Sample(ops =>
        {
            var layout = new SplitLayout<int>(0);
            var live = new List<int> { 0 };
            var nextId = 1;

            foreach (var (kind, pick, direction, weights) in ops)
            {
                switch (kind)
                {
                    case SplitOpKind.Split:
                    {
                        var target = live[pick % live.Count];
                        var id = nextId++;
                        layout.Split(target, id, direction);
                        live.Add(id);
                        break;
                    }
                    case SplitOpKind.Remove when live.Count > 1:
                    {
                        var target = live[pick % live.Count];
                        Assert.True(layout.Remove(target));
                        live.Remove(target);
                        break;
                    }
                    case SplitOpKind.ResizeValid:
                    {
                        var branches = CollectBranches(layout.Root);
                        if (branches.Count > 0)
                        {
                            var branch = branches[pick % branches.Count];
                            var sized = Enumerable.Range(0, branch.Children.Count)
                                .Select(i => weights[i % weights.Length])
                                .ToList();
                            branch.SetSizes(sized);
                        }
                        break;
                    }
                    case SplitOpKind.ResizeInvalid:
                    {
                        var branches = CollectBranches(layout.Root);
                        if (branches.Count > 0)
                        {
                            var branch = branches[pick % branches.Count];
                            branch.SetSizes([double.NaN, -1.0]);
                            Assert.Empty(branch.Sizes);
                        }
                        break;
                    }
                }

                AssertSplitLayoutInvariants(layout, live);
            }
        }, iter: DefaultIterations);
    }

    private static List<SplitLayoutBranch<int>> CollectBranches(SplitLayoutNode<int> node)
    {
        var result = new List<SplitLayoutBranch<int>>();
        void Walk(SplitLayoutNode<int> current)
        {
            if (current is SplitLayoutBranch<int> branch)
            {
                result.Add(branch);
                foreach (var child in branch.Children)
                    Walk(child);
            }
        }
        Walk(node);
        return result;
    }

    private static void AssertSplitLayoutInvariants(SplitLayout<int> layout, List<int> expectedLive)
    {
        Assert.Null(layout.Root.Parent);
        var values = layout.Values;
        Assert.Equal(expectedLive.Count, values.Count);

        var seenNodes = new HashSet<SplitLayoutNode<int>>(ReferenceEqualityComparer.Instance);
        var seenValues = new HashSet<int>();

        void Verify(SplitLayoutNode<int> node, SplitLayoutBranch<int>? expectedParent)
        {
            Assert.True(seenNodes.Add(node), "SplitLayout contains a cycle or shared node.");
            Assert.Same(expectedParent, node.Parent);
            Assert.Same(layout, node.Owner);

            if (node is SplitLayoutLeaf<int> leaf)
            {
                Assert.True(seenValues.Add(leaf.Value), "Duplicate leaf value.");
                Assert.Contains(leaf.Value, values);
            }
            else if (node is SplitLayoutBranch<int> branch)
            {
                Assert.True(branch.Children.Count >= 2, "Branch must have at least 2 children.");
                if (expectedParent is not null)
                    Assert.NotEqual(expectedParent.Orientation, branch.Orientation);
                Assert.True(branch.Sizes.Count == 0 || branch.Sizes.Count == branch.Children.Count);
                foreach (var size in branch.Sizes)
                    Assert.True(double.IsFinite(size) && size > 0);
                foreach (var child in branch.Children)
                    Verify(child, branch);
            }
        }

        Verify(layout.Root, null);
        Assert.Equal(expectedLive.ToHashSet(), seenValues);
    }

    // ---- TabZoom partition & selection invariants ----

    private sealed class ZoomTab(int id)
    {
        public int Id { get; } = id;
    }

    [Fact]
    public void TabZoom_MergeAndPlanPreservePartitionOrderAndFocus()
    {
        Gen.Select(
            Gen.Int[1, 4],
            Gen.Int[1, 4].Array[1, 4],
            Gen.Bool.Array[1, 20],
            Gen.Bool.Array[1, 20],
            Gen.Int[0, 3],
            Gen.Int[0, 20],
            Gen.Bool.Array[1, 20])
            .Sample((groupCount, counts, initialPins, keepMask, addedCount, activePick, finalPins) =>
            {
                var nextId = 0;
                var groups = new List<IReadOnlyList<ZoomTab>>();
                var selected = new List<ZoomTab?>();
                var pinMap = new Dictionary<ZoomTab, bool>(ReferenceEqualityComparer.Instance);
                for (var g = 0; g < groupCount; g++)
                {
                    var list = new List<ZoomTab>();
                    var n = counts[g % counts.Length];
                    for (var i = 0; i < n; i++)
                    {
                        var tab = new ZoomTab(nextId);
                        pinMap[tab] = initialPins[nextId % initialPins.Length];
                        list.Add(tab);
                        nextId++;
                    }
                    groups.Add(list);
                    selected.Add(list[0]);
                }

                var snapshot = new TabZoomSnapshot<ZoomTab>(groups, selected, 0);
                var zoomed = TabZoom.Merge(groups, t => pinMap[t]).ToList();

                var allOriginal = groups.SelectMany(g => g).ToList();
                Assert.Equal(allOriginal.Count, zoomed.Count);
                Assert.True(IsPinnedFirst(zoomed, t => pinMap[t]));

                var current = new List<ZoomTab>();
                for (var i = 0; i < zoomed.Count; i++)
                {
                    if (keepMask[i % keepMask.Length])
                        current.Add(zoomed[i]);
                }
                for (var i = 0; i < addedCount; i++)
                {
                    var added = new ZoomTab(nextId++);
                    pinMap[added] = finalPins[added.Id % finalPins.Length];
                    current.Insert(current.Count == 0 ? 0 : activePick % (current.Count + 1), added);
                }
                foreach (var tab in current)
                    pinMap[tab] = finalPins[tab.Id % finalPins.Length];

                var active = current.Count > 0 ? current[activePick % current.Count] : null;
                var plan = TabZoom.Plan(snapshot, current, active, homeGroup: 0, t => pinMap[t]);

                Assert.Equal(groupCount, plan.Groups.Count);
                Assert.Equal(groupCount, plan.Selected.Count);

                var restored = plan.Groups.SelectMany(g => g).ToList();
                Assert.Equal(current.Count, restored.Count);
                Assert.Equal(
                    new HashSet<ZoomTab>(current, ReferenceEqualityComparer.Instance),
                    new HashSet<ZoomTab>(restored, ReferenceEqualityComparer.Instance));

                for (var g = 0; g < plan.Groups.Count; g++)
                {
                    Assert.True(IsPinnedFirst(plan.Groups[g], t => pinMap[t]));
                    if (plan.Groups[g].Count == 0)
                        Assert.Null(plan.Selected[g]);
                    else
                        Assert.Contains(plan.Selected[g], plan.Groups[g]);
                }

                Assert.InRange(plan.FocusedGroup, 0, groupCount - 1);
                if (active is not null)
                {
                    Assert.Same(active, plan.Selected[plan.FocusedGroup]);
                    Assert.Contains(active, plan.Groups[plan.FocusedGroup]);
                }
            }, iter: DefaultIterations);
    }

    private static bool IsPinnedFirst<T>(IReadOnlyList<T> items, Func<T, bool> isPinned)
    {
        var seenUnpinned = false;
        foreach (var item in items)
        {
            if (isPinned(item))
            {
                if (seenUnpinned)
                    return false;
            }
            else
            {
                seenUnpinned = true;
            }
        }
        return true;
    }

    // ---- AgentTracker stateful model-based invariants ----

    private enum AgentOp
    {
        CommandAgent,
        CommandShell,
        TitleAgent,
        TitleSpinner,
        TitleShell,
        ProcessesAgent,
        ProcessesEmpty,
        StructuredEvent,
        StructuredExit,
        ProgramStatus,
        Bell,
        UserInput,
        Viewed,
        ManualClaude,
        ManualNone,
        ManualAuto,
        DefaultNone,
        DefaultAuto,
        Ended,
    }

    [Fact]
    public void AgentTracker_PreservesPrecedenceAndSuppressionInvariants()
    {
        var programOk = ProgramStatus.ParseReport("state=done:app=pytest");
        Assert.NotNull(programOk);

        Gen.Enum<AgentOp>().Array[1, 35].Sample(ops =>
        {
            var tracker = new AgentTracker();
            var sawAdapter = false;

            foreach (var op in ops)
            {
                switch (op)
                {
                    case AgentOp.CommandAgent:
                        tracker.ObserveCommand("claude --resume");
                        sawAdapter = false;
                        break;
                    case AgentOp.CommandShell:
                        tracker.ObserveCommand("ls -la");
                        sawAdapter = false;
                        break;
                    case AgentOp.TitleAgent:
                        tracker.ObserveTitle("Claude Code");
                        break;
                    case AgentOp.TitleSpinner:
                        tracker.ObserveTitle("⠋ Claude Code");
                        break;
                    case AgentOp.TitleShell:
                        tracker.ObserveTitle("bash");
                        sawAdapter = false;
                        break;
                    case AgentOp.ProcessesAgent:
                        tracker.ObserveProcesses(["cmd", "codex"]);
                        break;
                    case AgentOp.ProcessesEmpty:
                        tracker.ObserveProcesses(["cmd"]);
                        sawAdapter = false;
                        break;
                    case AgentOp.StructuredEvent:
                        tracker.ObserveEvent(new AgentEvent("claude", AgentAttention.NeedsApproval, "approve tool", AgentSource.Structured));
                        if (!tracker.Suppressed)
                            sawAdapter = true;
                        break;
                    case AgentOp.StructuredExit:
                        tracker.ObserveEvent(new AgentEvent("claude", AgentAttention.None, null, AgentSource.Structured, Ended: true));
                        sawAdapter = false;
                        break;
                    case AgentOp.ProgramStatus:
                        tracker.ObserveProgramStatus(programOk);
                        break;
                    case AgentOp.Bell:
                        tracker.ObserveEvent(new AgentEvent(null, AgentAttention.Signal, null, AgentSource.Notification));
                        break;
                    case AgentOp.UserInput:
                        tracker.ObserveUserInput();
                        break;
                    case AgentOp.Viewed:
                        tracker.ObserveViewed();
                        break;
                    case AgentOp.ManualClaude:
                        tracker.SetManualOverride("claude");
                        break;
                    case AgentOp.ManualNone:
                        tracker.SetManualOverride(AgentIdentities.None);
                        sawAdapter = false;
                        break;
                    case AgentOp.ManualAuto:
                        tracker.SetManualOverride(null);
                        break;
                    case AgentOp.DefaultNone:
                        tracker.SessionDefault = AgentIdentities.None;
                        if (tracker.Suppressed)
                            sawAdapter = false;
                        break;
                    case AgentOp.DefaultAuto:
                        tracker.SessionDefault = null;
                        break;
                    case AgentOp.Ended:
                        tracker.ObserveEnded();
                        sawAdapter = false;
                        break;
                }

                var snap = tracker.Current;
                if (tracker.Suppressed)
                {
                    Assert.Equal(AgentSnapshot.Empty, snap);
                }
                else
                {
                    if (tracker.ManualOverride is { } manual && manual != AgentIdentities.None)
                    {
                        Assert.Equal(manual, snap.Key);
                        Assert.Equal(AgentSource.Manual, snap.Source);
                    }
                    if (!snap.IsAgent && snap.Program is null)
                    {
                        Assert.Equal(AgentAttention.None, snap.Attention);
                        Assert.Null(snap.Label);
                    }
                    if (!sawAdapter && snap.IsAgent)
                    {
                        Assert.True(snap.Attention is not (AgentAttention.NeedsApproval
                            or AgentAttention.NeedsAnswer
                            or AgentAttention.Complete
                            or AgentAttention.Failed));
                    }
                }
            }
        }, iter: DefaultIterations);
    }

    // ---- CommandHistoryStore differential fuzzing vs reference search ----

    [Fact]
    public void CommandHistoryStore_DifferentialSearchMatchesReferenceOnRandomQueries()
    {
        var dir = Directory.CreateTempSubdirectory("history-diff-tests").FullName;
        try
        {
            var now = new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
            var store = new CommandHistoryStore(dir);
            var corpus = new[]
            {
                new CommandHistoryEntry { Command = "systemctl status nginx", Output = "Active: active (running)", SessionName = "web-01", Target = "ops@10.0.1.10", StartedAt = now.AddMinutes(-10), ExitCode = 0 },
                new CommandHistoryEntry { Command = "journalctl -u nginx -n 50", Output = "bind() failed: Address already in use", SessionName = "web-01", Target = "ops@10.0.1.10", StartedAt = now.AddMinutes(-8), ExitCode = 1 },
                new CommandHistoryEntry { Command = "echo 'a\"b' AND OR NOT *", Output = "line1\n10.0.4.17\nfoo-bar_baz", SessionName = "db-02", Target = "pg@db-02.lan", StartedAt = now.AddMinutes(-6), ExitCode = 2 },
                new CommandHistoryEntry { Command = "ls -la /var/log", Output = "syslog\nauth.log", SessionName = "db-02", Target = "pg@db-02.lan", StartedAt = now.AddMinutes(-4), ExitCode = 0 },
                new CommandHistoryEntry { Command = "ping -c1 10.0.4.17", Output = "64 bytes from 10.0.4.17", SessionName = "edge", Target = "net@edge.lan", StartedAt = now.AddMinutes(-2), ExitCode = null },
            };
            foreach (var entry in corpus)
                store.Append(entry);
            var snapshot = store.Snapshot();

            var termGen = OneOf(
                "nginx", "status", "bind()", "10.0.4.17", "4.17", "a\"b", "AND", "OR", "NOT", "*", "^", ":",
                "exit:ok", "exit:fail", "exit:2", "web-01", "db-02", "foo", "bar", "zzz", "");

            Gen.Select(termGen.Array[0, 4], Gen.Bool).Sample((terms, searchOutput) =>
            {
                var query = new CommandHistoryQuery
                {
                    Text = string.Join(" ", terms),
                    SearchOutput = searchOutput,
                };
                var expected = CommandHistorySearch.Search(snapshot, query);
                var actual = store.Search(query);

                Assert.Equal(expected.TotalMatches, actual.TotalMatches);
                Assert.Equal(expected.Hits.Select(h => h.Entry.Id), actual.Hits.Select(h => h.Entry.Id));
                Assert.Equal(expected.Hits.Select(h => h.OutputMatches), actual.Hits.Select(h => h.OutputMatches));
            }, iter: DefaultIterations);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
