using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// Retries, dead items and requeue (rules 7 and 8 of concept section 3): a retried item is due again after its delay, a
// given-up item is dead until a requeue, and that state lives in the item, not in a store; the worker reports a retry,
// a give-up and a release of each attempt, and an attempt that outlived its timeout is a failure.
public abstract class RetriesConformance
{
    private readonly ConformanceDatabase _database;

    protected RetriesConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_retry_that_the_handler_asked_for_is_reported_as_Retried_with_its_reason()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Retry("The export target is busy.")));

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
        Assert.Equal("The export target is busy.", ended.Reason);
        Assert.Null(ended.Exception);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_failure_at_the_attempt_limit_is_reported_as_Dead_with_the_exception_and_its_text()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var failure = new InvalidOperationException("The invoice is locked.");
        var handler = new DelegateHandler((_, _) => throw failure);

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Dead, ended.Outcome);
        Assert.Same(failure, ended.Exception);
        Assert.Contains("The invoice is locked.", ended.Reason, StringComparison.Ordinal);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_handler_that_gives_up_makes_its_item_dead_at_once_with_its_reason()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.GiveUp("The invoice was deleted.")));

        await using (var worker = ConformanceWorker.Start(store, queue, handler))
        {
            WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

            Assert.Equal(WorkAttemptOutcomeEnum.Dead, ended.Outcome);
            Assert.Equal(1, ended.Item.Attempt);
            Assert.Equal("The invoice was deleted.", ended.Reason);
            Assert.Null(ended.Exception);
        }

        // Dead, although nine of its ten attempts were left: only a dead item is requeued.
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, enqueued.ItemId, cancellationToken));
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_attempt_that_a_stop_ended_is_reported_as_Released_and_gives_its_attempt_back()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);

            return WorkHandlerResult.Completed;
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        await started.Task.WaitAsync(cancellationToken);
        await worker.StopAsync();
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Released, ended.Outcome);
        Assert.Null(ended.Reason);

        // Waiting again at once, with the attempt given back.
        WorkClaim next = Assert.Single(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));
        Assert.Equal(1, next.Item.Attempt);
    }

    // The handler ends when its token is cancelled at the timeout, and then claims success.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task At_its_attempt_timeout_the_handler_is_cancelled_and_the_attempt_is_retried_whatever_it_returned()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var handler = new DelegateHandler(async (_, token) =>
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using (token.Register(() => cancelled.TrySetResult()))
            {
                await cancelled.Task;
            }

            return WorkHandlerResult.Completed;
        });
        var options = new WorkWorkerOptions { AttemptTimeout = TimeSpan.FromMilliseconds(1) };

        await using var worker = ConformanceWorker.Start(store, queue, handler, options);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
        Assert.Contains(nameof(WorkWorkerOptions.AttemptTimeout), ended.Reason, StringComparison.Ordinal);
        TimeoutException timeout = Assert.IsType<TimeoutException>(ended.Exception);
        Assert.Contains(nameof(WorkWorkerOptions.AttemptTimeout), timeout.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_retried_item_is_due_again_after_its_delay_as_its_next_attempt()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        Assert.True(await store.RetryAsync(first, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));
        Assert.Empty(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim second = Assert.Single(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(2, second.Item.Attempt);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_given_up_item_is_dead_until_a_requeue_makes_it_waiting_with_its_attempts_from_zero()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim given = Assert.Single(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, given.Item.Id, cancellationToken));
        Assert.True(await store.GiveUpAsync(given, "The invoice is gone.", cancellationToken));

        // A dead item is not claimed, however late it is.
        await _database.MoveClockAsync(queue, TimeSpan.FromHours(1), cancellationToken);
        Assert.Empty(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, given.Item.Id, cancellationToken));
        WorkClaim requeued = Assert.Single(await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        Assert.Equal(given.Item.Id, requeued.Item.Id);
        Assert.Equal(1, requeued.Item.Attempt);
    }

    // A new store stands for a process that started after the first one stopped.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_new_store_continues_the_attempts_and_the_delay_of_an_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore before = _database.CreateStore();
        await _database.EnqueueCommittedAsync(before, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single(await before.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));
        Assert.True(await before.RetryAsync(first, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));

        IWorkStore after = _database.CreateStore();
        Assert.Empty(await after.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim second = Assert.Single(await after.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken));

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(2, second.Item.Attempt);
    }
}
