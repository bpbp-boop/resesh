using System.Text;

namespace Resesh.Terminal.Native;

internal sealed unsafe class NativeSearch
{
    private int[]? _lines;

    public void Set(IntPtr terminal, string text)
    {
        var needle = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = needle)
            GhosttyNative.rvt_search_set(terminal, p, (nuint)needle.Length);
        if (needle.Length > 0)
            Step(terminal, 1); // select the newest match
    }

    public void Step(IntPtr terminal, int direction) => GhosttyNative.rvt_search_step(terminal, direction);

    public string CountText(IntPtr terminal)
    {
        GhosttyNative.rvt_search_status(terminal, out var total, out var current);
        return total == 0 ? "No results"
            : current == 0 ? $"{total} found"
            : $"{current} of {total}";
    }

    public int[] Lines(IntPtr terminal, out int current)
    {
        // Only tabs that use Find need the scratch space. The ruler retains its own snapshot.
        _lines ??= new int[4096];
        fixed (int* lines = _lines)
        {
            var count = GhosttyNative.rvt_search_lines(terminal, lines, _lines.Length, out current);
            return _lines[..count];
        }
    }
}
