using System.Runtime.ExceptionServices;

namespace Resesh.Terminal;

/// <summary>
/// UI-free execution and fault-observation core for <see cref="DispatcherQueueReporting"/>.
/// Separated so sync and async fault propagation can be tested headless in Terminal.Tests.
/// </summary>
internal static class DispatcherCallbackRunner
{
    public static void Run(Action callback, Action<Exception>? report)
    {
        try
        {
            callback();
        }
        // The filter runs before the stack unwinds, so the report has the throwing frames, and
        // never catches: the exception goes on to fail fast exactly as it did unwrapped.
        catch (Exception exception) when (Report(exception, report))
        {
        }
    }

    public static void RunAsync(Func<Task> callback, Action<Exception>? report, Action<Exception> rethrowAsync)
    {
        Task task;
        try
        {
            task = callback();
        }
        catch (Exception exception) when (Report(exception, report))
        {
            return;
        }
        if (task.IsCompleted)
        {
            if (task.IsFaulted && task.Exception is { } aggregate)
            {
                var inner = aggregate.InnerExceptions.Count == 1 ? aggregate.InnerExceptions[0] : aggregate;
                Report(inner, report);
                ExceptionDispatchInfo.Throw(inner);
            }
            return;
        }
        _ = ObserveAsync(task, report, rethrowAsync);
    }

    private static async Task ObserveAsync(Task task, Action<Exception>? report, Action<Exception> rethrowAsync)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            Report(exception, report);
            rethrowAsync(exception);
        }
    }

    private static bool Report(Exception exception, Action<Exception>? report)
    {
        try
        {
            report?.Invoke(exception);
        }
        catch
        {
            // Reporting must never replace the exception being reported.
        }
        return false;
    }
}
