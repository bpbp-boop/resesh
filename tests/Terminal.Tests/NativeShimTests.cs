using System.Runtime.InteropServices;
using System.Text;
using Resesh.Terminal.Native;

namespace Resesh.Terminal.Tests;

/// <summary>
/// Direct coverage for the reseshvt.c RVT_API surface that NativeFrameTests does not exercise:
/// search, selection gestures, VT keyframe formatting, colors, viewport scroll, key/mouse/focus
/// encoding, and concurrent multi-thread stress across write/read/resize/compress/markers.
/// </summary>
public sealed class NativeShimTests
{
    private static unsafe void Write(IntPtr term, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
            GhosttyNative.rvt_write(term, p, (nuint)bytes.Length);
    }

    private static unsafe string? SelectionText(IntPtr term)
    {
        var ptr = GhosttyNative.rvt_selection_text(term, out var len);
        if (ptr == null)
            return null;
        try
        {
            return Encoding.UTF8.GetString(ptr, (int)len);
        }
        finally
        {
            GhosttyNative.rvt_free_buffer(ptr, len);
        }
    }

    [WindowsNativeFact]
    public unsafe void Search_FindsStepsAndListsMatchesAcrossScrollback()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var term = GhosttyNative.rvt_new(30, 4, 100, null, IntPtr.Zero);
        try
        {
            Write(term, "alpha error one\r\nplain line\r\nbeta ERROR two\r\ngamma\r\ndelta error three\r\n");
            var needle = Encoding.UTF8.GetBytes("error");
            fixed (byte* p = needle)
                Assert.Equal(0, GhosttyNative.rvt_search_set(term, p, (nuint)needle.Length));

            GhosttyNative.rvt_search_status(term, out var total, out var current);
            Assert.Equal((nuint)3, total);

            GhosttyNative.rvt_search_step(term, 1);
            GhosttyNative.rvt_search_status(term, out total, out current);
            Assert.Equal((nuint)3, total);
            Assert.InRange(current, (nuint)1, (nuint)3);

            var lines = new int[16];
            int count, currentLine;
            fixed (int* pl = lines)
                count = GhosttyNative.rvt_search_lines(term, pl, lines.Length, out currentLine);
            Assert.Equal(3, count);
            Assert.True(currentLine >= 0);

            // Clearing needle resets search status to 0.
            Assert.Equal(0, GhosttyNative.rvt_search_set(term, null, 0));
            GhosttyNative.rvt_search_status(term, out total, out current);
            Assert.Equal((nuint)0, total);
            Assert.Equal((nuint)0, current);
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void Gesture_DoubleClickSelectsWord_TripleClickSelectsLine_DragSelectsRange()
    {
        Assert.Null(GhosttyNative.TryLoad());
        const ushort cols = 30, rows = 4;
        const uint cw = 8, ch = 16;
        var term = GhosttyNative.rvt_new(cols, rows, 50, null, IntPtr.Zero);
        try
        {
            GhosttyNative.rvt_resize(term, cols, rows, cw, ch);
            Write(term, "hello world-token end\r\nsecond line");

            // Double-click on "world" (col 7, row 0).
            GhosttyNative.rvt_gesture(term, 0, 7 * cw + 2, 4, 7, 0, 1_000_000_000ul, 0, 0, out _, out var clicks1, out _);
            GhosttyNative.rvt_gesture(term, 1, 7 * cw + 2, 4, 7, 0, 1_050_000_000ul, 0, 0, out _, out _, out _);
            var rc2 = GhosttyNative.rvt_gesture(term, 0, 7 * cw + 2, 4, 7, 0, 1_150_000_000ul, 0, 0, out _, out var clicks2, out _);
            GhosttyNative.rvt_gesture(term, 1, 7 * cw + 2, 4, 7, 0, 1_200_000_000ul, 0, 0, out _, out _, out _);
            Assert.Equal(1, clicks1);
            Assert.Equal(2, clicks2);
            Assert.Equal(1, rc2);
            var word = SelectionText(term);
            Assert.NotNull(word);
            Assert.Contains("world", word);

            // Triple-click within double-click interval selects the full line.
            var rc3 = GhosttyNative.rvt_gesture(term, 0, 7 * cw + 2, 4, 7, 0, 1_300_000_000ul, 0, 0, out _, out var clicks3, out _);
            GhosttyNative.rvt_gesture(term, 1, 7 * cw + 2, 4, 7, 0, 1_350_000_000ul, 0, 0, out _, out _, out _);
            Assert.Equal(3, clicks3);
            Assert.Equal(1, rc3);
            var line = SelectionText(term);
            Assert.NotNull(line);
            Assert.Contains("hello world-token end", line);

            // Clear selection and drag across "hello".
            GhosttyNative.rvt_select_clear(term);
            Assert.Null(SelectionText(term));

            GhosttyNative.rvt_gesture(term, 0, 1, 4, 0, 0, 3_000_000_000ul, 0, 0, out _, out _, out _);
            var dragRc = GhosttyNative.rvt_gesture(term, 2, 5 * cw - 1, 4, 4, 0, 3_050_000_000ul, 0, 0, out _, out _, out var dragged);
            GhosttyNative.rvt_gesture(term, 1, 5 * cw - 1, 4, 4, 0, 3_100_000_000ul, 0, 0, out _, out _, out _);
            Assert.Equal(1, dragRc);
            Assert.Equal(1, dragged);
            var draggedText = SelectionText(term);
            Assert.NotNull(draggedText);
            Assert.Contains("hell", draggedText);
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void FormatVt_ReplaysScreenAndStylesIntoFreshTerminal()
    {
        Assert.Null(GhosttyNative.TryLoad());
        const ushort cols = 30, rows = 5;
        var source = GhosttyNative.rvt_new(cols, rows, 50, null, IntPtr.Zero);
        var replay = GhosttyNative.rvt_new(cols, rows, 50, null, IntPtr.Zero);
        try
        {
            Write(source, "\x1b[1;32mHEADER\x1b[0m\r\nrow 1\r\n\x1b[4munderlined\x1b[0m");
            var vtPtr = GhosttyNative.rvt_format_vt(source, out var vtLen);
            Assert.True(vtPtr != null && vtLen > 0);
            try
            {
                GhosttyNative.rvt_write(replay, vtPtr, vtLen);
            }
            finally
            {
                GhosttyNative.rvt_free_buffer(vtPtr, vtLen);
            }

            var srcCells = new TerminalCell[cols * rows];
            var repCells = new TerminalCell[cols * rows];
            var dirty = new byte[rows];
            GhosttyFrameInfo srcInfo, repInfo;
            fixed (TerminalCell* a = srcCells)
            fixed (TerminalCell* b = repCells)
            fixed (byte* d = dirty)
            {
                GhosttyNative.rvt_read_frame(source, a, cols, rows, d, 1, &srcInfo);
                GhosttyNative.rvt_read_frame(replay, b, cols, rows, d, 1, &repInfo);
            }

            Assert.Equal(srcCells, repCells);
            Assert.Equal(srcInfo.CursorX, repInfo.CursorX);
            Assert.Equal(srcInfo.CursorY, repInfo.CursorY);
        }
        finally
        {
            GhosttyNative.rvt_free(source);
            GhosttyNative.rvt_free(replay);
        }
    }

    [WindowsNativeFact]
    public unsafe void SetColorsAndScroll_UpdateFrameInfoAndViewport()
    {
        Assert.Null(GhosttyNative.TryLoad());
        const ushort cols = 20, rows = 4;
        var term = GhosttyNative.rvt_new(cols, rows, 100, null, IntPtr.Zero);
        try
        {
            var palette = new uint[16];
            for (var i = 0; i < 16; i++)
                palette[i] = (uint)(0x101010 * (i + 1));
            fixed (uint* pp = palette)
                GhosttyNative.rvt_set_colors(term, 0xAABBCC, 0x112233, 0xDDEEFF, pp);

            for (var i = 0; i < 20; i++)
                Write(term, $"line-{i:D2}\r\n");

            var cells = new TerminalCell[cols * rows];
            var dirty = new byte[rows];
            GhosttyFrameInfo info;
            fixed (TerminalCell* c = cells)
            fixed (byte* d = dirty)
            {
                GhosttyNative.rvt_read_frame(term, c, cols, rows, d, 1, &info);
                Assert.Equal(0xAABBCCu, info.DefaultForeground);
                Assert.Equal(0x112233u, info.DefaultBackground);
                Assert.Equal(0xDDEEFFu, info.CursorColor);
                Assert.True(info.ScrollOffset > 0);

                GhosttyNative.rvt_scroll(term, GhosttyNative.ScrollTop, 0);
                GhosttyNative.rvt_read_frame(term, c, cols, rows, d, 1, &info);
                Assert.Equal(0ul, info.ScrollOffset);

                GhosttyNative.rvt_scroll(term, GhosttyNative.ScrollDelta, 3);
                GhosttyNative.rvt_read_frame(term, c, cols, rows, d, 1, &info);
                Assert.Equal(3ul, info.ScrollOffset);

                GhosttyNative.rvt_scroll(term, GhosttyNative.ScrollBottom, 0);
                GhosttyNative.rvt_read_frame(term, c, cols, rows, d, 1, &info);
                Assert.Equal(info.ScrollTotal - info.ScrollLength, info.ScrollOffset);
            }
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void EncodeKeyMouseAndFocus_RespectTerminalModes()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var term = GhosttyNative.rvt_new(40, 10, 50, null, IntPtr.Zero);
        try
        {
            GhosttyNative.rvt_resize(term, 40, 10, 8, 16);
            var buf = new byte[64];
            fixed (byte* p = buf)
            {
                // Legacy Ctrl+C -> 0x03.
                Assert.Equal(0, GhosttyNative.rvt_kitty_flags(term));
                var n = GhosttyNative.rvt_encode_key(term, 'C', GhosttyNative.ModCtrl, GhosttyNative.KeyPress, null, 0, 'c', p, (nuint)buf.Length);
                Assert.Equal(1, n);
                Assert.Equal(0x03, buf[0]);

                // Enable Kitty disambiguate mode (CSI > 1 u): Ctrl+C encodes as CSI 99;5u.
                Write(term, "\x1b[>1u");
                Assert.Equal(1, GhosttyNative.rvt_kitty_flags(term));
                n = GhosttyNative.rvt_encode_key(term, 'C', GhosttyNative.ModCtrl, GhosttyNative.KeyPress, null, 0, 'c', p, (nuint)buf.Length);
                Assert.Equal("\x1b[99;5u", Encoding.ASCII.GetString(buf, 0, n));
                Write(term, "\x1b[<u");
                Assert.Equal(0, GhosttyNative.rvt_kitty_flags(term));

                // modifyOtherKeys state 2 (CSI > 4 ; 2 m) is reported and encodes Shift+Enter as CSI 27;2;13~.
                Assert.Equal(0, GhosttyNative.rvt_modify_other_keys_state_2(term));
                Write(term, "\x1b[>4;2m");
                Assert.Equal(1, GhosttyNative.rvt_modify_other_keys_state_2(term));
                n = GhosttyNative.rvt_encode_key(term, 0x0D, GhosttyNative.ModShift, GhosttyNative.KeyPress, null, 0, 0x0D, p, (nuint)buf.Length);
                Assert.Equal("\x1b[27;2;13~", Encoding.ASCII.GetString(buf, 0, n));
                Write(term, "\x1b[>4;0m");
                Assert.Equal(0, GhosttyNative.rvt_modify_other_keys_state_2(term));

                // win32-input-mode (DECSET 9001): precedence, Windows key records, releases, and mode reset.
                int usedWin32 = 0;
                Assert.Equal(0, GhosttyNative.rvt_win32_input(term));
                Assert.Equal(-1, GhosttyNative.rvt_encode_key_win32(term, 0xDF, 0, 0, 0, GhosttyNative.KeyPress, null, 0, 0, 1, 0, 0, &usedWin32, p, (nuint)buf.Length));
                Assert.Equal(0, usedWin32);

                Write(term, "\x1b[?9001h");
                Assert.Equal(1, GhosttyNative.rvt_win32_input(term));

                // Plain 'a' press and release.
                var aBytes = "a"u8.ToArray();
                fixed (byte* aPtr = aBytes)
                {
                    n = GhosttyNative.rvt_encode_key_win32(term, 'A', 0x1E, 0, 0, GhosttyNative.KeyPress, aPtr, 1, 'a', 1, 'a', 0, &usedWin32, p, (nuint)buf.Length);
                    Assert.Equal(1, usedWin32);
                    Assert.Equal("\x1b[65;30;97;1;0;1_", Encoding.ASCII.GetString(buf, 0, n));
                    n = GhosttyNative.rvt_encode_key_win32(term, 'A', 0x1E, 0, 0, GhosttyNative.KeyRelease, aPtr, 1, 'a', 1, 'a', 1, null, p, (nuint)buf.Length);
                    Assert.Equal("\x1b[65;30;97;0;0;1_", Encoding.ASCII.GetString(buf, 0, n));
                }

                // Shift+Enter, Ctrl+Enter, Ctrl+Backspace, Alt+a, AltGr+e (€), extended ArrowUp, Shift modifier, and unidentified VK.
                n = GhosttyNative.rvt_encode_key_win32(term, 0x0D, 0x1C, 0, GhosttyNative.ModShift, GhosttyNative.KeyPress, null, 0, '\r', 1, '\r', 0, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[13;28;13;1;16;1_", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x0D, 0x1C, 0, GhosttyNative.ModCtrl, GhosttyNative.KeyPress, null, 0, '\r', 1, '\n', 0, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[13;28;10;1;8;1_", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x08, 0x0E, 0, GhosttyNative.ModCtrl, GhosttyNative.KeyPress, null, 0, '\b', 1, 0x7F, 0, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[8;14;127;1;8;1_", Encoding.ASCII.GetString(buf, 0, n));
                fixed (byte* aPtr = aBytes)
                {
                    n = GhosttyNative.rvt_encode_key_win32(term, 'A', 0x1E, 0, GhosttyNative.ModAlt, GhosttyNative.KeyPress, aPtr, 1, 'a', 1, 'a', 0, null, p, (nuint)buf.Length);
                    Assert.Equal("\x1b[65;30;97;1;2;1_", Encoding.ASCII.GetString(buf, 0, n));
                }
                var euroBytes = Encoding.UTF8.GetBytes("€");
                fixed (byte* euroPtr = euroBytes)
                {
                    var altGrMods = GhosttyNative.ModCtrl | GhosttyNative.ModAlt | GhosttyNative.ModAltSide;
                    n = GhosttyNative.rvt_encode_key_win32(term, 'E', 0x12, 0, altGrMods, GhosttyNative.KeyPress, euroPtr, (nuint)euroBytes.Length, 'e', 1, '€', 0, null, p, (nuint)buf.Length);
                    Assert.Equal("\x1b[69;18;8364;1;9;1_", Encoding.ASCII.GetString(buf, 0, n));
                }
                n = GhosttyNative.rvt_encode_key_win32(term, 0x26, 0x48, 1, 0, GhosttyNative.KeyPress, null, 0, 0, 1, 0, 0, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[38;72;0;1;256;1_", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x10, 0x2A, 0, GhosttyNative.ModShift, GhosttyNative.KeyPress, null, 0, 0, 1, 0, 0, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[16;42;0;1;16;1_", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x10, 0x2A, 0, 0, GhosttyNative.KeyRelease, null, 0, 0, 1, 0, 1, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[16;42;0;0;0;1_", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0xDF, 0x29, 0, 0, GhosttyNative.KeyPress, null, 0, 0, 1, 0, 0, null, p, (nuint)buf.Length);
                Assert.Equal("\x1b[223;41;0;1;0;1_", Encoding.ASCII.GetString(buf, 0, n));

                // Surrogate pair produces two UTF-16 win32 records.
                const string grin = "\U0001F600";
                var grinBytes = Encoding.UTF8.GetBytes(grin);
                fixed (byte* grinPtr = grinBytes)
                {
                    n = GhosttyNative.rvt_encode_key_win32(term, 'G', 0x22, 0, 0, GhosttyNative.KeyPress, grinPtr, (nuint)grinBytes.Length, 'g', 1, grin[0], 0, null, p, (nuint)buf.Length);
                    Assert.Equal($"\x1b[71;34;{(int)grin[0]};1;0;1_\x1b[71;34;{(int)grin[1]};1;0;1_", Encoding.ASCII.GetString(buf, 0, n));
                }

                // Kitty flags and modifyOtherKeys state 2 take precedence over mode 9001 for new presses,
                // while forceWin32=1 still emits paired Win32 releases for keys held across the switch.
                Write(term, "\x1b[>1u");
                Assert.Equal(0, GhosttyNative.rvt_win32_input(term));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x0D, 0x1C, 0, GhosttyNative.ModShift, GhosttyNative.KeyPress, null, 0, '\r', 1, '\r', 0, &usedWin32, p, (nuint)buf.Length);
                Assert.Equal(0, usedWin32);
                Assert.Equal("\x1b[13;2u", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x10, 0x2A, 0, 0, GhosttyNative.KeyRelease, null, 0, 0, 1, 0, 1, &usedWin32, p, (nuint)buf.Length);
                Assert.Equal(1, usedWin32);
                Assert.Equal("\x1b[16;42;0;0;0;1_", Encoding.ASCII.GetString(buf, 0, n));
                Write(term, "\x1b[<u");
                Assert.Equal(1, GhosttyNative.rvt_win32_input(term));

                Write(term, "\x1b[>4;2m");
                Assert.Equal(0, GhosttyNative.rvt_win32_input(term));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x0D, 0x1C, 0, GhosttyNative.ModShift, GhosttyNative.KeyPress, null, 0, '\r', 1, '\r', 0, &usedWin32, p, (nuint)buf.Length);
                Assert.Equal(0, usedWin32);
                Assert.Equal("\x1b[27;2;13~", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_key_win32(term, 0x10, 0x2A, 0, 0, GhosttyNative.KeyRelease, null, 0, 0, 1, 0, 1, &usedWin32, p, (nuint)buf.Length);
                Assert.Equal(1, usedWin32);
                Assert.Equal("\x1b[16;42;0;0;0;1_", Encoding.ASCII.GetString(buf, 0, n));
                Write(term, "\x1b[>4;0m");
                Assert.Equal(1, GhosttyNative.rvt_win32_input(term));

                // TerminalModeReset clears mode 9001, after which forceWin32=1 emits nothing.
                TerminalModeReset.Apply(term);
                Assert.Equal(0, GhosttyNative.rvt_win32_input(term));
                Assert.Equal(0, GhosttyNative.rvt_encode_key_win32(term, 0x10, 0x2A, 0, 0, GhosttyNative.KeyRelease, null, 0, 0, 1, 0, 1, &usedWin32, p, (nuint)buf.Length));
                Assert.Equal(0, usedWin32);

                // Unmapped VK returns -1.
                Assert.Equal(-1, GhosttyNative.rvt_encode_key(term, 0xFF, 0, GhosttyNative.KeyPress, null, 0, 0, p, (nuint)buf.Length));

                // Focus reporting off -> 0 bytes; on (DECSET 1004) -> CSI I / CSI O.
                Assert.Equal(0, GhosttyNative.rvt_focus(term, 1, p, (nuint)buf.Length));
                Write(term, "\x1b[?1004h");
                n = GhosttyNative.rvt_focus(term, 1, p, (nuint)buf.Length);
                Assert.Equal("\x1b[I", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_focus(term, 0, p, (nuint)buf.Length);
                Assert.Equal("\x1b[O", Encoding.ASCII.GetString(buf, 0, n));

                // SGR mouse tracking (DECSET 1000 + 1006); button 1 = left.
                Assert.Equal(0, GhosttyNative.rvt_mouse_tracking(term));
                Write(term, "\x1b[?1000h\x1b[?1006h");
                Assert.NotEqual(0, GhosttyNative.rvt_mouse_tracking(term));
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MousePress, 1, 0, 20f, 36f, 0, p, (nuint)buf.Length);
                Assert.True(n > 0);
                Assert.Equal("\x1b[<0;3;3M", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseRelease, 1, 0, 20f, 36f, 0, p, (nuint)buf.Length);
                Assert.True(n > 0);
                Assert.Equal("\x1b[<0;3;3m", Encoding.ASCII.GetString(buf, 0, n));

                // Button-event motion (DECSET 1002 + 1006): same-cell motion is deduplicated,
                // moving to a new cell reports the held button once, and SGR-Pixels (1016) still reports every pixel move.
                Assert.Equal(0, GhosttyNative.MouseMotionButton(0));
                Assert.Equal(1, GhosttyNative.MouseMotionButton(1u << 1));
                Assert.Equal(2, GhosttyNative.MouseMotionButton(1u << 2));
                Assert.Equal(3, GhosttyNative.MouseMotionButton(1u << 3));
                Assert.Equal(1, GhosttyNative.MouseMotionButton((1u << 1) | (1u << 2)));
                Assert.Equal(3, GhosttyNative.MouseMotionButton((1u << 2) | (1u << 3)));

                Write(term, "\x1b[?1002h\x1b[?1006h");
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MousePress, 1, 0, 20f, 36f, 0, p, (nuint)buf.Length);
                Assert.Equal("\x1b[<0;3;3M", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(1u << 1), 0, 21f, 37f, 1, p, (nuint)buf.Length);
                Assert.Equal(0, n);
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(1u << 1), 0, 28f, 36f, 1, p, (nuint)buf.Length);
                Assert.Equal("\x1b[<32;4;3M", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(1u << 1), 0, 29f, 36f, 1, p, (nuint)buf.Length);
                Assert.Equal(0, n);
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(1u << 3), 0, 36f, 36f, 1, p, (nuint)buf.Length);
                Assert.Equal("\x1b[<33;5;3M", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(1u << 2), 0, 44f, 36f, 1, p, (nuint)buf.Length);
                Assert.Equal("\x1b[<34;6;3M", Encoding.ASCII.GetString(buf, 0, n));

                // Any-event motion (DECSET 1003 + 1006): hover motion without buttons deduplicates by cell too.
                Write(term, "\x1b[?1003h\x1b[?1006h");
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(0), 0, 29f, 36f, 0, p, (nuint)buf.Length);
                Assert.Equal("\x1b[<35;4;3M", Encoding.ASCII.GetString(buf, 0, n));
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(0), 0, 30f, 36f, 0, p, (nuint)buf.Length);
                Assert.Equal(0, n);

                Write(term, "\x1b[?1016h");
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, 0, 0, 30f, 36f, 0, p, (nuint)buf.Length);
                Assert.True(n > 0);
                n = GhosttyNative.rvt_encode_mouse(term, GhosttyNative.MouseMotion, 0, 0, 31f, 36f, 0, p, (nuint)buf.Length);
                Assert.True(n > 0);
            }
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void ConcurrentStress_WriteReadResizeCompressAndMarkersStaySafe()
    {
        Assert.Null(GhosttyNative.TryLoad());
        var term = GhosttyNative.rvt_new(40, 12, 500, null, IntPtr.Zero);
        var stop = false;
        Exception? failure = null;
        var allStopped = false;

        Thread StartWorker(Action body)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    body();
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                }
            })
            {
                IsBackground = true,
            };
            thread.Start();
            return thread;
        }

        // Dedicated OS threads plus a volatile stop flag keep this stress test from starving
        // the .NET ThreadPool (which would delay CancellationTokenSource timers and sibling
        // parallel tests like AnnotationWorkerTests on small CI runners).
        try
        {
            var payload = Encoding.UTF8.GetBytes("\x1b[?2026hhello \x1b[31mstress\x1b[0m line\r\n\x1b[?2026l");
            var workers = new[]
            {
                StartWorker(() =>
                {
                    while (!Volatile.Read(ref stop))
                    {
                        fixed (byte* p = payload)
                            GhosttyNative.rvt_write(term, p, (nuint)payload.Length);
                        Thread.Yield();
                    }
                }),
                StartWorker(() =>
                {
                    var cells = new TerminalCell[80 * 24];
                    var dirty = new byte[24];
                    GhosttyFrameInfo info;
                    while (!Volatile.Read(ref stop))
                    {
                        fixed (TerminalCell* c = cells)
                        fixed (byte* d = dirty)
                            GhosttyNative.rvt_read_frame(term, c, 40, 12, d, 0, &info);
                        Thread.Yield();
                    }
                }),
                StartWorker(() =>
                {
                    var toggle = false;
                    while (!Volatile.Read(ref stop))
                    {
                        toggle = !toggle;
                        GhosttyNative.rvt_resize(term, (ushort)(toggle ? 50 : 40), (ushort)(toggle ? 16 : 12), 8, 16);
                        GhosttyNative.rvt_compress(term);
                        Thread.Sleep(5);
                    }
                }),
                StartWorker(() =>
                {
                    while (!Volatile.Read(ref stop))
                    {
                        GhosttyBufferInfo bufInfo;
                        GhosttyNative.rvt_buffer_info(term, &bufInfo);
                        var id = GhosttyNative.rvt_marker_new(term, bufInfo.CursorLine);
                        if (id != 0)
                        {
                            _ = GhosttyNative.rvt_marker_line(term, id);
                            GhosttyNative.rvt_marker_free(term, id);
                        }
                        Thread.Yield();
                    }
                }),
            };

            Thread.Sleep(350);
            Volatile.Write(ref stop, true);

            var deadline = Environment.TickCount64 + 10_000;
            allStopped = true;
            foreach (var worker in workers)
            {
                var remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
                if (!worker.Join(remaining))
                    allStopped = false;
            }

            Assert.True(allStopped, "Concurrent native shim stress test deadlocked.");
            Assert.Null(failure);
        }
        finally
        {
            Volatile.Write(ref stop, true);
            // Only free native memory once no worker thread can still be inside the shim;
            // freeing after a timeout would turn a test failure into an access violation.
            if (allStopped)
                GhosttyNative.rvt_free(term);
        }
    }

    [WindowsNativeFact]
    public unsafe void AbiStructSizesAndNullGuards_AreSafe()
    {
        Assert.Null(GhosttyNative.TryLoad());

        // Must match _Static_asserts in src/Terminal/Native/Shim/reseshvt.c.
        Assert.Equal(20, sizeof(TerminalCell));
        Assert.Equal(56, sizeof(GhosttyFrameInfo));
        Assert.Equal(28, sizeof(GhosttyBufferInfo));

        // Null handle and zero-length/zero-dimension guards must never crash.
        GhosttyNative.rvt_write(IntPtr.Zero, null, 0);
        GhosttyNative.rvt_resize(IntPtr.Zero, 0, 0, 8, 16);
        GhosttyNative.rvt_set_scrollback(IntPtr.Zero, 100);
        GhosttyNative.rvt_set_colors(IntPtr.Zero, 0, 0, 0, null);
        GhosttyNative.rvt_scroll(IntPtr.Zero, GhosttyNative.ScrollBottom, 0);
        GhosttyNative.rvt_reset(IntPtr.Zero);
        Assert.Equal(GhosttyNative.CompressDone, GhosttyNative.rvt_compress(IntPtr.Zero));
        Assert.Equal(0ul, GhosttyNative.rvt_resident_bytes(IntPtr.Zero));
        Assert.Equal(0, GhosttyNative.rvt_kitty_flags(IntPtr.Zero));
        Assert.Equal(0, GhosttyNative.rvt_modify_other_keys_state_2(IntPtr.Zero));
        Assert.Equal(0, GhosttyNative.rvt_win32_input(IntPtr.Zero));
        Assert.Equal(0, GhosttyNative.rvt_encode_key_win32(IntPtr.Zero, 'A', 0, 0, 0, GhosttyNative.KeyPress, null, 0, 0, 0, 0, 0, null, null, 0));
        Assert.Equal(0, GhosttyNative.rvt_mouse_tracking(IntPtr.Zero));
        Assert.Equal(0, GhosttyNative.rvt_bracketed_paste(IntPtr.Zero));
        Assert.Equal(-1, GhosttyNative.rvt_select(IntPtr.Zero, 0, 0, 0, 0));
        Assert.Equal(-1, GhosttyNative.rvt_select_all(IntPtr.Zero));
        Assert.Equal(-1, GhosttyNative.rvt_search_set(IntPtr.Zero, null, 0));
        Assert.Equal(0u, GhosttyNative.rvt_marker_new(IntPtr.Zero, 0));
        Assert.Equal(-1, GhosttyNative.rvt_marker_line(IntPtr.Zero, 1));
        GhosttyNative.rvt_marker_free(IntPtr.Zero, 1);

        var term = GhosttyNative.rvt_new(16, 4, 50, null, IntPtr.Zero);
        try
        {
            GhosttyNative.rvt_write(term, null, 0);
            GhosttyNative.rvt_resize(term, 0, 4, 8, 16);
            GhosttyNative.rvt_resize(term, 16, 0, 8, 16);
        }
        finally
        {
            GhosttyNative.rvt_free(term);
        }
    }
}
