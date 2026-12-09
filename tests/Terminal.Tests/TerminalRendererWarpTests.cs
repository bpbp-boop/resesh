using System.Text;
using Resesh.Terminal.Native;

namespace Resesh.Terminal.Tests;

/// <summary>
/// Headless Direct2D/DirectWrite rendering tests running on a software WARP D3D11 device.
/// Verifies pixel-for-pixel equivalence between incremental dirty-row updates and full redraws,
/// margin extension, Trim() recovery, font/DPI scaling, and selection/search highlight rendering.
/// </summary>
public sealed class TerminalRendererWarpTests
{
    private const uint DefaultBg = 0x1E1E2E;
    private const uint DefaultFg = 0xCDD6F4;
    private const uint SelectionBg = 0x45475A;

    private static TerminalRenderer CreateRenderer(float emPixels = 14f, int cols = 32, int rows = 8, int originX = 6)
    {
        TerminalRenderer.UseWarpDevice = true;
        var renderer = new TerminalRenderer { OriginX = originX };
        renderer.SetFont("Consolas, Cascadia Mono", emPixels);
        var width = originX + cols * renderer.CellWidth + originX;
        var height = rows * renderer.CellHeight + 4;
        renderer.Resize(width, height, width, height);
        return renderer;
    }

    private static unsafe byte[] RenderFrame(
        TerminalRenderer renderer,
        TerminalCell[] cells,
        int cols,
        int rows,
        byte[] dirty,
        in GhosttyFrameInfo info,
        bool full,
        bool cursorShown = true,
        bool focused = true)
    {
        fixed (TerminalCell* pCells = cells)
        fixed (byte* pDirty = dirty)
        {
            Assert.True(renderer.Draw(pCells, cols, rows, pDirty, info,
                cursorShown, focused, SelectionBg, selectionForeground: null, full));
        }
        return renderer.ReadCanvasBgra();
    }

    private static unsafe (TerminalCell[] Cells, byte[] Dirty, GhosttyFrameInfo Info) ReadVtFrame(
        IntPtr term, ushort cols, ushort rows, int forceAll)
    {
        var cells = new TerminalCell[cols * rows];
        var dirty = new byte[rows];
        GhosttyFrameInfo info;
        fixed (TerminalCell* pCells = cells)
        fixed (byte* pDirty = dirty)
        {
            GhosttyNative.rvt_read_frame(term, pCells, cols, rows, pDirty, forceAll, &info);
        }
        return (cells, dirty, info);
    }

    private static unsafe void WriteVt(IntPtr term, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
            GhosttyNative.rvt_write(term, p, (nuint)bytes.Length);
    }

    private static uint PixelAt(byte[] bgra, int strideWidth, int x, int y)
    {
        var i = (y * strideWidth + x) * 4;
        // BGRA -> 0x00RRGGBB
        return ((uint)bgra[i + 2] << 16) | ((uint)bgra[i + 1] << 8) | bgra[i];
    }

    [WindowsNativeFact]
    public unsafe void IncrementalDirtyRowDraw_MatchesFullRedrawPixelForPixel()
    {
        Assert.Null(GhosttyNative.TryLoad());
        const ushort cols = 32, rows = 8;

        var term = GhosttyNative.rvt_new(cols, rows, 100, null, IntPtr.Zero);
        using var incremental = CreateRenderer(14f, cols, rows);
        using var reference = CreateRenderer(14f, cols, rows);
        try
        {
            // Initial frame: colored text, box drawing, underlines, ligature-like tokens, wide CJK.
            WriteVt(term,
                "\x1b[1;31mERROR\x1b[0m a->b === !=\r\n"
                + "┌──────────┐\r\n"
                + "│ \x1b[4:3mcurly\x1b[0m  │ \x1b[9mstrike\x1b[0m\r\n"
                + "└──────────┘ 日本語\r\n"
                + "\x1b[4:2mdouble\x1b[0m \x1b[53moverline\x1b[0m\r\n");

            var cells = new TerminalCell[cols * rows];
            var dirty = new byte[rows];
            GhosttyFrameInfo info1, info2;

            fixed (TerminalCell* pCells = cells)
            fixed (byte* pDirty = dirty)
            {
                GhosttyNative.rvt_read_frame(term, pCells, cols, rows, pDirty, forceAll: 1, &info1);
            }
            RenderFrame(incremental, cells, cols, rows, dirty, info1, full: true);

            // Second frame: mutate only rows 1 and 4 so most rows remain clean, reusing the cell
            // buffer and marking old/new cursor rows exactly as NativeTerminalSurface does.
            WriteVt(term, "\x1b[2;3H\x1b[32mUPDATED!\x1b[0m\x1b[5;1H\x1b[44;97mSTATUS OK\x1b[0m");
            fixed (TerminalCell* pCells = cells)
            fixed (byte* pDirty = dirty)
            {
                GhosttyNative.rvt_read_frame(term, pCells, cols, rows, pDirty, forceAll: 0, &info2);
            }
            if (info1.CursorY < rows) dirty[info1.CursorY] = 1;
            if (info2.CursorY < rows) dirty[info2.CursorY] = 1;
            Assert.Contains((byte)0, dirty); // verify at least one row stayed clean
            Assert.Contains((byte)1, dirty); // verify at least one row was dirty

            var incrementalPixels = RenderFrame(incremental, cells, cols, rows, dirty, info2, full: false);

            var allDirty = Enumerable.Repeat((byte)1, rows).ToArray();
            var referencePixels = RenderFrame(reference, cells, cols, rows, allDirty, info2, full: true);

            Assert.NotEmpty(incrementalPixels);
            Assert.Equal(referencePixels, incrementalPixels);
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void TrimAndRedraw_MatchesFreshFullDrawPixelForPixel()
    {
        Assert.Null(GhosttyNative.TryLoad());
        const ushort cols = 24, rows = 6;

        var term = GhosttyNative.rvt_new(cols, rows, 50, null, IntPtr.Zero);
        using var trimmed = CreateRenderer(14f, cols, rows);
        using var fresh = CreateRenderer(14f, cols, rows);
        try
        {
            WriteVt(term, "\x1b[36mHello\x1b[0m \x1b[43;30mWorld\x1b[0m\r\nLine 2 ──▶ ok");
            var (cells, dirty, info) = ReadVtFrame(term, cols, rows, forceAll: 1);

            RenderFrame(trimmed, cells, cols, rows, (byte[])dirty.Clone(), info, full: true);
            trimmed.Trim();
            var afterTrim = RenderFrame(trimmed, cells, cols, rows, (byte[])dirty.Clone(), info, full: false);
            var expected = RenderFrame(fresh, cells, cols, rows, (byte[])dirty.Clone(), info, full: true);

            Assert.Equal(expected, afterTrim);
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void AlternateScreenMarginExtension_PaintsMarginsAndSetsMarginColor()
    {
        const int cols = 16, rows = 4, originX = 6;
        const uint appBg = 0x223344;
        using var renderer = CreateRenderer(14f, cols, rows, originX);

        // Normal screen with default background: margin stays DefaultBg, MarginColor is null.
        var normalCells = new TerminalCell[cols * rows];
        Array.Fill(normalCells, new TerminalCell
        {
            Codepoint = ' ',
            Foreground = DefaultFg,
            Background = DefaultBg,
            Flags = TerminalCell.DefaultBackground,
        });
        var normalInfo = new GhosttyFrameInfo
        {
            DefaultForeground = DefaultFg,
            DefaultBackground = DefaultBg,
            CursorColor = DefaultFg,
            Alternate = 0,
        };
        var normalPixels = RenderFrame(renderer, normalCells, cols, rows, Enumerable.Repeat((byte)1, rows).ToArray(), normalInfo, full: true);
        Assert.Null(renderer.MarginColor);
        Assert.Equal(DefaultBg, PixelAt(normalPixels, renderer.PixelWidth, 1, 1));

        // Alternate screen painted in appBg: left/right/bottom margins extend in appBg.
        var altCells = new TerminalCell[cols * rows];
        Array.Fill(altCells, new TerminalCell
        {
            Codepoint = ' ',
            Foreground = DefaultFg,
            Background = appBg,
            Flags = 0,
        });
        var altInfo = normalInfo with { Alternate = 1 };
        var altPixels = RenderFrame(renderer, altCells, cols, rows, Enumerable.Repeat((byte)1, rows).ToArray(), altInfo, full: true);
        Assert.Equal(appBg, renderer.MarginColor);
        Assert.Equal(appBg, PixelAt(altPixels, renderer.PixelWidth, 1, 1));
        Assert.Equal(appBg, PixelAt(altPixels, renderer.PixelWidth, renderer.PixelWidth - 2, renderer.PixelHeight - 2));
    }

    [WindowsNativeFact]
    public unsafe void FontScalingAndHighlights_VisiblyAffectRenderedPixels()
    {
        const int cols = 16, rows = 3;
        using var small = CreateRenderer(14f, cols, rows);
        using var scaled = CreateRenderer(21f, cols, rows); // 150% DPI

        Assert.True(scaled.CellWidth > small.CellWidth);
        Assert.True(scaled.CellHeight > small.CellHeight);

        var plain = new TerminalCell[cols * rows];
        Array.Fill(plain, new TerminalCell
        {
            Codepoint = 'A',
            Foreground = DefaultFg,
            Background = DefaultBg,
            Flags = TerminalCell.DefaultBackground,
        });
        var info = new GhosttyFrameInfo
        {
            DefaultForeground = DefaultFg,
            DefaultBackground = DefaultBg,
            CursorColor = DefaultFg,
        };
        var plainPixels = RenderFrame(small, plain, cols, rows, Enumerable.Repeat((byte)1, rows).ToArray(), info, full: true);

        // Mark row 0 selected, row 1 search match, row 2 current search match.
        var highlighted = (TerminalCell[])plain.Clone();
        highlighted[0].Flags |= TerminalCell.Selected;
        highlighted[cols].Flags |= TerminalCell.Match;
        highlighted[2 * cols].Flags |= TerminalCell.MatchCurrent;
        var highlightedPixels = RenderFrame(small, highlighted, cols, rows, Enumerable.Repeat((byte)1, rows).ToArray(), info, full: true);

        Assert.NotEqual(plainPixels, highlightedPixels);
    }
}
