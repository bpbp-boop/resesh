namespace Resesh.Terminal.Native;

internal sealed class ScrollbackCompressor : IDisposable
{
    private readonly object _gate;
    private readonly Func<IntPtr> _terminal;
    private readonly Timer _timer;

    public ScrollbackCompressor(object gate, Func<IntPtr> terminal)
    {
        _gate = gate;
        _terminal = terminal;
        _timer = new Timer(CompressTick);
    }

    public void Dispose() => _timer.Dispose();
    public void Schedule() => ScheduleCompression(CompressIdleMilliseconds);

    // A tick already queued at disposal can still run. Resolve the handle only
    // while holding the same gate that guards writes and frees the terminal.
    internal int Step()
    {
        if (!Monitor.TryEnter(_gate))
            return GhosttyNative.CompressWait;
        try
        {
            var handle = _terminal();
            return handle == IntPtr.Zero ? GhosttyNative.CompressDone : GhosttyNative.rvt_compress(handle);
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    // Short bursts get Ghostty's idle delay. During sustained output the shim also
    // lets cold pages compress between writes, under the same per-tick budget.
    private const int CompressIdleMilliseconds = 250;
    private const int CompressStepMilliseconds = 1;
    private static readonly TimeSpan CompressSlice = TimeSpan.FromMilliseconds(2);

    private void ScheduleCompression(int delayMilliseconds)
    {
        try
        {
            _timer.Change(delayMilliseconds, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Runs on the thread pool and never waits for the terminal, so output always wins. Windows
    /// timers can't fire every millisecond, so one tick runs steps for up to 2 ms instead.
    /// </summary>
    private void CompressTick(object? state)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            var status = Step();
            if (status == GhosttyNative.CompressDone)
                return;
            if (status == GhosttyNative.CompressWait)
            {
                Schedule();
                return;
            }
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start) >= CompressSlice)
            {
                ScheduleCompression(CompressStepMilliseconds);
                return;
            }
        }
    }
}
