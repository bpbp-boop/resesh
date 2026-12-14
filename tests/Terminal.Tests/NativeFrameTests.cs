using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Resesh.Terminal.Native;

namespace Resesh.Terminal.Tests;

public sealed unsafe class NativeFrameTests
{
    [Fact]
    public void SelectionWinsOverFindButNeitherSpillsIntoTheMargin()
    {
        var cell = new TerminalCell { Background = 123, Flags = TerminalCell.Match | TerminalCell.MatchCurrent };
        var current = CellAppearance.BackgroundOf(cell, 42);
        cell.Flags = TerminalCell.Match;
        Assert.NotEqual(current, CellAppearance.BackgroundOf(cell, 42));
        cell.Flags |= TerminalCell.Selected;
        Assert.Equal(42u, CellAppearance.BackgroundOf(cell, 42));
        Assert.Equal(123u, CellAppearance.MarginBackgroundOf(cell));
        cell.Flags |= TerminalCell.DefaultBackground;
        Assert.Null(CellAppearance.MarginBackgroundOf(cell));
    }

    [WindowsNativeFact]
    public void HyperlinkHoverCoversEverySoftWrappedRow()
    {
        using var terminal = new NativeTerminal();
        const string uri = "https://example.com/login";
        terminal.Write("pre\u001b]8;;" + uri + "\u001b\\" + new string('x', 34) + "\u001b]8;;\u001b\\suffix");
        terminal.ReadFrame(forceAll: true);
        var buffer = new TerminalCommandBuffer(() => terminal.Handle);
        buffer.Refresh();
        foreach (var (x, y) in new[] { (3, 0), (8, 1), (4, 2) })
        {
            var hit = buffer.HyperlinkAt(x, y)!.Value;
            Assert.Equal(uri, hit.Uri);
            Assert.Equal([(0, 3, 16), (1, 0, 16), (2, 0, 5)], hit.Spans);
        }
        Assert.Null(buffer.HyperlinkAt(2, 0));
        Assert.Null(buffer.HyperlinkAt(5, 2));
    }

    [WindowsNativeFact]
    public void GraphemesComeFromTheFrameTheCellsWereReadFrom()
    {
        using var terminal = new NativeTerminal();
        const string family = "\U0001F468‍\U0001F469‍\U0001F467"; // man, ZWJ, woman, ZWJ, girl
        terminal.Write(family + " é");
        terminal.ReadFrame(forceAll: true);
        Assert.True(terminal.Cells[0].GraphemeLength > 1);
        Assert.Equal(family, terminal.GraphemeAt(0, 0));
        Assert.Equal("é", terminal.GraphemeAt(3, 0));
        Assert.Null(terminal.GraphemeAt(1, 0)); // the wide character's spacer
        Assert.Null(terminal.GraphemeAt(5, 0));

        // Newer output the renderer has not read yet must not leak into the frame it draws.
        terminal.Write("\u001b[H\u001b[2Jö");
        Assert.Equal(family, terminal.GraphemeAt(0, 0));
        terminal.ReadFrame();
        Assert.Equal("ö", terminal.GraphemeAt(0, 0));
        Assert.Null(terminal.GraphemeAt(3, 0));

        // Longer than the shim's stack buffer: every mark is kept.
        var stacked = "a" + string.Concat(Enumerable.Repeat("́̈", 30));
        terminal.Write("[H[2J" + stacked);
        terminal.ReadFrame();
        Assert.Equal(stacked, terminal.GraphemeAt(0, 0));
    }

    [WindowsNativeFact]
    public void PrefetchedLinesMatchLinesReadOneByOne()
    {
        using var terminal = new NativeTerminal();
        var text = new StringBuilder();
        for (var i = 0; i < 40; i++)
            text.Append(i % 7 == 3 ? "" : i % 5 == 0 ? "wrapped " + new string((char)('a' + i % 26), 30) + " 日本語 ✓" : $"line {i} ünïcödé").Append("\r\n");
        terminal.Write(text.ToString());
        var batched = new TerminalCommandBuffer(() => terminal.Handle);
        var single = new TerminalCommandBuffer(() => terminal.Handle);
        batched.Refresh();
        single.Refresh();
        Assert.True(batched.Length > 40);
        batched.Prefetch(0, batched.Length + 5); // past the end is clipped
        for (var line = 0; line < batched.Length; line++)
        {
            Assert.Equal(single.LineText(line), batched.LineText(line));
            Assert.Equal(single.IsWrapped(line), batched.IsWrapped(line));
        }
        Assert.Contains(Enumerable.Range(0, batched.Length), batched.IsWrapped);
    }

    [WindowsNativeFact]
    public void PrefetchPreservesWideTextAcrossByteAndRowLimits()
    {
        using var terminal = new NativeTerminal();
        GhosttyNative.rvt_resize(terminal.Handle, 240, 36, 8, 16);
        var rows = Enumerable.Range(0, 320)
            .Select(i => i % 9 == 0 ? "" : $"{i} " + new string('\u754c', 110))
            .ToArray();
        terminal.Write(string.Join("\r\n", rows));
        var handle = terminal.Handle;
        var buffer = new TerminalCommandBuffer(() => handle);
        buffer.Refresh();
        buffer.Prefetch(0, rows.Length);
        handle = IntPtr.Zero; // prove every row came from Prefetch, not single-line fallback
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i], buffer.LineText(i));
            Assert.False(buffer.IsWrapped(i));
        }
    }

    [WindowsNativeFact]
    public void PrefetchRetriesLinesLargerThanOneKilobyteAcrossBatchBoundaries()
    {
        using var terminal = new NativeTerminal();
        GhosttyNative.rvt_resize(terminal.Handle, 1200, 48, 8, 16);
        // Each row is ~1,500 UTF-8 bytes (> 1024), so a 16 KiB batch overflows mid-batch
        // while more than 1,024 bytes still remain; rvt_lines_text must stop and retry it.
        var rows = Enumerable.Range(0, 40)
            .Select(i => $"{i:D2} " + new string('\u754c', 500))
            .ToArray();
        terminal.Write(string.Join("\r\n", rows));
        var handle = terminal.Handle;
        var buffer = new TerminalCommandBuffer(() => handle);
        buffer.Refresh();
        buffer.Prefetch(0, rows.Length);
        handle = IntPtr.Zero;
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i], buffer.LineText(i));
            Assert.False(buffer.IsWrapped(i));
        }
    }

    [WindowsNativeFact]
    public void OutputSplitAcrossParseSlicesIsParsedWhole()
    {
        using var terminal = new NativeTerminal();
        var buffer = new TerminalCommandBuffer(() => terminal.Handle);
        // The shim parses in 4096-byte slices: put a 3-byte character and an SGR sequence
        // across each of the first two boundaries.
        var pad = new string('x', 4095) + "日" + new string('y', 4093) + "\u001b[31mred\u001b[0m end";
        terminal.Write(pad);
        buffer.Refresh();
        var all = string.Concat(Enumerable.Range(0, buffer.Length).Select(buffer.LineText));
        Assert.Contains("x日y", all);
        Assert.EndsWith("yred end", all);
    }

    [WindowsNativeFact]
    public void HyperlinkHoverStopsAtHardBreaksAndDifferentLinks()
    {
        using var terminal = new NativeTerminal();
        const string open = "\u001b]8;;https://example.com\u001b\\";
        const string close = "\u001b]8;;\u001b\\";
        terminal.Write(open + new string('a', 16) + close + "\r\n"
            + open + new string('b', 16) + close
            + "\u001b]8;;https://other.example\u001b\\next" + close);
        terminal.ReadFrame(forceAll: true);
        var buffer = new TerminalCommandBuffer(() => terminal.Handle);
        buffer.Refresh();
        Assert.Equal([(0, 0, 16)], buffer.HyperlinkAt(0, 0)!.Value.Spans);
        Assert.Equal([(1, 0, 16)], buffer.HyperlinkAt(0, 1)!.Value.Spans);
        Assert.Equal([(2, 0, 4)], buffer.HyperlinkAt(0, 2)!.Value.Spans);
    }

    [WindowsNativeFact]
    public void MarkersGrowBeyond4096AndKeepTheirIds()
    {
        using var terminal = new NativeTerminal();
        var markers = new uint[9000];
        for (var i = 0; i < markers.Length; i++)
        {
            markers[i] = GhosttyNative.rvt_marker_new(terminal.Handle, 0);
            Assert.Equal((uint)i + 1, markers[i]);
        }
        terminal.Write("line\r\nnext\r\n");
        foreach (var marker in markers)
            Assert.Equal(0, GhosttyNative.rvt_marker_line(terminal.Handle, marker));
        GhosttyNative.rvt_marker_free(terminal.Handle, markers[17]);
        Assert.Equal(-1, GhosttyNative.rvt_marker_line(terminal.Handle, markers[17]));
        Assert.Equal(markers[17], GhosttyNative.rvt_marker_new(terminal.Handle, 1));
        Assert.Equal(1, GhosttyNative.rvt_marker_line(terminal.Handle, markers[17]));
        Assert.Equal(-1, GhosttyNative.rvt_marker_line(terminal.Handle, uint.MaxValue));
        GhosttyNative.rvt_marker_free(terminal.Handle, uint.MaxValue);
        Assert.Equal(0, GhosttyNative.rvt_marker_line(terminal.Handle, markers[^1]));
    }

    [WindowsNativeFact]
    public void FrameReportsTheOsc22PointerShape()
    {
        using var terminal = new NativeTerminal();
        terminal.ReadFrame();
        Assert.Equal(GhosttyNative.MouseShapeText, terminal.Info.MouseShape);
        terminal.Write("\u001b]22;pointer\u001b\\");
        terminal.ReadFrame();
        Assert.Equal(3, terminal.Info.MouseShape);
        terminal.Write("\u001b]22;default\u0007");
        terminal.ReadFrame();
        Assert.Equal(0, terminal.Info.MouseShape);
    }

    [ThreadStatic] private static List<(int Kind, byte[] Data)>? t_events;

    [UnmanagedCallersOnly]
    private static void CollectEvent(IntPtr user, int kind, byte* data, nuint length) =>
        t_events?.Add((kind, new ReadOnlySpan<byte>(data, checked((int)length)).ToArray()));

    [WindowsNativeFact]
    public void ProgramStatusReportsReachTheHostAndTheProbeIsAnswered()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(80, 24, 100, &CollectEvent, IntPtr.Zero);
        try
        {
            void Write(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                fixed (byte* data = bytes)
                    GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            }
            string[] Oscs() => events.Where(e => e.Kind == (int)GhosttyEventKind.Osc)
                .Select(e => Encoding.UTF8.GetString(e.Data)).ToArray();

            // What oh-my-pi 18 sends at startup, byte for byte.
            Write("\u001b]7501;state=idle:app=omp\u001b\\");
            Assert.Equal(["7501;0;0;-1\u001F\u001Fomp\u001F\u001F"], Oscs());

            events.Clear();
            Write("\u001b]7501;state=blocked:kind=permission:app=terraform:msg=QXBwbHk/\u0007");
            Assert.Equal(["7501;3;1;-1\u001F\u001Fterraform\u001F\u001FApply?"], Oscs());

            // Programs that wait for support before reporting ask first.
            events.Clear();
            Write("\u001b]7501;?\u001b\\");
            var reply = Assert.Single(events, e => e.Kind == (int)GhosttyEventKind.Pty);
            Assert.StartsWith("\u001b]7501;", Encoding.UTF8.GetString(reply.Data));
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void KittyGraphicsProbeGetsNoReply()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(80, 24, 100, &CollectEvent, IntPtr.Zero);
        try
        {
            // The query kitty's icat and chafa send to detect image support.
            var bytes = Encoding.UTF8.GetBytes("\u001b_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\u001b\\");
            fixed (byte* data = bytes)
                GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            Assert.DoesNotContain(events, e => e.Kind == (int)GhosttyEventKind.Pty);
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void SizeQueriesAreAnswered()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(80, 24, 100, &CollectEvent, IntPtr.Zero);
        try
        {
            GhosttyNative.rvt_resize(handle, 100, 30, 9, 18);
            string Ask(string query)
            {
                events.Clear();
                var bytes = Encoding.UTF8.GetBytes(query);
                fixed (byte* data = bytes)
                    GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
                return Encoding.UTF8.GetString(Assert.Single(events, e => e.Kind == (int)GhosttyEventKind.Pty).Data);
            }

            // esctest2 asks for the size in cells before every test and waits for the answer.
            Assert.Equal("\u001b[8;30;100t", Ask("\u001b[18t"));
            Assert.Equal("\u001b[6;18;9t", Ask("\u001b[16t"));
            Assert.Equal("\u001b[4;540;900t", Ask("\u001b[14t"));        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void GlyphProtocolProbeAndRegistrationGetNoReply()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(80, 24, 100, &CollectEvent, IntPtr.Zero);
        try
        {
            // A support query, then a glyph registration for U+E0A0.
            var bytes = Encoding.UTF8.GetBytes("\u001b_25a1;s\u001b\\\u001b_25a1;r;cp=e0a0;AAAAAAAAAAAAAA==\u001b\\");
            fixed (byte* data = bytes)
                GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            Assert.DoesNotContain(events, e => e.Kind == (int)GhosttyEventKind.Pty);
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void ScrollbackCompressesOnceAskedAndAsksAgainAfterNewOutput()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(120, 40, 100_000, &CollectEvent, IntPtr.Zero);
        try
        {
            void Write(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                fixed (byte* data = bytes)
                    GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            }
            int Asks() => events.Count(e => e.Kind == (int)GhosttyEventKind.Compress);

            GhosttyNative.rvt_resident_bytes(handle);
            Assert.Equal(0, Asks()); // nothing to compress yet

            var log = new StringBuilder();
            for (var i = 0; i < 20_000; i++)
                log.Append("\u001b[32mINFO\u001b[0m request ").Append(i % 50).Append(" served from cache\r\n");
            Write(log.ToString());
            Write("more\r\n");
            Assert.Equal(1, Asks()); // scheduled once, not on every write

            var before = GhosttyNative.rvt_resident_bytes(handle);
            // The first call sees the second write and waits for the output to settle.
            Assert.Equal(GhosttyNative.CompressWait, GhosttyNative.rvt_compress(handle));
            var steps = 0;
            while (GhosttyNative.rvt_compress(handle) != GhosttyNative.CompressDone)
                Assert.True(++steps < 100_000);
            var after = GhosttyNative.rvt_resident_bytes(handle);
            Assert.True(after < before / 2, $"{before} bytes before compression, {after} after");

            Write("next\r\n");
            Assert.Equal(2, Asks());
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void ColdPagesShrinkDuringOutputAndAfterReadingHistory()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(120, 36, 10000, &CollectEvent, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, handle);
        try
        {
            void Write(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                fixed (byte* data = bytes)
                    GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            }
            int Asks() => events.Count(e => e.Kind == (int)GhosttyEventKind.Compress);
            void Drain()
            {
                for (var i = 0; i < 1000; ++i)
                    if (GhosttyNative.rvt_compress(handle) == GhosttyNative.CompressDone)
                        return;
                Assert.Fail("Compression did not finish");
            }

            Write("first line\r\n" + string.Concat(Enumerable.Repeat("running\r\n", 8000)));
            var initial = GhosttyNative.rvt_resident_bytes(handle);
            // The timer never sees a quiet interval. Each tick has more output.
            for (var tick = 0; tick < 100; tick++)
            {
                Write("still running\r\n");
                GhosttyNative.rvt_compress(handle);
            }
            Assert.True(GhosttyNative.rvt_resident_bytes(handle) < initial / 2);
            Drain();

            var buffer = new TerminalCommandBuffer(() => handle);
            buffer.Refresh();
            var before = Asks();
            buffer.Prefetch(buffer.Length - buffer.Rows, buffer.Rows);
            Assert.Equal(before, Asks());
            buffer.Prefetch(0, 300);
            Assert.Equal("first line", buffer.LineText(0));
            Assert.Equal("running", buffer.LineText(299));
            Assert.Equal(before + 1, Asks());
            Drain();

            fixed (byte* needle = "first line"u8)
                Assert.Equal(0, GhosttyNative.rvt_search_set(handle, needle, 10));
            Assert.Equal(before + 2, Asks());
            Drain();
            GhosttyNative.rvt_search_status(handle, out var total, out _);
            Assert.Equal((nuint)1, total);
            GhosttyNative.rvt_search_set(handle, null, 0);
            Drain();

            before = Asks();
            Assert.Equal(0, GhosttyNative.rvt_select_all(handle));
            var copy = GhosttyNative.rvt_selection_text(handle, out var length);
            try
            {
                Assert.StartsWith("first line", Encoding.UTF8.GetString(copy, checked((int)length)));
            }
            finally
            {
                GhosttyNative.rvt_free_buffer(copy, length);
            }
            GhosttyNative.rvt_select_clear(handle);
            Assert.Equal(before + 1, Asks());
            Drain();
            Assert.True(GhosttyNative.rvt_resident_bytes(handle) < initial / 2);

            before = Asks();
            var snapshot = GhosttyNative.rvt_format_vt(handle, out var size);
            GhosttyNative.rvt_free_buffer(snapshot, size);
            Assert.True(size > 0);
            Assert.Equal(before + 1, Asks());
            Drain();

            GhosttyNative.rvt_scroll(handle, 0, 0);
            buffer.Refresh();
            Assert.Equal(0, buffer.ViewportTop);
            Assert.Equal("first line", buffer.LineText(0));
            Assert.Equal("still running", buffer.LineText(8100));
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void KittyClipboardWritesCopyThePlainTextAndNeverReadTheClipboard()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(80, 24, 100, &CollectEvent, IntPtr.Zero);
        try
        {
            const string E = "\u001b", ST = "\u001b\\";
            void Write(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                fixed (byte* data = bytes)
                    GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            }
            string[] Of(GhosttyEventKind kind) => events.Where(e => e.Kind == (int)kind)
                .Select(e => Encoding.UTF8.GetString(e.Data)).ToArray();
            string Mime(string mime) => Convert.ToBase64String(Encoding.UTF8.GetBytes(mime));
            string Data(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

            // HTML first, then plain text in two chunks.
            Write(E + "]5522;type=write:id=c1" + ST
                + E + "]5522;type=wdata:mime=" + Mime("text/html") + ";" + Data("<b>hi</b>") + ST
                + E + "]5522;type=wdata:mime=" + Mime("text/plain;charset=utf-8") + ";" + Data("Ghost") + ST
                + E + "]5522;type=wdata:mime=" + Mime("text/plain;charset=utf-8") + ";" + Data("ty") + ST
                + E + "]5522;type=wdata" + ST);
            Assert.Equal(["Ghostty"], Of(GhosttyEventKind.Clipboard));
            Assert.Equal([E + "]5522;type=write:status=DONE:id=c1" + ST], Of(GhosttyEventKind.Pty));

            events.Clear();
            Write(E + "]5522;type=write:id=c2" + ST
                + E + "]5522;type=wdata:mime=" + Mime("text/html") + ";" + Data("<b>hi</b>") + ST
                + E + "]5522;type=wdata" + ST);
            Assert.Empty(Of(GhosttyEventKind.Clipboard));
            Assert.Equal([E + "]5522;type=write:status=ENOSYS:id=c2" + ST], Of(GhosttyEventKind.Pty));

            // A remote host must never read the local clipboard, or even list what it holds.
            events.Clear();
            Write(E + "]5522;type=read;" + Mime(".") + ST);
            Write(E + "]5522;type=read;" + Mime("text/plain") + ST);
            Write(E + "]52;c;?" + ST);
            Assert.All(Of(GhosttyEventKind.Pty), reply => Assert.Contains("status=EPERM", reply));
            Assert.Equal(2, Of(GhosttyEventKind.Pty).Length);
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void TrimmedNativeMarkersCanBeFreedAndReused()
    {
        using var terminal = new NativeTerminal();
        GhosttyNative.rvt_set_scrollback(terminal.Handle, 4);
        var marker = GhosttyNative.rvt_marker_new(terminal.Handle, 0);
        Assert.NotEqual(0u, marker);
        terminal.Write(string.Concat(Enumerable.Repeat("line\r\n", 10000)));
        Assert.Equal(-1, GhosttyNative.rvt_marker_line(terminal.Handle, marker));
        GhosttyNative.rvt_marker_free(terminal.Handle, marker);
        Assert.Equal(marker, GhosttyNative.rvt_marker_new(terminal.Handle, 0));
        Assert.Equal(0, GhosttyNative.rvt_marker_line(terminal.Handle, marker));
    }

    [WindowsNativeFact]
    public void NativeAdapterRetiresInvalidMarkersOnLineAndDisposedReads()
    {
        using var terminal = new NativeTerminal();
        GhosttyNative.rvt_set_scrollback(terminal.Handle, 4);
        var buffer = new TerminalCommandBuffer(() => terminal.Handle);
        var first = Assert.IsAssignableFrom<ICommandMarker>(buffer.CreateMarker(0));
        var second = Assert.IsAssignableFrom<ICommandMarker>(buffer.CreateMarker(0));
        terminal.Write(string.Concat(Enumerable.Repeat("line\r\n", 10000)));
        Assert.Equal(-1, first.Line);
        Assert.True(second.IsDisposed);
        var reused = GhosttyNative.rvt_marker_new(terminal.Handle, 0);
        Assert.Equal(2u, reused);
        first.Dispose();
        second.Dispose();
        Assert.Equal(0, GhosttyNative.rvt_marker_line(terminal.Handle, reused));
        GhosttyNative.rvt_marker_free(terminal.Handle, reused);
        buffer.Detach();
    }

    [WindowsNativeFact]
    public void NativeAdapterDetachFreesMarkersWhenTerminalIsReused()
    {
        using var terminal = new NativeTerminal();
        var buffer = new TerminalCommandBuffer(() => terminal.Handle);
        var first = Assert.IsAssignableFrom<ICommandMarker>(buffer.CreateMarker(0));
        var second = Assert.IsAssignableFrom<ICommandMarker>(buffer.CreateMarker(1));
        buffer.Detach();
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
        Assert.Equal(-1, GhosttyNative.rvt_marker_line(terminal.Handle, 1));
        Assert.Equal(-1, GhosttyNative.rvt_marker_line(terminal.Handle, 2));
        var reused = GhosttyNative.rvt_marker_new(terminal.Handle, 0);
        Assert.InRange(reused, 1u, 2u);
        first.Dispose();
        second.Dispose();
        buffer.Detach();
        Assert.Equal(0, GhosttyNative.rvt_marker_line(terminal.Handle, reused));
        GhosttyNative.rvt_marker_free(terminal.Handle, reused);
    }

    [WindowsNativeFact]
    public void SynchronizedOutputKeepsThePreviousFrameUntilReleased()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("old");
        Assert.True(terminal.ReadFrame(forceAll: true) > 0);
        var before = terminal.Info;
        Array.Clear(terminal.Dirty);
        terminal.Write("\u001b[?2026h\rnew");
        Assert.Equal(0, terminal.ReadFrame(forceAll: true));
        Assert.Equal(1, terminal.Info.RenderHeld);
        Assert.Equal(0, terminal.Info.Dirty);
        Assert.Equal(0, terminal.Info.DirtyRows);
        Assert.Equal((uint)'o', terminal.Cells[0].Codepoint);
        Assert.Equal(before.CursorX, terminal.Info.CursorX);
        Assert.All(terminal.Dirty, value => Assert.Equal(0, value));
        terminal.Write("\u001b[?2026l");
        Assert.True(terminal.ReadFrame() > 0);
        Assert.Equal(0, terminal.Info.RenderHeld);
        Assert.Equal((uint)'n', terminal.Cells[0].Codepoint);
        Assert.Equal((uint)'w', terminal.Cells[2].Codepoint);
    }

    [WindowsNativeFact]
    public void BackToBackSynchronizedFramesShowTheLastCompletedFrame()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("old");
        terminal.ReadFrame(forceAll: true);
        terminal.Write("\u001b[?2026h\rnew");
        Assert.Equal(0, terminal.ReadFrame()); // turned away: frame ends are snapshotted from now on
        // The next frame begins before the renderer looks again.
        terminal.Write("\u001b[?2026l\u001b[?2026h\rxyz");
        Assert.True(terminal.ReadFrame() > 0);
        Assert.Equal(1, terminal.Info.RenderHeld);
        Assert.Equal((uint)'n', terminal.Cells[0].Codepoint);
        Assert.Equal((uint)'w', terminal.Cells[2].Codepoint);
        // Nothing completed since: the frame stays put.
        Array.Clear(terminal.Dirty);
        Assert.Equal(0, terminal.ReadFrame());
        Assert.Equal(1, terminal.Info.RenderHeld);
        Assert.Equal((uint)'n', terminal.Cells[0].Codepoint);
        // An end-of-frame sequence split between two writes still counts.
        terminal.Write("\u001b[?20");
        terminal.Write("26l\u001b[?2026h\rabc");
        Assert.True(terminal.ReadFrame() > 0);
        Assert.Equal(1, terminal.Info.RenderHeld);
        Assert.Equal((uint)'x', terminal.Cells[0].Codepoint);
        terminal.Write("\u001b[?2026l");
        Assert.True(terminal.ReadFrame() > 0);
        Assert.Equal(0, terminal.Info.RenderHeld);
        Assert.Equal((uint)'a', terminal.Cells[0].Codepoint);
    }

    [WindowsNativeFact]
    public void ASynchronizedFrameFloodKeepsDrawingWholeFrames()
    {
        // notcurses' grid demo over SSH: large frames back to back, arriving in paced SSH-sized
        // reads more slowly than the renderer looks (once per composition). Each frame fills row 0 first and row 1
        // last with the same letter, so a torn frame shows two different letters.
        using var terminal = new NativeTerminal();
        var flood = new StringBuilder();
        for (var frame = 0; frame < 15; frame++)
        {
            var letter = (char)('A' + frame % 26);
            flood.Append("\u001b[?2026h\u001b[1;1H").Append(letter, NativeTerminal.Columns);
            for (var i = 0; i < 20000; i++)
                flood.Append("\u001b[3;1H0123456789");
            flood.Append("\u001b[2;1H").Append(letter, NativeTerminal.Columns).Append("\u001b[?2026l");
        }
        var bytes = Encoding.ASCII.GetBytes(flood.ToString());
        var writer = new Thread(() =>
        {
            fixed (byte* data = bytes)
            {
                for (var offset = 0; offset < bytes.Length; offset += 32768)
                {
                    GhosttyNative.rvt_write(terminal.Handle, data + offset, (nuint)Math.Min(32768, bytes.Length - offset));
                    Thread.Sleep(3);
                }
            }
        });
        writer.Start();
        var drawn = 0;
        while (writer.IsAlive)
        {
            Thread.Sleep(16);
            if (terminal.ReadFrame() == 0 || terminal.Info.RenderHeld == 0)
                continue;
            drawn++;
            Assert.Equal(terminal.Cells[0].Codepoint, terminal.Cells[NativeTerminal.Columns].Codepoint);
        }
        writer.Join();
        Assert.True(drawn >= 4, $"only {drawn} frames drawn during the flood");
    }

    [WindowsNativeFact]
    public void TerminalResetReleasesSynchronizedOutput()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("old");
        terminal.ReadFrame(forceAll: true);
        terminal.Write("\u001b[?2026h\rnew");
        Assert.Equal(0, terminal.ReadFrame());
        terminal.Write("\u001bcreset");
        Assert.True(terminal.ReadFrame(forceAll: true) > 0);
        Assert.Equal(0, terminal.Info.RenderHeld);
        Assert.Equal((uint)'r', terminal.Cells[0].Codepoint);
    }

    [WindowsNativeFact]
    public void SynchronizedOutputTimesOutWithoutFurtherOutput()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("old");
        terminal.ReadFrame(forceAll: true);
        terminal.Write("\u001b[?2026h\rnew");
        Assert.Equal(0, terminal.ReadFrame());
        Assert.Equal(1, terminal.Info.RenderHeld);
        var watch = Stopwatch.StartNew();
        while (terminal.Info.RenderHeld != 0 && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            Thread.Sleep(20);
            terminal.ReadFrame();
        }
        Assert.Equal(0, terminal.Info.RenderHeld);
        Assert.Equal((uint)'n', terminal.Cells[0].Codepoint);
        // The timeout resets the terminal mode as well as releasing this renderer's hold.
        terminal.Write("\u001b[?2026h\rnext");
        Assert.Equal(0, terminal.ReadFrame());
        Assert.Equal(1, terminal.Info.RenderHeld);
        Assert.Equal((uint)'w', terminal.Cells[2].Codepoint);
    }

    [WindowsNativeFact]
    public void ResizeReleasesSynchronizedOutput()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("old");
        terminal.ReadFrame(forceAll: true);
        terminal.Write("\u001b[?2026h\rnew");
        Assert.Equal(0, terminal.ReadFrame());
        GhosttyNative.rvt_resize(terminal.Handle, NativeTerminal.Columns, NativeTerminal.Rows, 8, 17);
        Assert.True(terminal.ReadFrame(forceAll: true) > 0);
        Assert.Equal(0, terminal.Info.RenderHeld);
        Assert.Equal((uint)'n', terminal.Cells[0].Codepoint);
    }

    [WindowsNativeFact]
    public void NativeShimHandlesDefensiveEdgeCasesCleanly()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("e\u0301");
        Assert.True(terminal.ReadFrame(forceAll: true) > 0);
        // Negative or zero capacity returns the cluster length without writing past out.
        var len = GhosttyNative.rvt_frame_graphemes(terminal.Handle, 0, 0, null, 0);
        Assert.Equal(2, len);
        Assert.Equal(2, GhosttyNative.rvt_frame_graphemes(terminal.Handle, 0, 0, null, -5));

        // Invalid gesture kind initializes out-params cleanly.
        var rc = GhosttyNative.rvt_gesture(terminal.Handle, 99, 0, 0, 0, 0, 0, 0, 0,
            out var autoscroll, out var clicks, out var dragged);
        Assert.Equal(-1, rc);
        Assert.Equal(0, autoscroll);
        Assert.Equal(0, clicks);
        Assert.Equal(0, dragged);
    }

    [WindowsNativeFact]
    public void ModeResetClearsStuckTuiModesAndPreservesScrollback()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var events = t_events = [];
        var handle = GhosttyNative.rvt_new(40, 6, 1000, &CollectEvent, IntPtr.Zero);
        var cells = new TerminalCell[40 * 6];
        var dirty = new byte[6];
        try
        {
            void Write(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                fixed (byte* data = bytes)
                    GhosttyNative.rvt_write(handle, data, (nuint)bytes.Length);
            }
            (int Rows, GhosttyFrameInfo Info) ReadFrame(bool forceAll = false)
            {
                GhosttyFrameInfo frame = default;
                fixed (TerminalCell* c = cells)
                fixed (byte* d = dirty)
                    return (GhosttyNative.rvt_read_frame(handle, c, 40, 6, d, forceAll ? 1 : 0, &frame), frame);
            }
            string EncodeKey(int vk, int mods, string text = "", uint unshifted = 0)
            {
                var utf8 = Encoding.UTF8.GetBytes(text);
                var output = stackalloc byte[64];
                int n;
                fixed (byte* u = utf8)
                    n = GhosttyNative.rvt_encode_key(handle, vk, mods, GhosttyNative.KeyPress, u, (nuint)utf8.Length, unshifted, output, 64);
                return n > 0 ? Encoding.ASCII.GetString(output, n) : "";
            }
            string EncodeWheelUp()
            {
                var output = stackalloc byte[64];
                var n = GhosttyNative.rvt_encode_mouse(handle, GhosttyNative.MousePress, 4, 0, 20, 20, 0, output, 64);
                return n > 0 ? Encoding.ASCII.GetString(output, n) : "";
            }
            string EncodeFocusIn()
            {
                var output = stackalloc byte[16];
                var n = GhosttyNative.rvt_focus(handle, 1, output, 16);
                return n > 0 ? Encoding.ASCII.GetString(output, n) : "";
            }

            GhosttyNative.rvt_resize(handle, 40, 6, 8, 16);
            // Put content into scrollback and place the cursor below row 0, with a stale saved
            // cursor at (0, 0) to prove primary-screen reset never invokes ?1049l/restoreCursor.
            Write("\u001b7");
            for (var i = 0; i < 8; i++)
                Write($"history-{i}\r\n");
            Write("chris@vm:~$ ");
            var (_, beforeInfo) = ReadFrame(forceAll: true);
            var promptCursorX = beforeInfo.CursorX;
            var promptCursorY = beforeInfo.CursorY;
            Assert.True(promptCursorY > 0);

            // Simulate a TUI that dies mid-stream leaving modes, hyperlink, pointer shape,
            // synchronized output and an unfinished OSC sequence behind.
            Write("\u001b[?1000h\u001b[?1006h\u001b[>1u\u001b[>3u\u001b[?2004h\u001b[?1004h\u001b[?1h\u001b[?25l"
                + "\u001b]22;pointer\u001b\\\u001b]8;;https://example.com\u001b\\\u001b[?2026h\u001b]2;unterminated");
            Assert.Equal(3, GhosttyNative.rvt_kitty_flags(handle));
            Assert.Equal(1, GhosttyNative.rvt_mouse_tracking(handle));
            Assert.Equal(1, GhosttyNative.rvt_bracketed_paste(handle));
            Assert.Equal("\u001b[99;5u", EncodeKey('C', GhosttyNative.ModCtrl, "c", 'c'));
            Assert.StartsWith("\u001b[<64;", EncodeWheelUp());
            Assert.Equal("\u001b[I", EncodeFocusIn());

            events.Clear();
            TerminalModeReset.Apply(handle);

            // Resetting modes must never generate replies back to the host.
            Assert.DoesNotContain(events, e => e.Kind == (int)GhosttyEventKind.Pty);

            Assert.Equal(0, GhosttyNative.rvt_kitty_flags(handle));
            Assert.Equal(0, GhosttyNative.rvt_mouse_tracking(handle));
            Assert.Equal(0, GhosttyNative.rvt_bracketed_paste(handle));
            Assert.Equal("\u0003", EncodeKey('C', GhosttyNative.ModCtrl, "c", 'c'));
            Assert.Equal("\u001b[A", EncodeKey(0x26, 0)); // normal cursor keys, not DECCKM (\eOA)
            Assert.Equal("", EncodeWheelUp());
            Assert.Equal("", EncodeFocusIn());

            var (rowsDrawn, afterInfo) = ReadFrame(forceAll: true);
            Assert.True(rowsDrawn > 0);
            Assert.Equal(0, afterInfo.RenderHeld);
            Assert.Equal(0, afterInfo.Alternate);
            Assert.Equal(1, afterInfo.CursorVisible);
            Assert.Equal(GhosttyNative.MouseShapeText, afterInfo.MouseShape);
            Assert.Equal(promptCursorX, afterInfo.CursorX);
            Assert.Equal(promptCursorY, afterInfo.CursorY);

            // Scrollback is preserved, and subsequent text lands outside the aborted OSC/hyperlink.
            Write("ok");
            var buffer = new TerminalCommandBuffer(() => handle);
            buffer.Refresh();
            Assert.Equal("history-0", buffer.LineText(0));
            Assert.Equal("chris@vm:~$ ok", buffer.LineText(buffer.CursorLine));
            Assert.Null(buffer.HyperlinkAt(promptCursorX, promptCursorY));
        }
        finally
        {
            GhosttyNative.rvt_free(handle);
            t_events = null;
        }
    }

    [WindowsNativeFact]
    public void ModeResetLeavesAlternateScreenAndClearsBothKittyStacks()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("line0\r\nline1\r\nprompt$ ");
        terminal.ReadFrame(forceAll: true);
        var savedX = terminal.Info.CursorX;
        var savedY = terminal.Info.CursorY;

        // Push Kitty keyboard on primary, enter alternate screen with ?1049h, push Kitty keyboard
        // again on alternate, and enable SGR mouse tracking.
        terminal.Write("\u001b[>1u\u001b[?1049h\u001b[>7u\u001b[?1002h\u001b[?1006h\u001b[1;1Halt-tui");
        terminal.ReadFrame(forceAll: true);
        Assert.Equal(1, terminal.Info.Alternate);
        Assert.Equal(7, GhosttyNative.rvt_kitty_flags(terminal.Handle));
        Assert.Equal(1, GhosttyNative.rvt_mouse_tracking(terminal.Handle));

        TerminalModeReset.Apply(terminal.Handle);
        terminal.ReadFrame(forceAll: true);

        Assert.Equal(0, terminal.Info.Alternate);
        Assert.Equal(0, GhosttyNative.rvt_kitty_flags(terminal.Handle));
        Assert.Equal(0, GhosttyNative.rvt_mouse_tracking(terminal.Handle));
        Assert.Equal(savedX, terminal.Info.CursorX);
        Assert.Equal(savedY, terminal.Info.CursorY);

        var buffer = new TerminalCommandBuffer(() => terminal.Handle);
        buffer.Refresh();
        Assert.Equal("prompt$", buffer.LineText(buffer.CursorLine));

        // Alternate screen's own Kitty keyboard stack was cleared too.
        terminal.Write("\u001b[?1049h");
        Assert.Equal(0, GhosttyNative.rvt_kitty_flags(terminal.Handle));
    }

    [WindowsNativeFact]
    public void ModeResetSequenceReplaysIdenticallyIntoARecordingTerminal()
    {
        using var live = new NativeTerminal();
        using var replay = new NativeTerminal();
        const string beforeDrop = "line0\r\nprompt$ \u001b[?1049h\u001b[>1u\u001b[?1000h\u001b[?1006hfullscreen";
        const string afterReconnect = "\r\nreconnected$ ";

        live.Write(beforeDrop);
        replay.Write(beforeDrop);

        var reset = TerminalModeReset.SequenceFor(live.Handle).ToArray();
        fixed (byte* p = reset)
        {
            GhosttyNative.rvt_write(live.Handle, p, (nuint)reset.Length);
            GhosttyNative.rvt_write(replay.Handle, p, (nuint)reset.Length);
        }

        live.Write(afterReconnect);
        replay.Write(afterReconnect);
        live.ReadFrame(forceAll: true);
        replay.ReadFrame(forceAll: true);

        Assert.Equal(0, replay.Info.Alternate);
        Assert.Equal(0, GhosttyNative.rvt_kitty_flags(replay.Handle));
        Assert.Equal(0, GhosttyNative.rvt_mouse_tracking(replay.Handle));
        Assert.Equal(live.Info.CursorX, replay.Info.CursorX);
        Assert.Equal(live.Info.CursorY, replay.Info.CursorY);

        var liveBuffer = new TerminalCommandBuffer(() => live.Handle);
        var replayBuffer = new TerminalCommandBuffer(() => replay.Handle);
        liveBuffer.Refresh();
        replayBuffer.Refresh();
        Assert.Equal(liveBuffer.LineText(liveBuffer.CursorLine), replayBuffer.LineText(replayBuffer.CursorLine));
        Assert.Equal("reconnected$", replayBuffer.LineText(replayBuffer.CursorLine));
    }

    [WindowsNativeFact]
    public void SearchStartsAtNewestAndClearingRemovesRulerTicks()
    {
        using var terminal = new NativeTerminal();
        terminal.Write("hit\r\nskip\r\nhit");
        var search = new NativeSearch();
        search.Set(terminal.Handle, "hit");
        var lines = search.Lines(terminal.Handle, out var current);
        Assert.Equal(2, lines.Length);
        Assert.Equal(2, current);
        search.Step(terminal.Handle, 1);
        search.Lines(terminal.Handle, out current);
        Assert.Equal(0, current);
        Assert.Equal("2 of 2", search.CountText(terminal.Handle));
        search.Set(terminal.Handle, "");
        Assert.Empty(search.Lines(terminal.Handle, out current));
        Assert.Equal(-1, current);
        Assert.Equal(2, lines.Length);
    }

    [Fact]
    public void CompressionReadsTheHandleUnderTheWriteGateAndStopsAfterTeardown()
    {
        var gate = new object();
        using var compressor = new ScrollbackCompressor(gate, () =>
        {
            Assert.True(Monitor.IsEntered(gate));
            return IntPtr.Zero;
        });
        Assert.Equal(GhosttyNative.CompressDone, compressor.Step());
        Assert.False(Monitor.IsEntered(gate));
    }

    [Fact]
    public void APartialWheelMovementIsDiscardedWhenDirectionReverses()
    {
        var pointer = new TerminalPointer();
        Assert.Equal(0, pointer.ConsumeWheel(35, notches: false));
        Assert.Equal(0, pointer.ConsumeWheel(-30, notches: false));
        Assert.Equal(-1, pointer.ConsumeWheel(-10, notches: false));
        Assert.Equal(0, pointer.ConsumeWheel(119, notches: true));
        Assert.Equal(1, pointer.ConsumeWheel(1, notches: true));
        Assert.Equal(3, pointer.ConsumeWheel(120, notches: false));
    }

    [Fact]
    public void ShiftExtendsOnlyWhenPlainClicksSelect()
    {
        Assert.Equal(3, TerminalPointer.Flags(GestureKind.Press, alt: true, shift: true, shiftSelects: false));
        Assert.Equal(1, TerminalPointer.Flags(GestureKind.Press, alt: true, shift: true, shiftSelects: true));
        Assert.Equal(0, TerminalPointer.Flags(GestureKind.Drag, alt: false, shift: true, shiftSelects: false));
    }

    private sealed class NativeTerminal : IDisposable
    {
        public const ushort Columns = 16, Rows = 4;
        public IntPtr Handle { get; }
        public TerminalCell[] Cells { get; } = new TerminalCell[Columns * Rows];
        public byte[] Dirty { get; } = new byte[Rows];
        public GhosttyFrameInfo Info;

        public NativeTerminal()
        {
            Assert.Null(GhosttyNative.TryLoad());
            Handle = GhosttyNative.rvt_new(Columns, Rows, 10000, null, IntPtr.Zero);
            Assert.NotEqual(IntPtr.Zero, Handle);
        }

        public void Write(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            fixed (byte* data = bytes)
                GhosttyNative.rvt_write(Handle, data, (nuint)bytes.Length);
        }

        public int ReadFrame(bool forceAll = false)
        {
            fixed (TerminalCell* cells = Cells)
            fixed (byte* dirty = Dirty)
            fixed (GhosttyFrameInfo* info = &Info)
                return GhosttyNative.rvt_read_frame(Handle, cells, Columns, Rows, dirty, forceAll ? 1 : 0, info);
        }

        public string? GraphemeAt(int x, int y)
        {
            var buffer = new uint[256];
            fixed (uint* codepoints = buffer)
            {
                var n = GhosttyNative.rvt_frame_graphemes(Handle, (ushort)x, (ushort)y, codepoints, buffer.Length);
                return n <= 0 ? null : string.Concat(buffer.Take(n).Select(c => char.ConvertFromUtf32((int)c)));
            }
        }

        public void Dispose() => GhosttyNative.rvt_free(Handle);
    }
}
