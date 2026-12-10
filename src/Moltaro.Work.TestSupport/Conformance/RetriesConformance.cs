using System.Data.Common;
using System.Diagnostics.Metrics;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// Retries, dead items, releases and requeue (rules 6, 7 and 8 and "Shapes" of concept section 3, the remarks of
// WorkWorker.RunAsync, WorkClient.RequeueAsync and the table of operations of docs/storage.md): a retried item is due
// again after its delay by the database's clock, which an enqueue of its key does not shorten, and the worker takes it
// then without a signal or hands it on while its lanes are busy, at that time however long a collector of its metric
// takes, also when a look found an earlier item in its place; after the attempt limit, or a give-up, an item is dead
// with its reason until a requeue, and counts among the dead items of its queue until then; a lease lost on the last
// attempt makes the item dead without its handler; a stop releases what runs and wakes another worker; that state lives
// in the item, not in a store or a worker; every write is fenced, a defer too, and with the current fence it waits for
// a lock and keeps or applies a mark; a dead coalescing item is revived by an enqueue, which takes it out of the dead
// items of its queue; and the longest durations end at their whole length. The worker reports a retry, a give-up and a
// release of each attempt, a failure after an attempt's timeout is recorded as the timeout, and a handler that outlives
// its lease loses the item.
public abstract class RetriesConformance
{
    private readonly ConformanceDatabase _database;

    protected RetriesConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(1, next.Item.Attempt);
    }

    // The handler ends with a throw when its token is cancelled at the timeout.
    [Fact]
    public async Task A_handler_that_throws_after_its_attempt_timeout_is_retried_as_a_timeout()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var handler = new DelegateHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);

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

    // The attempt timeout is far shorter than the lease, and the handler goes on after its token was cancelled.
    [Fact]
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
        var options = new WorkWorkerOptions
        {
            LeaseDuration = ConformanceDatabase.Lease,
            AttemptTimeout = TimeSpan.FromMilliseconds(1),
        };

        await using var worker = ConformanceWorker.Start(store, queue, handler, options);
        WorkClaim next;

        try
        {
            await timedOut.Task.WaitAsync(cancellationToken);

            // No heartbeat renews the lease after the timeout: once it ended by the database's clock, the next claim
            // takes the item, and that is an attempt.
            await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
            IWorkStore other = _database.CreateStore();
            next = Assert.Single((await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        }
        finally
        {
            // The handler ends also when a wait, a statement or the claim's assertion failed, so that the stop does not
            // wait for it for ever.
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(2, next.Item.Attempt);
        Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
    }

    [Fact]
    public async Task A_retried_item_is_due_again_after_its_delay_as_its_next_attempt()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.True(await store.RetryAsync(null, first, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));
        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(2, second.Item.Attempt);
    }

    // The backoff protects an item that failed: an enqueue while the item waits for its retry coalesces and keeps the
    // retry's due time, where it would make an item that waits with no attempt due at once.
    [Fact]
    public async Task An_enqueue_while_the_item_waits_for_a_retry_keeps_its_due_time()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.RetryAsync(null, first, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, enqueued.Status);
        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(2, second.Item.Attempt);
    }

    [Fact]
    public async Task A_given_up_item_is_dead_until_a_requeue_makes_it_waiting_with_its_attempts_from_zero()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim given = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, given.Item.Id, cancellationToken));
        Assert.True(await store.GiveUpAsync(null, given, "The invoice is gone.", cancellationToken));

        // A dead item is not claimed, however late it is.
        await _database.MoveClockAsync(queue, TimeSpan.FromHours(1), cancellationToken);
        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, given.Item.Id, cancellationToken));
        WorkClaim requeued = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(given.Item.Id, requeued.Item.Id);
        Assert.Equal(1, requeued.Item.Attempt);
    }

    // A new store stands for a process that started after the first one stopped.
    [Fact]
    public async Task A_new_store_continues_the_attempts_and_the_delay_of_an_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore before = _database.CreateStore();
        await _database.EnqueueCommittedAsync(before, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await before.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await before.RetryAsync(null, first, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));

        IWorkStore after = _database.CreateStore();
        Assert.Empty((await after.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim second = Assert.Single((await after.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(2, second.Item.Attempt);
    }

    // The worker learns the retry's due time from the database and waits for it on its own clock; nothing sets the
    // queue's key.
    [Fact]
    public async Task A_failed_item_starts_again_after_its_backoff_by_the_database_clock_without_a_signal()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((item, _) =>
        {
            if (item.Attempt == 1)
            {
                throw new InvalidOperationException("The invoice is locked.");
            }

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        DateTime beforeRetry = await _database.ReadNowAsync(cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        Assert.Equal(WorkAttemptOutcomeEnum.Retried, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

        // The deadline is the queue's first retry delay that the database counted, less the moments between the retry and
        // the look, rounded up to a millisecond. Both fall between the database's two times read around them, so no timer
        // is armed before the delay less that span.
        DateTimeOffset dueAt = start + queue.RetryDelay;
        await clock.WaitForTimerAsync(dueAt, cancellationToken);
        TimeSpan elapsed = await _database.ReadNowAsync(cancellationToken) - beforeRetry;
        Assert.False(clock.IsTimerDueBy(dueAt - elapsed - TimeSpan.FromMilliseconds(1)));

        await _database.MoveClockAsync(queue, queue.RetryDelay, cancellationToken);
        clock.Advance(queue.RetryDelay);

        WorkAttemptEndedEventArgs completed = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, completed.Outcome);
        Assert.Equal(2, completed.Item.Attempt);
        Assert.Equal(0, sets.Value);
    }

    // Both items are due when the worker's first claim takes the failing one; that claim fills the one lane and
    // finds the busy item claimable, so the worker hands the signal on, and the lane that the retry frees claims the busy
    // item without a look. The worker knows the retry's due time only from its own retry, and its lane is busy when that
    // time comes. The second member stands for another worker that has not looked since the retry: after the first
    // hand-on it is woken only when the busy worker sets the queue's key, once for that time.
    [Fact]
    public async Task A_retried_item_whose_workers_one_lane_another_item_keeps_busy_wakes_another_member_at_its_due_time_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions();
        WorkQueue queue = ConformanceDatabase.CreateQueue(
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { RetryDelay = options.HeartbeatInterval * 3 });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-failing", null, cancellationToken);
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

            throw new InvalidOperationException("The invoice is locked.");
        });
        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> handedOn = other.WaitAsync(null, cancellationToken).AsTask();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            Assert.Equal(SignalWaitResultEnum.Signaled, await handedOn.WaitAsync(cancellationToken));
            Assert.Equal(WorkAttemptOutcomeEnum.Retried, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
            await busyStarted.Task.WaitAsync(cancellationToken);

            // The hand-on that woke the member is counted after the wake.
            await sets.WaitForAsync(1, cancellationToken);
            Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
            long wakes = sets.Value;

            // Both clocks move one heartbeat at a time: the heartbeats before the retry's due time hand nothing on.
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
            DateTimeOffset heartbeat = start + queue.RetryDelay + options.HeartbeatInterval;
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

    // The worker's first claim takes invoice-failing, whose retry's due time the worker knows from its own write, and
    // the look of the lane it frees finds the earlier due time of invoice-later in its place. The claim of
    // invoice-later at that time fills the one lane and finds the retry's due time, which the busy worker hands on at
    // that time. The member stands for another worker that has not looked since the retry: it is woken at the retry's
    // due time with one set, and not before.
    [Fact]
    public async Task A_retried_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        TimeSpan beat = options.HeartbeatInterval;
        WorkQueue queue = ConformanceDatabase.CreateQueue(
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { RetryDelay = beat * 4 });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-failing", null, cancellationToken);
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

            throw new InvalidOperationException("The invoice is locked.");
        });
        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Retried, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

            // Both clocks move one heartbeat at a time: the free lane waits for invoice-later's due time.
            for (int heartbeat = 1; heartbeat <= 2; heartbeat++)
            {
                await clock.WaitForTimerAsync(start + (beat * 2), cancellationToken);
                Assert.False(woken.IsCompleted);

                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            await laterStarted.Task.WaitAsync(cancellationToken);

            // The heartbeats of invoice-later before the retry's due time hand nothing on.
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

    // As above, with a collector of the metric moltaro.work.retries whose work takes 2 seconds of the worker's clock
    // and of the database's; it runs on the worker's loop, inside the measurement of the retry. The retry is due its
    // delay after its write, so the busy worker hands the item on at that time, not 2 seconds later. The retry is due
    // before the busy item's first heartbeat, so the hand-on is the only timer armed by then.
    [Fact]
    public async Task A_retried_items_hand_on_comes_at_its_due_time_however_long_a_collector_of_the_retries_metric_takes()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions();
        TimeSpan collecting = TimeSpan.FromSeconds(2);
        WorkQueue queue = ConformanceDatabase.CreateQueue(
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { RetryDelay = options.HeartbeatInterval / 2 });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-failing", null, cancellationToken);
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

            throw new InvalidOperationException("The invoice is locked.");
        });
        using MeterListener collector = StartSlowCollector(queue, clock, collecting, cancellationToken);
        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> handedOn = other.WaitAsync(null, cancellationToken).AsTask();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            Assert.Equal(SignalWaitResultEnum.Signaled, await handedOn.WaitAsync(cancellationToken));
            Assert.Equal(WorkAttemptOutcomeEnum.Retried, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
            await busyStarted.Task.WaitAsync(cancellationToken);

            // The hand-on that woke the member is counted after the wake.
            await sets.WaitForAsync(1, cancellationToken);
            Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
            long wakes = sets.Value;

            // The round that waits for the hand-on arms it before the busy item's first heartbeat, which counts from the
            // claim after the collector's time.
            await clock.WaitForTimersAsync(1, start + collecting + options.HeartbeatInterval, cancellationToken);
            Assert.True(clock.IsTimerDueBy(start + queue.RetryDelay));

            // Both clocks reach the retry's due time.
            await _database.MoveClockAsync(queue, queue.RetryDelay - collecting, cancellationToken);
            clock.Advance(queue.RetryDelay - collecting);

            Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
            await sets.WaitForAsync(wakes + 1, cancellationToken);
            Assert.Equal(wakes + 1, sets.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Rule 7: the backoff doubles after each failed attempt, by the database's clock, and the last attempt gives up. The
    // database's clock runs on while the case's clock stands, so each deadline is checked to lie no earlier than its
    // backoff less the span between two readings of the database's clock, one before the retry and one after the look
    // that armed the deadline: a delay that did not double fails, and AttemptPolicyTests holds the exact doubling.
    [Fact]
    public async Task An_item_that_keeps_failing_is_retried_after_a_doubling_backoff_and_is_dead_after_its_attempt_limit_with_its_text()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var queueOptions = new WorkQueueOptions
        {
            AttemptLimit = 3,
            RetryDelay = TimeSpan.FromSeconds(10),
            MaxRetryDelay = TimeSpan.FromMinutes(1),
        };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, queueOptions);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var failure = new InvalidOperationException("The invoice is locked.");
        var handler = new DelegateHandler((_, _) => throw failure);
        DateTime beforeFirstRetry = await _database.ReadNowAsync(cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        WorkAttemptEndedEventArgs first = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Retried, first.Outcome);
        Assert.Equal(1, first.Item.Attempt);

        // 10 seconds after the first attempt.
        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(10), cancellationToken);
        DateTime afterFirstLook = await _database.ReadNowAsync(cancellationToken);
        TimeSpan firstSpan = afterFirstLook - beforeFirstRetry;
        Assert.False(clock.IsTimerDueBy(start + TimeSpan.FromSeconds(10) - firstSpan - TimeSpan.FromMilliseconds(1)));
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(10));

        WorkAttemptEndedEventArgs second = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Retried, second.Outcome);
        Assert.Equal(2, second.Item.Attempt);

        // 20 seconds after the second attempt, which ran at 10.
        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
        TimeSpan secondSpan = await _database.ReadNowAsync(cancellationToken) - afterFirstLook;
        Assert.False(clock.IsTimerDueBy(start + TimeSpan.FromSeconds(30) - secondSpan - TimeSpan.FromMilliseconds(1)));
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(20), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(20));

        WorkAttemptEndedEventArgs last = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Dead, last.Outcome);
        Assert.Equal(3, last.Item.Attempt);
        Assert.Same(failure, last.Exception);
        Assert.Contains("The invoice is locked.", last.Reason, StringComparison.Ordinal);
    }

    // Rule 6: the holder of the last attempt died, so its lease ended without an outcome, and that attempt counted. The
    // next claim is beyond the limit: the worker gives the item up without its handler, and no exception is reported.
    [Fact]
    public async Task A_lease_lost_on_the_last_attempt_makes_the_item_dead_at_the_next_claim_without_running_the_handler()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        int handled = 0;
        var handler = new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref handled);

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        await using (var worker = ConformanceWorker.Start(store, queue, handler))
        {
            WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

            Assert.Equal(WorkAttemptOutcomeEnum.Dead, ended.Outcome);
            Assert.Equal(2, ended.Item.Attempt);
            Assert.Equal(
                "Attempt 2 is beyond the attempt limit of 1: the lease of the attempt before it ended without an outcome.",
                ended.Reason);
            Assert.Null(ended.Exception);
        }

        Assert.Equal(0, Volatile.Read(ref handled));
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, enqueued.ItemId, cancellationToken));
    }

    // The stopping worker has left its queue's signal, so the other member, which stands for another worker, is the
    // one that a set of the key reaches. The released item is waiting for it, with the attempt given back.
    [Fact]
    public async Task A_stop_that_releases_a_running_item_wakes_another_member()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        await using SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(store, signals);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);

            return WorkHandlerResult.Completed;
        });
        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        await started.Task.WaitAsync(cancellationToken);
        Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
        await worker.StopAsync();

        Assert.Equal(WorkAttemptOutcomeEnum.Released, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(1, next.Item.Attempt);
    }

    // Rule 8: a worker of a process that starts later, over a store of its own, continues from the item's attempts; the
    // first process stopped once its attempt was retried.
    [Fact]
    public async Task A_new_worker_continues_the_attempts_of_an_item_and_gives_it_up_at_its_limit()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 2 });
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "invoice-7", null, cancellationToken);
        var failure = new InvalidOperationException("The invoice is locked.");
        var handler = new DelegateHandler((_, _) => throw failure);

        await using (var before = ConformanceWorker.Start(_database.CreateStore(), queue, handler))
        {
            WorkAttemptEndedEventArgs first = await before.NextAttemptEndedAsync(cancellationToken);

            Assert.Equal(WorkAttemptOutcomeEnum.Retried, first.Outcome);
            Assert.Equal(1, first.Item.Attempt);
        }

        await _database.MoveClockAsync(queue, queue.RetryDelay, cancellationToken);

        await using var after = ConformanceWorker.Start(_database.CreateStore(), queue, handler);
        WorkAttemptEndedEventArgs last = await after.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Dead, last.Outcome);
        Assert.Equal(2, last.Item.Attempt);
    }

    // Once the requeue committed, the client sets the queue's signal, and the waiting worker takes the item at once,
    // as its first attempt again.
    [Fact]
    public async Task A_requeue_through_the_client_wakes_a_worker_that_handles_the_item_again_from_its_first_attempt()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        int attempts = 0;
        var handler = new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("The receiver is down.");
            }

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        var options = new WorkWorkerOptions();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        Assert.Equal(WorkAttemptOutcomeEnum.Dead, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await client.RequeueAsync(queue, enqueued.ItemId, cancellationToken));

        WorkAttemptEndedEventArgs again = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, again.Outcome);
        Assert.Equal(1, again.Item.Attempt);
        Assert.Equal(1, sets.Value);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // A waiting item, a held one, a dead item of another queue, and an id that no item has. Each requeue writes nothing:
    // the waiting item is claimed as its first attempt, the held one keeps its holder, and the other queue's dead item is
    // requeued in its own queue.
    [Fact]
    public async Task A_requeue_of_an_item_that_is_not_a_dead_item_of_its_queue_reports_NotDead_and_writes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue otherQueue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-held", null, cancellationToken);
        WorkClaim held = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        WorkEnqueueResult waiting = await _database.EnqueueCommittedAsync(store, queue, "invoice-waiting", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, otherQueue, "invoice-dead", null, cancellationToken);
        WorkClaim dead = Assert.Single((await store.ClaimAsync(otherQueue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, dead, "The invoice is gone.", cancellationToken));

        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, waiting.ItemId, cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, held.Item.Id, cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, dead.Item.Id, cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, long.MaxValue, cancellationToken));

        Assert.Same(held, Assert.Single((await store.HeartbeatAsync([held], ConformanceDatabase.Lease, cancellationToken)).Renewed));
        WorkClaim claimed = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(waiting.ItemId, claimed.Item.Id);
        Assert.Equal(1, claimed.Item.Attempt);
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(otherQueue, dead.Item.Id, cancellationToken));
    }

    // The requeue makes the dead item wait again: the look counts it in the depth and no longer among the dead items.
    [Fact]
    public async Task A_requeued_item_no_longer_counts_among_the_dead_items_of_its_queue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        WorkNextDue before = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, before.DeadItems);
        Assert.Equal(0, before.Depth);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));

        WorkNextDue after = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(0, after.DeadItems);
        Assert.Equal(1, after.Depth);
    }

    // The enqueue of its key revives the dead coalescing item, which waits again: the look counts it in the depth and no
    // longer among the dead items.
    [Fact]
    public async Task An_enqueue_that_revives_a_dead_coalescing_item_takes_it_out_of_the_dead_items_of_its_queue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        WorkNextDue before = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, before.DeadItems);
        Assert.Equal(0, before.Depth);

        WorkEnqueueResult revived = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, dead.ItemId), revived);

        WorkNextDue after = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(0, after.DeadItems);
        Assert.Equal(1, after.Depth);
    }

    // Rule 5: the item was claimed again after its lease ended; the first claim's writes change nothing, and the item is
    // still held with the current fence. A defer is a release with a delay, fenced as every write.
    [Theory]
    [InlineData("retry")]
    [InlineData("give-up")]
    [InlineData("release")]
    [InlineData("defer")]
    public async Task A_retry_a_give_up_a_release_or_a_defer_with_a_reclaimed_fence_is_refused_and_writes_nothing(string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim reclaimed = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim current = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.False(await ConformanceDatabase.WriteAsync(store, reclaimed, write, cancellationToken));

        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([current], ConformanceDatabase.Lease, cancellationToken);
        Assert.Same(current, Assert.Single(heartbeat.Renewed));
        Assert.Empty(heartbeat.Refused);
        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, current.Item.Id, cancellationToken));
        Assert.True(await store.CompleteAsync(null, current, cancellationToken));
    }

    // The enqueue of the key, in a transaction still open, marks the held item to run again and locks its row. A retry
    // waits for that lock and keeps the mark it finds: after the retry's attempt the mark makes the item waiting again,
    // as a new count of attempts; without a mark the completed item is deleted, and the key adds a new one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_retry_with_the_current_fence_waits_for_an_uncommitted_enqueue_of_the_key_and_keeps_its_mark(bool commit)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkClaim claim = await WriteBehindAnOpenEnqueueAsync(
            store,
            queue,
            held => store.RetryAsync(null, held, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken),
            commit,
            cancellationToken);

        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim retried = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(2, retried.Item.Attempt);
        Assert.True(await store.CompleteAsync(null, retried, cancellationToken));

        await AssertMarkAppliedAsync(store, queue, claim, commit, cancellationToken);
    }

    // As for a retry: the release waits for the lock, makes the item waiting at once with the attempt given back, and
    // keeps the mark it finds.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_release_with_the_current_fence_waits_for_an_uncommitted_enqueue_of_the_key_and_keeps_its_mark(bool commit)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkClaim claim = await WriteBehindAnOpenEnqueueAsync(
            store,
            queue,
            held => store.ReleaseAsync(null, held, TimeSpan.Zero, cancellationToken),
            commit,
            cancellationToken);

        WorkClaim released = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(1, released.Item.Attempt);
        Assert.True(await store.CompleteAsync(null, released, cancellationToken));

        await AssertMarkAppliedAsync(store, queue, claim, commit, cancellationToken);
    }

    // A give-up that finds the mark of the committed enqueue revives the item at once, as its first attempt; one
    // that finds no mark leaves it dead, until a requeue.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_give_up_with_the_current_fence_waits_for_an_uncommitted_enqueue_of_the_key_and_is_revived_by_its_mark(bool commit)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkClaim claim = await WriteBehindAnOpenEnqueueAsync(
            store,
            queue,
            held => store.GiveUpAsync(null, held, "The invoice is gone.", cancellationToken),
            commit,
            cancellationToken);

        WorkRequeueStatusEnum requeue = await store.RequeueAsync(queue, claim.Item.Id, cancellationToken);
        Assert.Equal(commit ? WorkRequeueStatusEnum.NotDead : WorkRequeueStatusEnum.Requeued, requeue);
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(claim.Item.Id, next.Item.Id);
        Assert.Equal(1, next.Item.Attempt);
    }

    // The dead item is waiting again, with the same id, as its first attempt.
    [Fact]
    public async Task An_enqueue_of_a_dead_coalescing_item_revives_it_with_its_attempts_from_zero()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim given = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, given, "The invoice is gone.", cancellationToken));

        WorkEnqueueResult revived = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, revived.Status);
        Assert.Equal(enqueued.ItemId, revived.ItemId);
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(enqueued.ItemId, next.Item.Id);
        Assert.Equal(1, next.Item.Attempt);
    }

    // An enqueue while the item was held marked it to run again; the give-up applies the mark as an enqueue of a
    // dead item would, so the item is waiting, not dead.
    [Fact]
    public async Task A_give_up_of_a_coalescing_item_that_an_enqueue_marked_while_held_revives_it_with_its_attempts_from_zero()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim given = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

        Assert.True(await store.GiveUpAsync(null, given, "The invoice is gone.", cancellationToken));

        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, given.Item.Id, cancellationToken));
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(given.Item.Id, next.Item.Id);
        Assert.Equal(1, next.Item.Attempt);
    }

    // Question B: the longest delay of an enqueue is counted on the database's clock to its end, not cut short.
    [Fact]
    public async Task An_enqueue_delay_of_3650_days_ends_at_its_whole_duration_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        TimeSpan delay = TimeSpan.FromDays(3650);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, delay, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            delay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    [Fact]
    public async Task A_retry_delay_of_3650_days_ends_at_its_whole_duration_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        TimeSpan delay = TimeSpan.FromDays(3650);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.True(await store.RetryAsync(null, claim, delay, "The invoice is locked.", cancellationToken));

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            delay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // The lease ends: the item is claimed again, as its next attempt.
    [Fact]
    public async Task A_lease_of_two_days_ends_at_its_whole_duration_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        TimeSpan lease = TimeSpan.FromDays(2);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, lease, cancellationToken)).Claims);

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            lease,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // The dead item expires: the next expiry is due.
    [Fact]
    public async Task A_dead_retention_of_3650_days_ends_at_its_whole_duration_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan retention = TimeSpan.FromDays(3650);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = retention });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));

        TimeSpan? untilExpired = (await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired;
        Assert.InRange(untilExpired!.Value, retention - ConformanceDatabase.BeforeTheEnd, retention);

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            retention,
            async () => (await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired == TimeSpan.Zero,
            cancellationToken);
    }

    // A store whose statements are counted retries a batch, releases one, defers one, gives one up and requeues the dead
    // items, as workers and an application do: each write is one statement, as the rule "Statements" of docs/storage.md
    // fixes it. A defer is a release with a delay.
    [Fact]
    public async Task A_retry_a_release_a_defer_a_give_up_and_a_requeue_each_cost_one_statement_per_item()
    {
        const int batch = 10;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore enqueuing = _database.CreateStore();

        for (int invoice = 1; invoice <= batch; invoice++)
        {
            await _database.EnqueueCommittedAsync(enqueuing, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);

        double retry = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken),
            claim => store.RetryAsync(null, claim, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        double release = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken),
            claim => store.ReleaseAsync(null, claim, TimeSpan.Zero, cancellationToken));

        double defer = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken),
            claim => store.ReleaseAsync(null, claim, TimeSpan.FromSeconds(10), cancellationToken));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        IReadOnlyList<WorkClaim> dead = await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken);
        double giveUp = await ConformanceDatabase.CountPerItemAsync(
            statements,
            dead,
            claim => store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));

        int beforeRequeue = statements.Value;

        foreach (WorkClaim claim in dead)
        {
            Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, claim.Item.Id, cancellationToken));
        }

        double requeue = (double)(statements.Value - beforeRequeue) / batch;

        Assert.Equal(1, retry);
        Assert.Equal(1, release);
        Assert.Equal(1, defer);
        Assert.Equal(1, giveUp);
        Assert.Equal(1, requeue);
    }

    // Has an open transaction enqueue the key of a held item, which marks the item to run again and locks its row, starts
    // write with the claim's current fence, and once write waits for that lock, commits or rolls back the transaction.
    // Returns the claim, once write accepted it.
    private async Task<WorkClaim> WriteBehindAnOpenEnqueueAsync(
        IWorkStore store,
        WorkQueue queue,
        Func<WorkClaim, Task<bool>> write,
        bool commit,
        CancellationToken cancellationToken)
    {
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Task<bool> written;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkEnqueueResult marked = await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

            written = write(claim);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(written.IsCompleted);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        Assert.True(await written);

        return claim;
    }

    // After the completion of the item's next attempt: a mark made it waiting again, as a new count of attempts; without
    // one the item was deleted, and the key adds a new item.
    private async Task AssertMarkAppliedAsync(
        IWorkStore store,
        WorkQueue queue,
        WorkClaim claim,
        bool marked,
        CancellationToken cancellationToken)
    {
        if (marked)
        {
            WorkClaim again = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.Equal(claim.Item.Id, again.Item.Id);
            Assert.Equal(1, again.Item.Attempt);
        }
        else
        {
            WorkEnqueueResult next = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
            Assert.NotEqual(claim.Item.Id, next.ItemId);
        }
    }

    // A collector of the queue's measurements of moltaro.work.retries whose work takes "collecting": it moves the
    // database's clock of the queue and then advances the clock inside each measurement, as time passes on both while a
    // slow collector runs, and blocks the worker's loop meanwhile, as a slow collector does. The case disposes it.
    private MeterListener StartSlowCollector(
        WorkQueue queue,
        FakeClock clock,
        TimeSpan collecting,
        CancellationToken cancellationToken)
    {
        var collector = new MeterListener();
        collector.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == WorkMetrics.MeterName && instrument.Name == "moltaro.work.retries")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        collector.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "moltaro.work.queue" && Equals(tag.Value, queue.Name))
                {
                    _database.MoveClockAsync(queue, collecting, cancellationToken).GetAwaiter().GetResult();
                    clock.Advance(collecting);
                }
            }
        });

        collector.Start();

        return collector;
    }
}
