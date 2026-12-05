using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// Defer (rule 7 and "Shapes" of concept section 3, WorkHandlerResult.Defer, IWorkStore.ReleaseAsync and the table of
// operations of docs/storage.md): a deferred item waits until its due time by the database's clock, the longest delay to
// its whole length, and is claimed again with the number of the attempt that deferred; deferring never makes an item
// dead, at the attempt limit or more often than it; a defer frees the item's scope; while the item waits, a coalescing
// enqueue moves its due time earlier only while its attempts are at zero, a mark to run again stays, a log or run key
// stays active, and the reason stays as it was. Through a worker a defer is reported as Deferred and counted in
// deferrals, not in retries; the worker sends no statement until the due time and claims the item then without a
// signal; a defer after the stop began is written as a defer, and that of a scoped item hands on once. That a holder
// whose lease was reclaimed cannot defer, and that a defer costs one statement, RetriesConformance states with the other
// fenced writes.
public abstract class DeferConformance
{
    // How far before the end of a long duration the database's clock is moved first, where the duration has not ended.
    private static readonly TimeSpan BeforeTheEnd = TimeSpan.FromMinutes(1);

    // The delay of a defer that a case moves the database's clock by, as the retries of the suite use theirs.
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    // The delay of a defer that ends only when a case moves the database's clock by all of it.
    private static readonly TimeSpan LongDelay = TimeSpan.FromHours(1);

    private readonly ConformanceDatabase _database;

    protected DeferConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_deferred_item_is_not_claimable_before_its_due_time_and_is_claimable_at_it_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(claim, LongDelay, cancellationToken));
        Assert.False(await ClaimsAnyAsync(store, queue, cancellationToken));

        await AssertEndsAtItsWholeDurationAsync(queue, LongDelay, () => ClaimsAnyAsync(store, queue, cancellationToken), cancellationToken);
    }

    // The longest delay of a defer, the longest of an enqueue, is counted on the database's clock to its end.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_defer_of_3650_days_ends_at_its_whole_duration_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        TimeSpan delay = TimeSpan.FromDays(3650);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(claim, delay, cancellationToken));

        await AssertEndsAtItsWholeDurationAsync(queue, delay, () => ClaimsAnyAsync(store, queue, cancellationToken), cancellationToken);
    }

    // The defer gives its attempt back: the claim after it has the number of the attempt that deferred, the first
    // attempt's, and after a retry the second's.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_claim_after_a_defer_has_the_number_of_the_attempt_that_deferred()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(first, Delay, cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim afterFirst = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.Equal(first.Item.Id, afterFirst.Item.Id);
        Assert.Equal(1, afterFirst.Item.Attempt);

        Assert.True(await store.RetryAsync(afterFirst, Delay, "The invoice was locked.", cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(2, second.Item.Attempt);

        Assert.True(await store.ReleaseAsync(second, Delay, cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim afterSecond = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.Equal(first.Item.Id, afterSecond.Item.Id);
        Assert.Equal(2, afterSecond.Item.Attempt);
    }

    // A queue of one attempt: the handler defers its item three times at that attempt, the limit, each time by zero, so
    // that the item is due again at once. Deferring is not failing: every claim is the first attempt again, never one
    // beyond the limit, and the item completes instead of being dead.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_item_deferred_at_the_attempt_limit_and_more_times_than_the_limit_stays_waiting_and_never_dead()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        int calls = 0;
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            Interlocked.Increment(ref calls) <= 3 ? WorkHandlerResult.Defer(TimeSpan.Zero) : WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(store, queue, handler);

        for (int defer = 1; defer <= 3; defer++)
        {
            WorkAttemptEndedEventArgs deferred = await worker.NextAttemptEndedAsync(cancellationToken);

            Assert.Equal(WorkAttemptOutcomeEnum.Deferred, deferred.Outcome);
            Assert.Equal(1, deferred.Item.Attempt);
        }

        WorkAttemptEndedEventArgs completed = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, completed.Outcome);
        Assert.Equal(1, completed.Item.Attempt);
    }

    // The defer ends the hold of the item's scope: the scope's other item is claimed while the deferred one waits.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_deferred_scoped_item_frees_its_scope_so_that_another_item_of_the_scope_is_claimed_while_it_waits()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-1", first.Item.Key);

        Assert.True(await store.ReleaseAsync(first, LongDelay, cancellationToken));

        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-2", next.Item.Key);
    }

    // The deferred item waits with the attempts it had before its claim, here none, so an enqueue of its key treats it
    // as any waiting item: its due time becomes the earlier of the two. An enqueue due at once makes it due at once; one
    // due later than the defer leaves the defer's due time.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_coalescing_enqueue_while_a_deferred_item_waits_with_its_attempts_at_zero_makes_the_due_time_the_earlier_of_the_two()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.ReleaseAsync(first, LongDelay, cancellationToken));

        WorkEnqueueResult atOnce = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, atOnce.Status);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(1, second.Item.Attempt);

        Assert.True(await store.ReleaseAsync(second, LongDelay, cancellationToken));
        WorkEnqueueResult later = await _database.EnqueueCommittedAsync(
            store,
            queue,
            "invoice-7",
            null,
            LongDelay * 2,
            cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, later.Status);
        await AssertEndsAtItsWholeDurationAsync(queue, LongDelay, () => ClaimsAnyAsync(store, queue, cancellationToken), cancellationToken);
    }

    // After a failed attempt the deferred item waits with that attempt counted, as an item that waits for its retry, so
    // the backoff's rule holds: an enqueue of its key coalesces and keeps the defer's due time.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_coalescing_enqueue_while_a_deferred_item_waits_after_a_failed_attempt_keeps_its_due_time()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.RetryAsync(first, Delay, "The invoice was locked.", cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.ReleaseAsync(second, LongDelay, cancellationToken));

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, enqueued.Status);
        Assert.False(await ClaimsAnyAsync(store, queue, cancellationToken));
        await AssertEndsAtItsWholeDurationAsync(queue, LongDelay, () => ClaimsAnyAsync(store, queue, cancellationToken), cancellationToken);
    }

    // An enqueue while the item is held marks it to run again. The defer keeps the mark: once the deferred run
    // completes, the mark makes the item waiting again, as a new count of attempts, and it runs once more; that run's
    // completion finds no mark, and the item is deleted, so the key adds a new one.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_coalescing_item_marked_while_held_keeps_its_mark_through_a_defer_and_runs_once_more_after_the_deferred_run_completes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

        Assert.True(await store.ReleaseAsync(first, Delay, cancellationToken));
        Assert.False(await ClaimsAnyAsync(store, queue, cancellationToken));

        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim deferredRun = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(first.Item.Id, deferredRun.Item.Id);
        Assert.Equal(1, deferredRun.Item.Attempt);
        Assert.True(await store.CompleteAsync(deferredRun, cancellationToken));

        WorkClaim again = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(first.Item.Id, again.Item.Id);
        Assert.Equal(1, again.Item.Attempt);
        Assert.True(await store.CompleteAsync(again, cancellationToken));

        WorkEnqueueResult next = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
        Assert.NotEqual(first.Item.Id, next.ItemId);
    }

    // A deferred log or run item is active, so its key keeps a second item out. The defer writes no reason, so the
    // reason of the failed attempt before it stays, as an application reads it with its own SQL.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task A_log_or_run_key_stays_active_while_its_item_is_deferred_and_the_defer_leaves_the_items_reason(WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "mail-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.RetryAsync(first, Delay, "The mail server was busy.", cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(second, LongDelay, cancellationToken));

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "mail-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.KeyActive, enqueued.Status);
        Assert.Equal(first.Item.Id, enqueued.ItemId);
        Assert.Equal("The mail server was busy.", await ReadReasonAsync(first.Item.Id, cancellationToken));
    }

    // Each counter is measured before the worker reports the event it counts.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_deferred_attempt_is_reported_as_Deferred_and_counted_in_deferrals_not_in_retries()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        using var measurements = new WorkMeasurements(queue);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Defer(LongDelay)));

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Deferred, ended.Outcome);
        Assert.Equal(1, ended.Item.Attempt);
        Assert.Null(ended.Reason);
        Assert.Null(ended.Exception);
        Assert.Equal(1, measurements.Sum("moltaro.work.deferrals"));
        Assert.Equal(0, measurements.Sum("moltaro.work.retries"));
    }

    // The worker learns the defer's due time from its own write and waits for it on its own clock after the look or
    // claim of the freed lane: the deadline is the delay less the moments since, rounded up to a millisecond, within the
    // last second before the delay, and no timer is armed earlier. Nothing is sent meanwhile: at the due time the claim
    // is the one statement since, and nothing sets the queue's key.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_deferred_item_costs_no_statement_until_its_due_time_and_is_claimed_then_without_a_signal()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "invoice-7", null, cancellationToken);
        TimeSpan delay = TimeSpan.FromSeconds(25);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var claimedAgain = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var handler = new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return Task.FromResult(WorkHandlerResult.Defer(delay));
            }

            claimedAgain.TrySetResult(statements.Value);

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        Assert.Equal(WorkAttemptOutcomeEnum.Deferred, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

        DateTimeOffset dueAt = start + delay;
        await clock.WaitForTimerAsync(dueAt, cancellationToken);
        Assert.False(clock.IsTimerDueBy(dueAt - TimeSpan.FromSeconds(1)));
        int waiting = statements.Value;

        await _database.MoveClockAsync(queue, delay, cancellationToken);
        clock.Advance(delay);

        Assert.Equal(waiting + 1, await claimedAgain.Task.WaitAsync(cancellationToken));
        WorkAttemptEndedEventArgs completed = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, completed.Outcome);
        Assert.Equal(1, completed.Item.Attempt);
        Assert.Equal(0, sets.Value);
    }

    // The handler returns its defer after the stop cancelled its token: the stop does not release it at once, as it
    // releases a failure, but writes the defer with its delay.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_defer_after_the_stop_began_is_written_as_a_defer()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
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

            return WorkHandlerResult.Defer(LongDelay);
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        await started.Task.WaitAsync(cancellationToken);
        await worker.StopAsync();
        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Deferred, ended.Outcome);
        Assert.False(await ClaimsAnyAsync(store, queue, cancellationToken));

        await _database.MoveClockAsync(queue, LongDelay, cancellationToken);
        WorkClaim next = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(ended.Item.Id, next.Item.Id);
        Assert.Equal(1, next.Item.Attempt);
    }

    // The scoped stop of ScopesConformance, with a defer: the stopping worker holds the scope's first item with its one
    // lane, and the other worker has looked, found the scope's second item behind the hold, and waits for its idle bound.
    // The stop's leave hands on the signal that the stopping worker held, which the sets do not count; the other worker
    // claims and looks for nothing, because the hold has not ended, and waits again. Only then does the handler return
    // its defer, which ends the hold. The stopping worker does not hand on at once after the defer, as after a release,
    // but once all its attempts ended: one set, which starts the second item on the other worker without a clock moved,
    // while the deferred item waits.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_defer_of_a_scoped_item_during_a_stop_hands_the_next_item_of_its_scope_on_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var options = new WorkWorkerOptions();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var defer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdingHandler = new DelegateHandler(async (_, token) =>
        {
            holding.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
            }

            await defer.Task;

            return WorkHandlerResult.Defer(LongDelay);
        });
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherHandler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        using var measurements = new WorkMeasurements(queue);

        await using var stopping = ConformanceWorker.Start(new WorkClient(store, signals, clock), queue, holdingHandler, options);
        await holding.Task.WaitAsync(cancellationToken);
        var otherClient = new WorkClient(_database.CreateStore(), signals, clock);
        await using var other = ConformanceWorker.Start(otherClient, queue, otherHandler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int looks = measurements.Count("moltaro.work.depth");
        Task stop = stopping.StopAsync();
        long setsBeforeDefer;

        try
        {
            await measurements.WaitForCountAsync("moltaro.work.depth", looks + 1, cancellationToken);
            Assert.False(started.Task.IsCompleted);
            setsBeforeDefer = sets.Value;
        }
        finally
        {
            // The handler ends also when an assertion failed, so that the stop does not wait for it for ever.
            defer.TrySetResult();
        }

        await stop.WaitAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Deferred, (await stopping.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal("invoice-2", (await started.Task.WaitAsync(cancellationToken)).Key);
        await sets.WaitForAsync(setsBeforeDefer + 1, cancellationToken);
        Assert.Equal(setsBeforeDefer + 1, sets.Value);
        Assert.Equal(start, clock.GetUtcNow());
    }

    private static async Task<WorkClaim> ClaimOneAsync(IWorkStore store, WorkQueue queue, CancellationToken cancellationToken)
    {
        return Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    private static async Task<bool> ClaimsAnyAsync(IWorkStore store, WorkQueue queue, CancellationToken cancellationToken)
    {
        return (await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims.Count > 0;
    }

    // Moves the database's clock of the queue to a minute before the end of duration, where ended is false, and then to
    // the end, where it is true.
    private async Task AssertEndsAtItsWholeDurationAsync(
        WorkQueue queue,
        TimeSpan duration,
        Func<Task<bool>> ended,
        CancellationToken cancellationToken)
    {
        await _database.MoveClockAsync(queue, duration - BeforeTheEnd, cancellationToken);
        Assert.False(await ended());

        await _database.MoveClockAsync(queue, BeforeTheEnd, cancellationToken);
        Assert.True(await ended());
    }

    // The reason of an item, as an application reads its tables with its own SQL, the same SQL in every provider.
    private async Task<string?> ReadReasonAsync(long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT reason FROM moltaro_work_item WHERE id = @id";
        DbParameter id = read.CreateParameter();
        id.ParameterName = "@id";
        id.Value = itemId;
        read.Parameters.Add(id);

        return await read.ExecuteScalarAsync(cancellationToken) as string;
    }
}
