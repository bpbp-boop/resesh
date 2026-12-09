using System.Text;
using CsCheck;
using Resesh.Core.Sftp;
using Resesh.Terminal;
using Resesh.Terminal.Native;

namespace Resesh.Terminal.Tests;

/// <summary>
/// Property-based and differential tests for the terminal parsers, highlighter, and native VT shim.
/// </summary>
public sealed class TerminalPropertyTests
{
    private const int DefaultIterations = 200;

    private static Gen<T> OneOf<T>(params T[] items) =>
        Gen.Int[0, items.Length - 1].Select(i => items[i]);

    // ---- Differential fuzzing: Core's Osc3008ContextParser vs Terminal's CommandTracker.ParseOsc3008 ----

    private static readonly Gen<string> Osc3008PieceGen = OneOf(
        "start=", "end=", "other=",
        "ctx-1", "abc\\x3bdef", "a\\x5cb", "bad\\x20", "bad\\q", "",
        new string('x', 65),
        ";type=command", ";type=shell", ";type=bogus",
        ";exit=success", ";exit=failure", ";exit=crash", ";exit=interrupt", ";exit=nope",
        ";status=0", ";status=255", ";status=256", ";status=-1", ";status=abc",
        ";cwd=/var/log", ";hostname=web-01", ";unknown=1", ";novalue",
        "\x07", "\x1b", "\x7f", "\u0085", "é");

    [Fact]
    public void Osc3008Parsers_AgreeOnRandomAndAdversarialPayloads()
    {
        Osc3008PieceGen.Array[0, 8].Sample(pieces =>
        {
            var payload = string.Concat(pieces);
            var coreOk = Osc3008ContextParser.TryParse(payload, out var core);
            var term = CommandTracker.ParseOsc3008(payload);

            Assert.Equal(coreOk, term is not null);
            if (coreOk && term is { } t && core is not null)
            {
                var expectedAction = core.Action == Osc3008ContextAction.Start ? "start" : "end";
                Assert.Equal(expectedAction, t.Action);
                Assert.Equal(core.Id, t.Id);
                Assert.Equal(core.Type, t.Type);
                Assert.Equal(core.Exit, t.Exit);
                Assert.Equal(core.Status, t.Status);
            }
        }, iter: 400);
    }

    // ---- Highlighter invariants: cache parity + never split wide chars ----

    [Fact]
    public void Highlighter_PreservesWideCharPairsAndMatchesColdAndCachedScans()
    {
        var tokenGen = OneOf(
            (Cp: (uint)'E', Wide: false),
            (Cp: (uint)'R', Wide: false),
            (Cp: (uint)'O', Wide: false),
            (Cp: (uint)'1', Wide: false),
            (Cp: (uint)'2', Wide: false),
            (Cp: (uint)'.', Wide: false),
            (Cp: (uint)' ', Wide: false),
            (Cp: 0u, Wide: false),
            (Cp: 0x4E2Du, Wide: true),   // 中 (CJK wide)
            (Cp: 0x1F680u, Wide: true)); // 🚀 (surrogate pair + wide)

        var rules = new TerminalHighlight[]
        {
            new("err", "ERR|ERO", "#ff5555", Bold: true, Underline: true),
            new("num", @"\d+(\.\d+)?", "#50fa7b"),
            new("cjk", "中+", "#8be9fd", Bold: true),
            new("emoji", "🚀", "#ffb86c", Underline: true),
        };

        tokenGen.Array[1, 30].Sample(tokens =>
        {
            var cells = new List<TerminalCell>();
            foreach (var (cp, wide) in tokens)
            {
                if (wide)
                {
                    cells.Add(new TerminalCell { Codepoint = cp, Wide = TerminalCell.WideChar, Foreground = 0xFFFFFF, Background = 0x101010 });
                    cells.Add(new TerminalCell { Codepoint = 0, Wide = TerminalCell.SpacerTail, Foreground = 0xFFFFFF, Background = 0x101010 });
                }
                else
                {
                    cells.Add(new TerminalCell { Codepoint = cp, Wide = TerminalCell.Narrow, Foreground = 0xFFFFFF, Background = 0x101010 });
                }
            }

            var cold = cells.ToArray();
            var cached = cells.ToArray();
            var highlighter = new Highlighter();
            highlighter.SetRules(rules);

            highlighter.ApplyRow(cold, null);
            highlighter.ApplyRow(cached, null);

            // Cold scan and cached scan must be bit-identical.
            Assert.Equal(cold, cached);

            // Wide-character lead and spacer tail must always receive identical styling.
            for (var x = 0; x + 1 < cold.Length; x++)
            {
                if (cold[x].Wide == TerminalCell.WideChar && cold[x + 1].Wide == TerminalCell.SpacerTail)
                {
                    Assert.Equal(cold[x].Foreground, cold[x + 1].Foreground);
                    Assert.Equal(cold[x].Background, cold[x + 1].Background);
                    Assert.Equal(cold[x].UnderlineColor, cold[x + 1].UnderlineColor);
                    Assert.Equal(cold[x].Flags, cold[x + 1].Flags);
                }
            }
        }, iter: DefaultIterations);
    }

    // ---- Native rvt_write chunk-split invariance ----

    private static readonly Gen<string> VtPieceGen = OneOf(
        "hello ", "world\r\n", "\x1b[31mred\x1b[0m", "\x1b[1;4mbold\x1b[0m",
        "\x1b[?2026h", "\x1b[?2026l", "\x1b[2J\x1b[H", "\x1b[2;4HXY",
        "日本語", "🚀", "\t", "\b");

    [WindowsNativeFact]
    public unsafe void NativeShim_RvtWriteChunkSplitMatchesWholeStream()
    {
        Assert.Null(GhosttyNative.TryLoad());
        const ushort cols = 40, rows = 10;

        Gen.Select(VtPieceGen.Array[1, 25], Gen.Int[1, 13].Array[1, 16]).Sample((pieces, sizes) =>
        {
            // Always close any open synchronized-output hold so both terminals settle cleanly.
            var bytes = Encoding.UTF8.GetBytes(string.Concat(pieces) + "\x1b[?2026l");

            var whole = GhosttyNative.rvt_new(cols, rows, 100, null, IntPtr.Zero);
            var chunked = GhosttyNative.rvt_new(cols, rows, 100, null, IntPtr.Zero);
            try
            {
                fixed (byte* p = bytes)
                    GhosttyNative.rvt_write(whole, p, (nuint)bytes.Length);

                var offset = 0;
                var sizeIndex = 0;
                while (offset < bytes.Length)
                {
                    var take = Math.Min(sizes[sizeIndex++ % sizes.Length], bytes.Length - offset);
                    fixed (byte* p = &bytes[offset])
                        GhosttyNative.rvt_write(chunked, p, (nuint)take);
                    offset += take;
                }

                var wholeCells = new TerminalCell[cols * rows];
                var chunkCells = new TerminalCell[cols * rows];
                var dirtyA = new byte[rows];
                var dirtyB = new byte[rows];
                GhosttyFrameInfo infoA, infoB;

                fixed (TerminalCell* a = wholeCells)
                fixed (TerminalCell* b = chunkCells)
                fixed (byte* da = dirtyA)
                fixed (byte* db = dirtyB)
                {
                    GhosttyNative.rvt_read_frame(whole, a, cols, rows, da, 1, &infoA);
                    GhosttyNative.rvt_read_frame(chunked, b, cols, rows, db, 1, &infoB);
                }

                Assert.Equal(wholeCells, chunkCells);
                Assert.Equal(infoA.CursorX, infoB.CursorX);
                Assert.Equal(infoA.CursorY, infoB.CursorY);
                Assert.Equal(infoA.Alternate, infoB.Alternate);
            }
            finally
            {
                GhosttyNative.rvt_free(whole);
                GhosttyNative.rvt_free(chunked);
            }
        }, iter: 80);
    }
}
