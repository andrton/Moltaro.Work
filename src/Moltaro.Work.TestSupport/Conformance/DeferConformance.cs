using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// Defer (rule 7 and "Shapes" of concept section 3, WorkHandlerResult.Defer, IWorkStore.ReleaseAsync and the table of
// operations of docs/storage.md): a deferred item waits until its due time by the database's clock, the longest delay
// to its whole length, and is claimed again with the number of the attempt that deferred; deferring never makes an item
// dead, at the attempt limit or more often than it; a defer frees the item's scope; while the item waits, a coalescing
// enqueue moves its due time earlier only while its attempts are at zero, a mark to run again stays, a log or run key
// stays active, and the reason stays as it was. Through a worker a defer is reported as Deferred and counted in
// deferrals, not in retries; the worker sends no statement until the due time and claims the item then without a
// signal, or hands it on once when no lane is free then, also when a look found an earlier item in its place; a defer
// after the stop began is written as a defer, and that of a scoped item hands on once. That a holder whose lease was
// reclaimed cannot defer, and that a defer costs one statement, RetriesConformance states with the other fenced writes.
public abstract class DeferConformance
{
    // The delay of a defer that a case moves the database's clock by, as the retries of the suite use theirs.
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    // The delay of a defer that ends only when a case moves the database's clock by all of it.
    private static readonly TimeSpan LongDelay = TimeSpan.FromHours(1);

    private readonly ConformanceDatabase _database;

    protected DeferConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_deferred_item_is_not_claimable_before_its_due_time_and_is_claimable_at_it_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(null, claim, LongDelay, cancellationToken));
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken));

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            LongDelay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // The longest delay of a defer, the longest of an enqueue, is counted on the database's clock to its end.
    [Fact]
    public async Task A_defer_of_3650_days_ends_at_its_whole_duration_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        TimeSpan delay = TimeSpan.FromDays(3650);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(null, claim, delay, cancellationToken));

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            delay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // The defer gives its attempt back: the claim after it has the number of the attempt that deferred, the first
    // attempt's, and after a retry the second's.
    [Fact]
    public async Task The_claim_after_a_defer_has_the_number_of_the_attempt_that_deferred()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(null, first, Delay, cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim afterFirst = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.Equal(first.Item.Id, afterFirst.Item.Id);
        Assert.Equal(1, afterFirst.Item.Attempt);

        Assert.True(await store.RetryAsync(null, afterFirst, Delay, "The invoice was locked.", cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(2, second.Item.Attempt);

        Assert.True(await store.ReleaseAsync(null, second, Delay, cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim afterSecond = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.Equal(first.Item.Id, afterSecond.Item.Id);
        Assert.Equal(2, afterSecond.Item.Attempt);
    }

    // A queue of one attempt: the handler defers its item three times at that attempt, the limit, each time by zero, so
    // that the item is due again at once. Deferring is not failing: every claim is the first attempt again, never one
    // beyond the limit, and the item completes instead of being dead.
    [Fact]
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
    [Fact]
    public async Task A_deferred_scoped_item_frees_its_scope_so_that_another_item_of_the_scope_is_claimed_while_it_waits()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-1", first.Item.Key);

        Assert.True(await store.ReleaseAsync(null, first, LongDelay, cancellationToken));

        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-2", next.Item.Key);
    }

    // The deferred item waits with the attempts it had before its claim, here none, so an enqueue of its key treats it
    // as any waiting item: its due time becomes the earlier of the two. An enqueue due at once makes it due at once;
    // one due later than the defer leaves the defer's due time.
    [Fact]
    public async Task A_coalescing_enqueue_while_a_deferred_item_waits_with_its_attempts_at_zero_makes_the_due_time_the_earlier_of_the_two()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.ReleaseAsync(null, first, LongDelay, cancellationToken));

        WorkEnqueueResult atOnce = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, atOnce.Status);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(1, second.Item.Attempt);

        Assert.True(await store.ReleaseAsync(null, second, LongDelay, cancellationToken));
        WorkEnqueueResult later = await _database.EnqueueCommittedAsync(
            store,
            queue,
            "invoice-7",
            null,
            LongDelay * 2,
            cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, later.Status);
        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            LongDelay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // After a failed attempt the deferred item waits with that attempt counted, as an item that waits for its retry, so
    // the backoff's rule holds: an enqueue of its key coalesces and keeps the defer's due time.
    [Fact]
    public async Task A_coalescing_enqueue_while_a_deferred_item_waits_after_a_failed_attempt_keeps_its_due_time()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.RetryAsync(null, first, Delay, "The invoice was locked.", cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.ReleaseAsync(null, second, LongDelay, cancellationToken));

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, enqueued.Status);
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken));
        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            LongDelay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // An enqueue while the item is held marks it to run again. The defer keeps the mark: once the deferred run
    // completes, the mark makes the item waiting again, as a new count of attempts, and it runs once more; that run's
    // completion finds no mark, and the item is deleted, so the key adds a new one.
    [Fact]
    public async Task A_coalescing_item_marked_while_held_keeps_its_mark_through_a_defer_and_runs_once_more_after_the_deferred_run_completes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

        Assert.True(await store.ReleaseAsync(null, first, Delay, cancellationToken));
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken));

        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim deferredRun = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(first.Item.Id, deferredRun.Item.Id);
        Assert.Equal(1, deferredRun.Item.Attempt);
        Assert.True(await store.CompleteAsync(null, deferredRun, cancellationToken));

        WorkClaim again = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(first.Item.Id, again.Item.Id);
        Assert.Equal(1, again.Item.Attempt);
        Assert.True(await store.CompleteAsync(null, again, cancellationToken));

        WorkEnqueueResult next = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
        Assert.NotEqual(first.Item.Id, next.ItemId);
    }

    // A deferred log or run item is active, so its key keeps a second item out. The defer writes no reason, so the
    // reason of the failed attempt before it stays, as an application reads it with its own SQL.
    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task A_log_or_run_key_stays_active_while_its_item_is_deferred_and_the_defer_leaves_the_items_reason(WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "mail-7", null, cancellationToken);
        WorkClaim first = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.True(await store.RetryAsync(null, first, Delay, "The mail server was busy.", cancellationToken));
        await _database.MoveClockAsync(queue, Delay, cancellationToken);
        WorkClaim second = await ClaimOneAsync(store, queue, cancellationToken);

        Assert.True(await store.ReleaseAsync(null, second, LongDelay, cancellationToken));

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "mail-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.KeyActive, enqueued.Status);
        Assert.Equal(first.Item.Id, enqueued.ItemId);
        Assert.Equal("The mail server was busy.", await ReadReasonAsync(first.Item.Id, cancellationToken));
    }

    // Each counter is measured before the worker reports the event it counts.
    [Fact]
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

    // The look of the freed lane finds the deferred item waiting, and the worker waits for its due time on its own
    // clock: the deadline is the delay less the moments between the defer and the look, rounded up to a millisecond. Both
    // fall between the database's two times read around them, so no timer is armed before the delay less that span.
    // Nothing is sent meanwhile: at the due time the claim is the one statement since, and nothing sets the queue's key.
    // That the worker knows the due time from its own write, when the freed lane claims without a look, the next case
    // states.
    [Fact]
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
        DateTime beforeDefer = await _database.ReadNowAsync(cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        Assert.Equal(WorkAttemptOutcomeEnum.Deferred, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

        DateTimeOffset dueAt = start + delay;
        await clock.WaitForTimerAsync(dueAt, cancellationToken);
        TimeSpan elapsed = await _database.ReadNowAsync(cancellationToken) - beforeDefer;
        Assert.False(clock.IsTimerDueBy(dueAt - elapsed - TimeSpan.FromMilliseconds(1)));
        int waiting = statements.Value;

        await _database.MoveClockAsync(queue, delay, cancellationToken);
        clock.Advance(delay);

        Assert.Equal(waiting + 1, await claimedAgain.Task.WaitAsync(cancellationToken));
        WorkAttemptEndedEventArgs completed = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, completed.Outcome);
        Assert.Equal(1, completed.Item.Attempt);
        Assert.Equal(0, sets.Value);
    }

    // The retried item of RetriesConformance whose worker's one lane another item keeps busy, deferred instead: both
    // items are due when the worker's first claim takes the deferring one; that claim fills the one lane and finds the
    // busy item claimable, so the worker hands the signal on, and the lane that the defer frees claims the busy item
    // without a look. The worker knows the defer's due time only from its own write, and its lane is busy when that
    // time comes. The second member stands for another worker that has not looked since the defer: after the first
    // hand-on it is woken only when the busy worker sets the queue's key, once for that time.
    [Fact]
    public async Task A_deferred_item_whose_workers_one_lane_another_item_keeps_busy_wakes_another_member_at_its_due_time_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions();
        TimeSpan delay = options.HeartbeatInterval * 3;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-deferring", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-busy", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var busyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            if (item.Key == "invoice-busy")
            {
                busyStarted.TrySetResult();

                return release.Task;
            }

            return Task.FromResult(WorkHandlerResult.Defer(delay));
        });
        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> handedOn = other.WaitAsync(null, cancellationToken).AsTask();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            Assert.Equal(SignalWaitResultEnum.Signaled, await handedOn.WaitAsync(cancellationToken));
            Assert.Equal(WorkAttemptOutcomeEnum.Deferred, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
            await busyStarted.Task.WaitAsync(cancellationToken);

            // The hand-on that woke the member is counted after the wake.
            await sets.WaitForAsync(1, cancellationToken);
            Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
            long wakes = sets.Value;

            // Both clocks move one heartbeat at a time: the heartbeats before the defer's due time hand nothing on.
            for (int beat = 1; beat <= 3; beat++)
            {
                await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * beat), cancellationToken);
                Assert.False(woken.IsCompleted);
                Assert.Equal(wakes, sets.Value);

                await _database.MoveClockAsync(queue, options.HeartbeatInterval, cancellationToken);
                clock.Advance(options.HeartbeatInterval);
            }

            Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
            await sets.WaitForAsync(wakes + 1, cancellationToken);
            Assert.Equal(wakes + 1, sets.Value);

            // Once for that time: the next heartbeat of the busy worker sets the key no more.
            DateTimeOffset heartbeat = start + delay + options.HeartbeatInterval;
            await clock.WaitForTimersAsync(1, heartbeat, cancellationToken);
            clock.Advance(options.HeartbeatInterval);
            await clock.WaitForTimersAsync(1, heartbeat + options.HeartbeatInterval, cancellationToken);

            Assert.Equal(wakes + 1, sets.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The worker's first claim takes invoice-deferring, whose defer's due time the worker knows from its own write, and
    // the look of the lane it frees finds the earlier due time of invoice-later in its place. The claim of
    // invoice-later at that time fills the one lane and finds the defer's due time, which the busy worker hands on at
    // that time. The member stands for another worker that has not looked since the defer: it is woken at the defer's
    // due time with one set, and not before.
    [Fact]
    public async Task A_deferred_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        TimeSpan beat = options.HeartbeatInterval;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-deferring", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, beat * 2, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var laterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            if (item.Key == "invoice-later")
            {
                laterStarted.TrySetResult();

                return release.Task;
            }

            return Task.FromResult(WorkHandlerResult.Defer(beat * 4));
        });
        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Deferred, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

            // Both clocks move one heartbeat at a time: the free lane waits for invoice-later's due time.
            for (int heartbeat = 1; heartbeat <= 2; heartbeat++)
            {
                await clock.WaitForTimerAsync(start + (beat * 2), cancellationToken);
                Assert.False(woken.IsCompleted);

                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            await laterStarted.Task.WaitAsync(cancellationToken);

            // The heartbeats of invoice-later before the defer's due time hand nothing on.
            for (int heartbeat = 3; heartbeat <= 4; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (beat * heartbeat), cancellationToken);
                Assert.False(woken.IsCompleted);
                Assert.Equal(0, sets.Value);

                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
            await sets.WaitForAsync(1, cancellationToken);
            Assert.Equal(1, sets.Value);

            // Once for that time: the next heartbeat of the busy worker sets the key no more.
            await clock.WaitForTimersAsync(1, start + (beat * 5), cancellationToken);
            clock.Advance(beat);
            await clock.WaitForTimersAsync(1, start + (beat * 6), cancellationToken);

            Assert.Equal(1, sets.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The handler returns its defer after the stop cancelled its token: the stop does not release it at once, as it
    // releases a failure, but writes the defer with its delay.
    [Fact]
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
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken));

        await _database.MoveClockAsync(queue, LongDelay, cancellationToken);
        WorkClaim next = await ClaimOneAsync(store, queue, cancellationToken);
        Assert.Equal(ended.Item.Id, next.Item.Id);
        Assert.Equal(1, next.Item.Attempt);
    }

    // The scoped stop of ScopesConformance, with a defer: the stopping worker holds the scope's first item with its one
    // lane, and the other worker has looked, found the scope's second item behind the hold, and waits for its idle
    // bound. The stop's leave hands on the signal that the stopping worker held, which the sets do not count; the other
    // worker claims and looks for nothing, because the hold has not ended, and waits again. Only then does the handler
    // return its defer, which ends the hold. The stopping worker does not hand on at once after the defer, as after a
    // release, but once all its attempts ended: one set, which starts the second item on the other worker without a
    // clock moved, while the deferred item waits.
    [Fact]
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
