using Resesh.Terminal;

namespace Resesh.Terminal.Tests;

public sealed class DispatcherCallbackRunnerTests
{
    [Fact]
    public void Run_ReportsBeforeRethrowing()
    {
        Exception? reported = null;
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            DispatcherCallbackRunner.Run(
                () => throw new InvalidOperationException("sync boom"),
                ex => reported = ex));

        Assert.Same(thrown, reported);
    }

    [Fact]
    public void RunAsync_SynchronouslyFaultedTask_ReportsAndRethrows()
    {
        Exception? reported = null;
        Exception? rethrownAsync = null;
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            DispatcherCallbackRunner.RunAsync(
                () => Task.FromException(new InvalidOperationException("sync task boom")),
                ex => reported = ex,
                ex => rethrownAsync = ex));

        Assert.Same(thrown, reported);
        Assert.Null(rethrownAsync);
    }

    [Fact]
    public async Task RunAsync_AsynchronouslyFaultedTask_ReportsAndHandsOffToRethrow()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rethrown = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        DispatcherCallbackRunner.RunAsync(
            async () =>
            {
                await gate.Task;
                throw new InvalidOperationException("async boom");
            },
            ex => reported.TrySetResult(ex),
            ex => rethrown.TrySetResult(ex));

        gate.SetResult();
        var reportedEx = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var rethrownEx = await rethrown.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsType<InvalidOperationException>(reportedEx);
        Assert.Equal("async boom", reportedEx.Message);
        Assert.Same(reportedEx, rethrownEx);
    }
}
