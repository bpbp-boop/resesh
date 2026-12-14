using System.Diagnostics;

namespace Resesh.Terminal.Native;

internal enum GestureKind { Press = 0, Release = 1, Drag = 2, AutoscrollTick = 3 }

internal sealed class TerminalPointer
{
    private int _wheelRemainder;
    private int _pressClicks;
    public (float X, float Y) LastPosition { get; private set; }
    public bool Selecting { get; private set; }
    public bool WasClick { get; private set; }
    public bool ShouldCopy { get; private set; }

    public int ConsumeWheel(int delta, bool notches)
    {
        if (Math.Sign(delta) != Math.Sign(_wheelRemainder))
            _wheelRemainder = 0;
        _wheelRemainder += delta;
        var unit = notches ? 120 : 40; // three scrollback lines per notch
        var steps = _wheelRemainder / unit;
        _wheelRemainder %= unit;
        return steps;
    }

    // Alt selects a rectangle. Shift extends unless the program already consumes plain clicks.
    internal static int Flags(GestureKind kind, bool alt, bool shift, bool shiftSelects) =>
        (alt ? 1 : 0) | (kind == GestureKind.Press && shift && !shiftSelects ? 2 : 0);

    public int Gesture(IntPtr terminal, GestureKind kind, (float X, float Y) position,
        (int X, int Y) cell, uint origin, bool alt, bool shift, bool shiftSelects)
    {
        LastPosition = position;
        var nanoseconds = (ulong)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));
        GhosttyNative.rvt_gesture(terminal, (int)kind, position.X, position.Y, (ushort)cell.X, (ushort)cell.Y,
            nanoseconds, origin, Flags(kind, alt, shift, shiftSelects), out var scroll, out var clicks, out var dragged);
        if (kind == GestureKind.Press)
        {
            Selecting = true;
            _pressClicks = clicks;
        }
        else if (kind == GestureKind.Release)
        {
            Selecting = false;
            WasClick = Math.Max(clicks, _pressClicks) == 1 && dragged == 0;
            ShouldCopy = dragged != 0 || clicks >= 2;
        }
        return kind is GestureKind.Drag or GestureKind.AutoscrollTick ? scroll : 0;
    }
}
