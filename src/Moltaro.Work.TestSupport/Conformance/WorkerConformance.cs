using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The worker on a real database (rules 2 and 3 of concept section 3): a commit wakes it, and it waits without polling;
// it reports how each attempt ended, and an attempt runs for at most its timeout. S7 writes the cases of waking and
// waiting, with the signal host, the clock and the count of statements that S7's brief gives the frame.
public abstract class WorkerConformance
{
    private readonly ConformanceDatabase _database;

    protected WorkerConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_completed_attempt_is_reported_as_Completed_after_the_item_was_completed()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, ended.Outcome);
        Assert.Equal(enqueued.ItemId, ended.Item.Id);
        Assert.Equal(1, ended.Item.Attempt);
        Assert.Null(ended.Reason);
        Assert.Null(ended.Exception);

        // Raised after the write: the completed coalescing item is deleted, so it is not claimed even once its lease
        // would have ended.
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Empty(await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));
    }

    // The worker's lease is long and its heartbeats rare, so that only the case's move of the database's clock ends the
    // lease while the handler runs.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_completion_that_the_fence_refused_is_reported_as_Refused()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
        {
            started.TrySetResult();

            return release.Task;
        });
        var options = new WorkWorkerOptions
        {
            LeaseDuration = TimeSpan.FromHours(1),
            HeartbeatInterval = TimeSpan.FromMinutes(30),
        };

        await using var worker = ConformanceWorker.Start(store, queue, handler, options);
        await started.Task.WaitAsync(cancellationToken);

        // The lease ends by the database's clock, and another holder claims the item while the handler still runs.
        await _database.MoveClockAsync(queue, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1), cancellationToken);
        IWorkStore other = _database.CreateStore();
        WorkClaim taken = Assert.Single(await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));
        release.TrySetResult(WorkHandlerResult.Completed);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
        Assert.Equal(1, ended.Item.Attempt);
        Assert.Null(ended.Reason);

        // The refusal wrote nothing: the item is still held by the other claim.
        Assert.Empty(await store.HeartbeatAsync([taken], ConformanceDatabase.Lease, cancellationToken));
    }

    // The attempt timeout is far shorter than the lease, and the handler goes on after its token was cancelled.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_handler_that_ignores_its_token_after_the_attempt_timeout_loses_the_item_to_the_next_claim()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, token) =>
        {
            token.Register(() => timedOut.TrySetResult());

            return release.Task;
        });
        var options = new WorkWorkerOptions { AttemptTimeout = TimeSpan.FromMilliseconds(1) };

        await using var worker = ConformanceWorker.Start(store, queue, handler, options);
        await timedOut.Task.WaitAsync(cancellationToken);

        // No heartbeat renews the lease after the timeout: once it ended by the database's clock, the next claim takes
        // the item, and that is an attempt.
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        IWorkStore other = _database.CreateStore();
        WorkClaim next = Assert.Single(await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));
        release.TrySetResult(WorkHandlerResult.Completed);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(2, next.Item.Attempt);
        Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
    }
}
