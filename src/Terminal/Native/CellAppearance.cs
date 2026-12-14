namespace Resesh.Terminal.Native;

/// <summary>Cell styling shared by glyph runs and the CPU and GPU background paths.</summary>
internal static class CellAppearance
{
    /// <summary>Find highlight colors (terminal.html's search decorations).</summary>
    private const uint MatchColor = 0x515C6A, CurrentMatchColor = 0xF2CC60;

    public static bool IsEmojiPresentation(uint codepoint) => codepoint is >= 0x1F000 and <= 0x1FAFF;

    public static uint? BackgroundOf(in TerminalCell c, uint selectionColor) =>
        (c.Flags & TerminalCell.Selected) != 0 ? selectionColor
        : (c.Flags & TerminalCell.MatchCurrent) != 0 ? CurrentMatchColor
        : (c.Flags & TerminalCell.Match) != 0 ? MatchColor
        : (c.Flags & TerminalCell.DefaultBackground) != 0 ? null
        : c.Background;

    /// <summary>The background a cell lends to the margin beside it: the app's own color only,
    /// so a selection or find match at the edge does not spill out of the grid.</summary>
    public static uint? MarginBackgroundOf(in TerminalCell c) =>
        (c.Flags & TerminalCell.DefaultBackground) != 0 ? null : c.Background;

    public static int StyleOf(ushort flags) =>
        ((flags & TerminalCell.Bold) != 0 ? 1 : 0) | ((flags & TerminalCell.Italic) != 0 ? 2 : 0);
}
