using Microsoft.UI.Dispatching;

namespace Resesh.Terminal.Native;

/// <summary>Each replay reset replaces the tracker, pending echo checks and both
/// sets of markers as a unit. A queued tick can only see its original buffer.</summary>
internal sealed class TerminalCommandSession : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private DispatcherQueueTimer? _timer;
    private Action? _pending;
    private bool _disposed;

    public TerminalCommandBuffer Buffer { get; }
    public CommandTracker Tracker { get; }
    public AnnotationWorker Annotations { get; }

    public TerminalCommandSession(Func<IntPtr> terminal, DispatcherQueue dispatcher,
        Highlighter highlighter, Action refreshRuler)
    {
        _dispatcher = dispatcher;
        Buffer = new TerminalCommandBuffer(terminal);
        Tracker = new CommandTracker(Buffer) { Schedule = Schedule };
        // The worker's reads and markers never meet the UI thread's.
        var worker = new TerminalCommandBuffer(terminal);
        Annotations = new AnnotationWorker(worker, highlighter, refreshRuler,
            refresh: worker.Refresh, detach: worker.Detach,
            trace: message => TerminalSurface.TraceHook?.Invoke(message));
    }

    private void Schedule(TimeSpan delay, Action action)
    {
        if (_disposed)
            return;
        _pending = action;
        if (_timer is null)
        {
            _timer = _dispatcher.CreateTimer();
            _timer.IsRepeating = false;
            _timer.OnTick(RunPending);
        }
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    private void RunPending()
    {
        var pending = _pending;
        _pending = null;
        if (_disposed || pending is null)
            return;
        Buffer.Refresh();
        pending();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer?.Stop();
        _timer = null;
        _pending = null;
        // Finish all native marker reads before the owner frees the terminal.
        Annotations.Dispose(wait: true);
        Tracker.Dispose();
        Buffer.Detach();
    }
}
