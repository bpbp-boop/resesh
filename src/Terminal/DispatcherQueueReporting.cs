using Microsoft.UI.Dispatching;

namespace Resesh.Terminal;

/// <summary>
/// Queue work and timer ticks on a <see cref="DispatcherQueue"/> so an exception they throw is
/// reported before the process ends. WinUI fails fast when a DispatcherQueue callback or a
/// DispatcherQueueTimer tick throws, without raising Application.UnhandledException or
/// AppDomain.UnhandledException (microsoft-ui-xaml#8940): the crash showed only as a stowed
/// exception in CoreMessagingXP.dll and never reached crash.log. Use these instead of
/// TryEnqueue and Tick, which the BannedApiAnalyzers forbid.
/// </summary>
public static class DispatcherQueueReporting
{
    /// <summary>Receives the exception, with its stack still intact, before WinUI fails fast as
    /// it did before. Set once at startup (App writes crash.log).</summary>
    public static Action<Exception>? UnhandledException { get; set; }

    /// <summary><see cref="DispatcherQueue.TryEnqueue(DispatcherQueueHandler)"/>, reporting what
    /// <paramref name="callback"/> throws.</summary>
    public static bool TryPost(this DispatcherQueue queue, Action callback) =>
#pragma warning disable RS0030 // the one place the raw API is wrapped
        queue.TryEnqueue(() => DispatcherCallbackRunner.Run(callback, UnhandledException));
#pragma warning restore RS0030

    /// <summary><see cref="DispatcherQueue.TryEnqueue(DispatcherQueuePriority, DispatcherQueueHandler)"/>,
    /// reporting what <paramref name="callback"/> throws.</summary>
    public static bool TryPost(this DispatcherQueue queue, DispatcherQueuePriority priority, Action callback) =>
#pragma warning disable RS0030 // the one place the raw API is wrapped
        queue.TryEnqueue(priority, () => DispatcherCallbackRunner.Run(callback, UnhandledException));
#pragma warning restore RS0030

    /// <summary><see cref="DispatcherQueue.TryEnqueue(DispatcherQueueHandler)"/> for async work,
    /// reporting what <paramref name="callback"/> throws before or after an await.</summary>
    public static bool TryPostAsync(this DispatcherQueue queue, Func<Task> callback) =>
#pragma warning disable RS0030 // the one place the raw API is wrapped
        queue.TryEnqueue(() => DispatcherCallbackRunner.RunAsync(callback, UnhandledException, ex => RethrowOnQueue(queue, ex)));
#pragma warning restore RS0030

    /// <summary><see cref="DispatcherQueue.TryEnqueue(DispatcherQueuePriority, DispatcherQueueHandler)"/>
    /// for async work, reporting what <paramref name="callback"/> throws before or after an await.</summary>
    public static bool TryPostAsync(this DispatcherQueue queue, DispatcherQueuePriority priority, Func<Task> callback) =>
#pragma warning disable RS0030 // the one place the raw API is wrapped
        queue.TryEnqueue(priority, () => DispatcherCallbackRunner.RunAsync(callback, UnhandledException, ex => RethrowOnQueue(queue, ex)));
#pragma warning restore RS0030

    /// <summary>Runs <paramref name="tick"/> on every tick of <paramref name="timer"/>, reporting
    /// what it throws.</summary>
    public static void OnTick(this DispatcherQueueTimer timer, Action tick)
    {
#pragma warning disable RS0030 // the one place the raw API is wrapped
        timer.Tick += (_, _) => DispatcherCallbackRunner.Run(tick, UnhandledException);
#pragma warning restore RS0030
    }

    /// <summary>Runs async <paramref name="tick"/> on every tick of <paramref name="timer"/>,
    /// reporting what it throws before or after an await.</summary>
    public static void OnTickAsync(this DispatcherQueueTimer timer, Func<Task> tick)
    {
#pragma warning disable RS0030 // the one place the raw API is wrapped
        timer.Tick += (_, _) =>
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            DispatcherCallbackRunner.RunAsync(tick, UnhandledException, ex => RethrowOnQueue(queue, ex));
        };
#pragma warning restore RS0030
    }

    private static void RethrowOnQueue(DispatcherQueue? queue, Exception exception)
    {
        // Re-post to the UI queue so an async fault fails fast the same way a synchronous one
        // does, instead of silently leaving half-mutated UI state behind. UnhandledException was
        // already notified before this runs.
        var target = queue ?? DispatcherQueue.GetForCurrentThread();
        if (target is null)
            return;
#pragma warning disable RS0030 // rethrowing an already-reported async fault on the UI queue
        target.TryEnqueue(() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception));
#pragma warning restore RS0030
    }
}
