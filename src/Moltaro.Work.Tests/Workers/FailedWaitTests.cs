using Moltaro.Signals;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// Q5: a wait for the signal that fails ends the raises as a subscriber that threw does. The worker stops, raises neither
// Failed nor AttemptEnded during that stop, also not for a write that fails, and its run ends with the wait's exception
// alone.
public sealed class FailedWaitTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    // The longest the case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    // With one of its two lanes busy the worker waits for its signal. Disposing the signal host ends that wait with
    // ObjectDisposedException; the stop then cancels the handler, which completes, and the completion fails.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_failed_wait_followed_by_a_write_that_fails_during_the_stop_ends_the_run_with_the_wait_exception_and_raises_no_Failed()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore { CompleteException = new UnreachableDatabaseException() };
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, token) =>
        {
            started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
            }

            return WorkHandlerResult.Completed;
        });
        var options = new WorkWorkerOptions { Lanes = 2 };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        int failed = 0;
        int ended = 0;
        worker.Failed += (_, _) => Interlocked.Increment(ref failed);
        worker.AttemptEnded += (_, _) => Interlocked.Increment(ref ended);

        Task run = worker.RunAsync(cancellationToken);
        await started.Task.WaitAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        await signals.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => run.WaitAsync(cancellationToken));
        Assert.Equal(1, store.Completions);
        Assert.Equal(0, Volatile.Read(ref failed));
        Assert.Equal(0, Volatile.Read(ref ended));
    }
}
