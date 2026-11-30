using System.Collections.Concurrent;
using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The worker on a real database (rules 2, 3 and 6 of concept section 3, W6, W7, W9, W12, W16): a commit and its wake
// start the handler, a due time starts it on the database's clock, an idle worker sends no statement before its idle
// bound and none for a locked due item, workers hand the signal on, its lanes bound the handlers that run at once,
// heartbeats keep a lease until the attempt's timeout, a handler whose item was claimed again is cancelled and refused,
// a stop waits for the handlers, and the run ends only by the refusal of its database, a subscriber that threw or a
// failed wait for its signal. It measures each claim, each reported outcome and each look through WorkMetrics.
//
// A case of waiting gives the signal host and the client one FakeClock (W6) and moves it, and the database's clock,
// only once the worker has armed the timer of its wait. A worker's own deadlines are the now of that clock plus a
// duration, so a case finds them at an instant it knows.
public abstract class WorkerConformance
{
    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly ConformanceDatabase _database;

    protected WorkerConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_completed_attempt_is_reported_as_Completed_after_the_item_was_completed()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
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
        Assert.Empty((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // The worker's lease is long and its heartbeats rare, so that only the case's move of the database's clock ends the
    // lease while the handler runs.
    [Fact]
    public async Task A_completion_that_the_fence_refused_is_reported_as_Refused()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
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
        WorkClaim taken;

        try
        {
            taken = Assert.Single((await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        }
        finally
        {
            // The handler ends also when the claim's assertion failed, so that the stop does not wait for it for ever.
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
        Assert.Equal(1, ended.Item.Attempt);
        Assert.Null(ended.Reason);

        // The refusal wrote nothing: the item is still held by the other claim.
        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([taken], ConformanceDatabase.Lease, cancellationToken);
        Assert.Same(taken, Assert.Single(heartbeat.Renewed));
        Assert.Empty(heartbeat.Refused);
    }

    // Rule 2: the worker found nothing and waits for its signal, which the wake after the commit sets.
    [Fact]
    public async Task A_commit_and_its_wake_start_the_handler_without_moving_a_clock()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions();

        await using var worker = ConformanceWorker.Start(client, queue, StartingHandler(started), options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

        WorkEnqueueResult enqueued = await CommitAndWakeAsync(client, queue, "invoice-7", null, cancellationToken);

        WorkItem item = await started.Task.WaitAsync(cancellationToken);
        Assert.Equal(enqueued.ItemId, item.Id);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // W6: the database says how long the item has left, and the worker waits that long by its client's clock.
    [Fact]
    public async Task An_item_due_in_30_seconds_starts_once_the_clocks_of_the_database_and_the_worker_moved()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await EnqueueCommittedAsync(store, queue, "invoice-7", TimeSpan.FromSeconds(30), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var worker = ConformanceWorker.Start(client, queue, StartingHandler(started));
        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
        Assert.False(started.Task.IsCompleted);

        // The deadline is the 30 seconds that the database counted, less the moments between the enqueue and the look,
        // rounded up to a millisecond: it lies within the last second before them, and no timer is armed earlier.
        Assert.False(clock.IsTimerDueBy(start + TimeSpan.FromSeconds(29)));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal("invoice-7", (await started.Task.WaitAsync(cancellationToken)).Key);
    }

    // Rule 3: the worker waits for its signal or its idle bound and arms no timer that would wake it sooner; at the idle
    // bound it looks once and waits again.
    [Fact]
    public async Task An_idle_worker_sends_no_statement_before_its_idle_bound_and_one_then()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var options = new WorkWorkerOptions();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int idle = statements.Value;

        Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));

        clock.Advance(options.IdleBound);
        await statements.WaitForAsync(idle + 1, cancellationToken);
        await clock.WaitForTimersAsync(1, start + (options.IdleBound * 2), cancellationToken);

        Assert.Equal(idle + 1, statements.Value);
    }

    // W16: one wake reaches one of the two waiting workers. The first two handlers wait until both run, which each
    // worker, with its one lane, reaches only if the worker that took the first item handed the signal on to the other.
    [Fact]
    public async Task Two_workers_of_one_lane_each_share_a_commit_of_three_items_without_waiting_for_an_idle_bound()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var firstClient = new WorkClient(_database.CreateStore(), signals, clock);
        var secondClient = new WorkClient(_database.CreateStore(), signals, clock);
        var options = new WorkWorkerOptions();
        var bothRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handledBy = new ConcurrentQueue<int>();
        int running = 0;

        IWorkHandler HandlerOf(int worker) => new DelegateHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref running) == 2)
            {
                bothRun.TrySetResult();
            }

            await bothRun.Task.WaitAsync(token);
            handledBy.Enqueue(worker);

            if (handledBy.Count == 3)
            {
                allHandled.TrySetResult();
            }

            return WorkHandlerResult.Completed;
        });

        await using var first = ConformanceWorker.Start(firstClient, queue, HandlerOf(1), options);
        await using var second = ConformanceWorker.Start(secondClient, queue, HandlerOf(2), options);
        await clock.WaitForTimersAsync(2, start + options.IdleBound, cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkTransaction work = firstClient.Join(transaction);

            for (int invoice = 1; invoice <= 3; invoice++)
            {
                await work.EnqueueAsync(queue, key: $"invoice-{invoice}", cancellationToken: cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);
        }

        await allHandled.Task.WaitAsync(cancellationToken);

        Assert.Contains(1, handledBy);
        Assert.Contains(2, handledBy);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // W16: the worker knows the due time of the second item from its look, and its one lane is busy with the first when
    // that time comes. The second member stands for another worker that has not looked since the item was enqueued: it
    // is woken only when the busy worker sets the queue's key, once for that time.
    [Fact]
    public async Task A_due_time_reached_while_the_lanes_of_a_worker_are_busy_wakes_another_member_once()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await EnqueueCommittedAsync(store, queue, "invoice-later", TimeSpan.FromSeconds(30), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return release.Task;
        });
        var options = new WorkWorkerOptions();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
            await CommitAndWakeAsync(client, queue, "invoice-now", null, cancellationToken);
            Assert.Equal("invoice-now", (await started.Task.WaitAsync(cancellationToken)).Key);

            using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
            Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
            Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
            long wakes = sets.Value;

            // Both clocks move one heartbeat at a time: the heartbeats before the due time hand nothing on.
            for (int beat = 1; beat <= 3; beat++)
            {
                await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * beat), cancellationToken);
                Assert.False(woken.IsCompleted);
                Assert.Equal(wakes, sets.Value);

                await _database.MoveClockAsync(queue, options.HeartbeatInterval, cancellationToken);
                clock.Advance(options.HeartbeatInterval);
            }

            Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
            Assert.Equal(wakes + 1, sets.Value);

            // Once for that time: the next heartbeat of the busy worker sets the key no more.
            DateTimeOffset heartbeat = start + TimeSpan.FromSeconds(30) + options.HeartbeatInterval;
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

    // W16: the enqueue while the item is held commits without a wake, so only the worker's own look after its
    // completion finds the item waiting again.
    [Fact]
    public async Task A_completion_that_applies_a_mark_starts_the_item_again_without_a_signal()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var firstRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var again = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            if (firstRuns.TrySetResult())
            {
                return release.Task;
            }

            again.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        await firstRuns.Task.WaitAsync(cancellationToken);

        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);
        release.SetResult(WorkHandlerResult.Completed);

        WorkItem item = await again.Task.WaitAsync(cancellationToken);
        Assert.Equal(enqueued.ItemId, item.Id);
        Assert.Equal(1, item.Attempt);
        Assert.Equal(0, sets.Value);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // Q2: the worker waits for the earlier item, which another store claims first. Its claim at that deadline takes
    // nothing, and the look after it finds the later item, which starts at its own due time.
    [Fact]
    public async Task An_item_that_another_store_claimed_first_keeps_no_later_item_from_starting_at_its_own_due_time()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await EnqueueCommittedAsync(store, queue, "invoice-earlier", TimeSpan.FromSeconds(10), cancellationToken);
        await EnqueueCommittedAsync(store, queue, "invoice-later", TimeSpan.FromSeconds(30), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var worker = ConformanceWorker.Start(client, queue, StartingHandler(started));
        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(10), cancellationToken);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim taken = Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-earlier", taken.Item.Key);
        clock.Advance(TimeSpan.FromSeconds(10));

        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
        Assert.False(started.Task.IsCompleted);
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(20), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal("invoice-later", (await started.Task.WaitAsync(cancellationToken)).Key);
    }

    // W7: an open transaction enqueues the key of the due item and keeps its row locked. The worker's claims skip the
    // row, and after a second look that returns zero it waits for its signal or its idle bound, with no timer that would
    // wake it sooner, so it sends no statement; the commit and its wake start the item, at the cost of its claim alone.
    [Fact]
    public async Task A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return release.Task;
        });
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);
        await work.EnqueueAsync(queue, key: "invoice-7", cancellationToken: cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            int waiting = statements.Value;

            Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));
            Assert.False(started.Task.IsCompleted);

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);

            Assert.Equal(enqueued.ItemId, (await started.Task.WaitAsync(cancellationToken)).Id);
            Assert.Equal(waiting + 1, statements.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // W7: the idle bound covers a rollback, which wakes nobody. The worker waits with no timer before its idle bound
    // and sends no statement until then; at the idle bound it looks, finds the item due and claims it.
    [Fact]
    public async Task A_due_item_locked_by_a_transaction_that_rolls_back_starts_at_the_idle_bound_and_costs_no_statement_before_it()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return release.Task;
        });
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            int waiting = statements.Value;

            Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));
            Assert.False(started.Task.IsCompleted);

            clock.Advance(options.IdleBound);

            Assert.Equal(enqueued.ItemId, (await started.Task.WaitAsync(cancellationToken)).Id);
            Assert.Equal(waiting + 2, statements.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Rule 3: the idle bound counts from the worker's last look, so the heartbeats of its other lane's long handler do
    // not move it. The item committed without a wake starts at the idle bound, which both clocks reach one heartbeat at
    // a time.
    [Fact]
    public async Task An_item_committed_without_a_wake_starts_at_the_idle_bound_while_another_lane_runs_a_long_handler()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-long", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var longStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unwoken = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            if (item.Key == "invoice-long")
            {
                longStarted.TrySetResult();

                return release.Task;
            }

            unwoken.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        var options = new WorkWorkerOptions { Lanes = 2 };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await longStarted.Task.WaitAsync(cancellationToken);
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            await _database.EnqueueCommittedAsync(store, queue, "invoice-unwoken", null, cancellationToken);

            for (int heartbeat = 1; heartbeat <= 5; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * heartbeat), cancellationToken);
                Assert.False(unwoken.Task.IsCompleted);
                clock.Advance(options.HeartbeatInterval);
            }

            // The heartbeat at 50 was handled once the one at 60, with the idle bound, is armed.
            await clock.WaitForTimersAsync(2, start + options.IdleBound, cancellationToken);
            Assert.False(unwoken.Task.IsCompleted);
            clock.Advance(options.HeartbeatInterval);

            Assert.Equal("invoice-unwoken", (await unwoken.Task.WaitAsync(cancellationToken)).Key);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Each handler waits until the case lets one end; the fourth starts only once one of the first three has ended.
    [Fact]
    public async Task With_three_lanes_at_most_three_handlers_run_at_once()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 4; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        using var ends = new SemaphoreSlim(0);
        var threeRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        int mostRunning = 0;
        int startedCount = 0;
        var handler = new DelegateHandler(async (_, token) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref mostRunning, now);

            if (now == 3)
            {
                threeRun.TrySetResult();
            }

            if (Interlocked.Increment(ref startedCount) == 4)
            {
                fourStarted.TrySetResult();
            }

            try
            {
                await ends.WaitAsync(token);
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }

            return WorkHandlerResult.Completed;
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler, new WorkWorkerOptions { Lanes = 3 });
        await threeRun.Task.WaitAsync(cancellationToken);

        ends.Release();
        await fourStarted.Task.WaitAsync(cancellationToken);
        ends.Release(3);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        }

        Assert.Equal(3, Volatile.Read(ref mostRunning));
    }

    // Rule 6: the handler runs for four heartbeat intervals, longer than the lease; the case moves both clocks by one
    // interval at a time, and each heartbeat renews the lease.
    [Fact]
    public async Task A_handler_that_outlives_the_lease_keeps_its_item_through_its_heartbeats()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
        {
            started.TrySetResult();

            return release.Task;
        });
        var options = new WorkWorkerOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            HeartbeatInterval = TimeSpan.FromSeconds(10),
        };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await started.Task.WaitAsync(cancellationToken);

        try
        {
            for (int heartbeat = 1; heartbeat <= 4; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * heartbeat), cancellationToken);
                await _database.MoveClockAsync(queue, options.HeartbeatInterval, cancellationToken);
                clock.Advance(options.HeartbeatInterval);
            }

            // The fourth heartbeat has renewed the lease once the fifth is armed: 40 seconds after the claim the item is
            // still held.
            await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * 5), cancellationToken);
            Assert.Empty((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
    }

    // Rule 5: once the lease ended by the database's clock another store claims the item, and the worker's next
    // heartbeat is refused. The handler ends when its token is cancelled.
    [Fact]
    public async Task A_handler_whose_item_another_worker_claimed_again_has_its_token_cancelled_and_its_completion_refused()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            HeartbeatInterval = TimeSpan.FromSeconds(10),
        };

        await using var worker = ConformanceWorker.Start(client, queue, UntilCancelledHandler(started), options);
        CancellationToken token = await started.Task.WaitAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);

        await _database.MoveClockAsync(queue, options.LeaseDuration + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim taken = Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(2, taken.Item.Attempt);
        Assert.False(token.IsCancellationRequested);
        clock.Advance(options.HeartbeatInterval);

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
        Assert.Equal(1, ended.Item.Attempt);

        // The refusal wrote nothing: the item is still held by the other claim.
        Assert.Same(taken, Assert.Single((await store.HeartbeatAsync([taken], ConformanceDatabase.Lease, cancellationToken)).Renewed));
    }

    // Rule 5: with a lane free, the worker waits for its signal while its first attempt runs. Once the lease ended by the
    // database's clock, a set of the queue's key, as a wake does, makes it claim for that lane, and it takes its own item
    // again as the next attempt; its next heartbeat renews that claim and refuses the first.
    [Fact]
    public async Task A_handler_whose_item_its_own_worker_claimed_again_on_another_lane_has_its_token_cancelled_and_its_completion_refused()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var firstStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        IWorkHandler first = UntilCancelledHandler(firstStarted);
        var handler = new DelegateHandler((item, token) =>
        {
            if (item.Attempt == 1)
            {
                return first.HandleAsync(item, token);
            }

            secondStarted.TrySetResult();

            return release.Task;
        });
        var options = new WorkWorkerOptions
        {
            Lanes = 2,
            LeaseDuration = TimeSpan.FromSeconds(30),
            HeartbeatInterval = TimeSpan.FromSeconds(10),
        };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            CancellationToken token = await firstStarted.Task.WaitAsync(cancellationToken);
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

            await _database.MoveClockAsync(queue, options.LeaseDuration + TimeSpan.FromSeconds(1), cancellationToken);
            await signals.SetAsync("moltaro.work." + queue.Name, cancellationToken);
            await secondStarted.Task.WaitAsync(cancellationToken);
            Assert.False(token.IsCancellationRequested);

            // With both lanes busy the worker waits for the heartbeat of both attempts, a heartbeat interval after their
            // claims; the time moves once that timer is armed.
            await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
            clock.Advance(options.HeartbeatInterval);

            WorkAttemptEndedEventArgs refused = await worker.NextAttemptEndedAsync(cancellationToken);
            Assert.True(token.IsCancellationRequested);
            Assert.Equal(WorkAttemptOutcomeEnum.Refused, refused.Outcome);
            Assert.Equal(1, refused.Item.Attempt);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        WorkAttemptEndedEventArgs completed = await worker.NextAttemptEndedAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, completed.Outcome);
        Assert.Equal(2, completed.Item.Attempt);
    }

    // The handler ignores its token and runs until the case lets it end. The timeout comes between two heartbeats; the
    // heartbeat after it sends nothing, and once the lease ended by the database's clock another store takes the item.
    [Fact]
    public async Task At_its_attempt_timeout_an_attempt_has_its_token_cancelled_and_its_lease_renewed_no_more()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, token) =>
        {
            started.TrySetResult(token);
            token.Register(() => timedOut.TrySetResult());

            return release.Task;
        });
        var options = new WorkWorkerOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            HeartbeatInterval = TimeSpan.FromSeconds(10),
            AttemptTimeout = TimeSpan.FromSeconds(25),
        };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            CancellationToken token = await started.Task.WaitAsync(cancellationToken);

            // Two heartbeats renew the lease before the timeout.
            await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(10), cancellationToken);
            clock.Advance(TimeSpan.FromSeconds(10));
            await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(20), cancellationToken);
            clock.Advance(TimeSpan.FromSeconds(10));
            await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(30), cancellationToken);
            Assert.False(token.IsCancellationRequested);

            clock.Advance(TimeSpan.FromSeconds(5));
            await timedOut.Task.WaitAsync(cancellationToken);
            int afterTimeout = statements.Value;

            clock.Advance(TimeSpan.FromSeconds(5));
            await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(40), cancellationToken);
            Assert.Equal(afterTimeout, statements.Value);

            await _database.MoveClockAsync(queue, options.LeaseDuration + TimeSpan.FromSeconds(1), cancellationToken);
            WorkClaim taken = Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.Equal(2, taken.Item.Attempt);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Refused, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
    }

    // W9: the handler ends only when the case lets it, after its token was cancelled.
    [Fact]
    public async Task A_stop_cancels_the_handlers_and_the_run_completes_after_they_ended()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, token) =>
        {
            started.TrySetResult();
            token.Register(() => cancelled.TrySetResult());
            await release.Task;

            return WorkHandlerResult.Completed;
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        await started.Task.WaitAsync(cancellationToken);

        Task stopping = worker.StopAsync();

        try
        {
            await cancelled.Task.WaitAsync(cancellationToken);
            Assert.False(stopping.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        await stopping.WaitAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
    }

    // The schema of the database is of a later version than the store's, as a later build of the library would leave it.
    [Fact]
    public async Task A_worker_on_a_database_of_another_schema_version_ends_its_run_with_InvalidOperationException()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        await using ConformanceDatabase other = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = other.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        await using (DbConnection connection = await other.OpenConnectionAsync(cancellationToken))
        {
            await using DbCommand later = connection.CreateCommand();
            later.CommandText = "UPDATE moltaro_work_schema SET version = version + 1";
            await later.ExecuteNonQueryAsync(cancellationToken);
        }

        await using SignalHost signals = LoopbackSignalHost.Create();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var worker = new WorkWorker(new WorkClient(store, signals), ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync(cancellationToken).WaitAsync(cancellationToken));
    }

    // W12: the check of the database is the worker's first statement, and it fails, then fails again once the failure
    // delay has passed.
    [Fact]
    public async Task A_worker_whose_database_cannot_be_reached_raises_Failed_and_goes_on_after_its_failure_delay()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateUnreachableStore(), signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        Assert.IsAssignableFrom<DbException>((await worker.NextFailureAsync(cancellationToken)).Exception);
        await clock.WaitForTimersAsync(1, start + options.FailureDelay, cancellationToken);
        clock.Advance(options.FailureDelay);
        Assert.IsAssignableFrom<DbException>((await worker.NextFailureAsync(cancellationToken)).Exception);
    }

    // The worker's first statement fails on the unreachable database, and the first subscriber of that raise throws.
    [Fact]
    public async Task Of_two_subscribers_to_Failed_the_second_is_called_when_the_first_throws_and_the_run_ends_with_the_first_ones_exception()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateUnreachableStore(), signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var worker = new WorkWorker(client, ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), handler);
        var thrown = new InvalidOperationException("The subscriber failed.");
        int secondCalls = 0;
        worker.Failed += (_, _) => throw thrown;
        worker.Failed += (_, _) => Interlocked.Increment(ref secondCalls);

        Task run = worker.RunAsync(cancellationToken);

        Assert.Same(thrown, await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(cancellationToken)));
        Assert.Equal(1, Volatile.Read(ref secondCalls));
    }

    // The worker waits for its signal when the case disposes the signal host, which ends that wait with
    // ObjectDisposedException.
    [Fact]
    public async Task A_wait_for_the_signal_that_fails_ends_the_run_with_its_exception()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();
        var worker = new WorkWorker(client, ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), handler, options);

        Task run = worker.RunAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        await signals.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => run.WaitAsync(cancellationToken));
    }

    // Each counter is measured, with the queue's tag, before the worker reports the event it counts, so the case sees it
    // once that report has come: one item completes, one asks for a retry and completes at its second attempt, and one
    // is given up, from four claims.
    [Fact]
    public async Task Each_counter_counts_its_event_with_the_queue_as_its_tag()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { RetryDelay = TimeSpan.FromMilliseconds(1) });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-completed", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-retried", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-dead", null, cancellationToken);
        using var measurements = new WorkMeasurements(queue);
        var handler = new DelegateHandler((item, _) => Task.FromResult(item.Key switch
        {
            "invoice-retried" when item.Attempt == 1 => WorkHandlerResult.Retry("The invoice is locked."),
            "invoice-dead" => WorkHandlerResult.GiveUp("The invoice is gone."),
            _ => WorkHandlerResult.Completed,
        }));
        var counters = new Dictionary<WorkAttemptOutcomeEnum, string>
        {
            [WorkAttemptOutcomeEnum.Completed] = "moltaro.work.completions",
            [WorkAttemptOutcomeEnum.Retried] = "moltaro.work.retries",
            [WorkAttemptOutcomeEnum.Dead] = "moltaro.work.dead",
        };
        var reported = new Dictionary<WorkAttemptOutcomeEnum, int>();

        await using var worker = ConformanceWorker.Start(store, queue, handler);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            WorkAttemptOutcomeEnum outcome = (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome;
            reported[outcome] = reported.GetValueOrDefault(outcome) + 1;

            Assert.Equal(reported[outcome], measurements.Sum(counters[outcome]));
        }

        Assert.Equal(2, reported[WorkAttemptOutcomeEnum.Completed]);
        Assert.Equal(1, reported[WorkAttemptOutcomeEnum.Retried]);
        Assert.Equal(1, reported[WorkAttemptOutcomeEnum.Dead]);
        Assert.Equal(4, measurements.Sum("moltaro.work.claims"));
    }

    // Rule 3: the item committed without a wake is found by the look at the idle bound and taken by the claim at once
    // after it, an idle claim; the item committed with a wake is taken by the claim at the signal, which is not.
    [Fact]
    public async Task Idle_claims_counts_the_items_of_a_claim_at_the_idle_bound_and_not_those_of_a_claim_at_a_signal()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-unwoken", null, cancellationToken);
        clock.Advance(options.IdleBound);

        Assert.Equal("invoice-unwoken", (await worker.NextAttemptEndedAsync(cancellationToken)).Item.Key);
        Assert.Equal(1, measurements.Sum("moltaro.work.idle_claims"));
        Assert.Equal(1, measurements.Sum("moltaro.work.claims"));

        await CommitAndWakeAsync(client, queue, "invoice-woken", null, cancellationToken);

        Assert.Equal("invoice-woken", (await worker.NextAttemptEndedAsync(cancellationToken)).Item.Key);
        Assert.Equal(1, measurements.Sum("moltaro.work.idle_claims"));
        Assert.Equal(2, measurements.Sum("moltaro.work.claims"));
    }

    // W16: the enqueue while the item is held marks it, so its completion makes it waiting at once; the look after the
    // attempt's end finds it claimable now, and the claim at once after that look takes it, which is no idle claim.
    [Fact]
    public async Task Idle_claims_does_not_count_the_items_of_a_claim_at_once_after_a_look_that_an_attempts_end_brought()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var firstRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
        {
            if (firstRuns.TrySetResult())
            {
                return release.Task;
            }

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        await firstRuns.Task.WaitAsync(cancellationToken);

        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);
        release.SetResult(WorkHandlerResult.Completed);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(2, measurements.Sum("moltaro.work.claims"));
        Assert.Equal(0, measurements.Sum("moltaro.work.idle_claims"));
    }

    // The first look finds one waiting item that is not due; the look at the idle bound finds it and another one that
    // has been due for half a minute by the database's clock. The handler keeps the claimed item, so that no look
    // follows until the case has read the gauges.
    [Fact]
    public async Task The_gauges_report_the_depth_and_the_oldest_due_age_at_each_look()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await EnqueueCommittedAsync(store, queue, "invoice-later", TimeSpan.FromHours(1), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return release.Task;
        });
        var options = new WorkWorkerOptions();
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            Assert.Equal(1, measurements.Count("moltaro.work.depth"));
            Assert.Equal(1, measurements.Last("moltaro.work.depth"));
            Assert.Equal(1, measurements.Count("moltaro.work.oldest_due_age"));
            Assert.Equal(0, measurements.Last("moltaro.work.oldest_due_age"));

            await _database.EnqueueCommittedAsync(store, queue, "invoice-due", null, cancellationToken);
            await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
            clock.Advance(options.IdleBound);

            Assert.Equal("invoice-due", (await started.Task.WaitAsync(cancellationToken)).Key);
            Assert.Equal(2, measurements.Count("moltaro.work.depth"));
            Assert.Equal(2, measurements.Last("moltaro.work.depth"));
            Assert.Equal(2, measurements.Count("moltaro.work.oldest_due_age"));
            Assert.InRange(measurements.Last("moltaro.work.oldest_due_age")!.Value, 30, 40);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Q3: a burst of items committed in one transaction and woken once, from a worker that waits idle to one that waits
    // idle again, once on one worker of one lane and once on two that share the burst. The clock moves a second before
    // the burst, so that the idle wait after it is told apart from the one before.
    [Fact]
    public async Task The_statements_per_item_of_one_worker_of_one_lane_and_of_two_workers_that_share_a_burst_are_written_to_the_output()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        const int burst = 10;
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;

        double alone = await CountStatementsPerItemAsync(workers: 1, burst, cancellationToken);
        double shared = await CountStatementsPerItemAsync(workers: 2, burst, cancellationToken);

        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"Statements per item of a burst of {burst}: one worker of one lane {alone}, two workers of one lane {shared}."));
    }

    // The statements that the workers of a burst sent per item, from the idle wait before it to the idle wait after it.
    private async Task<double> CountStatementsPerItemAsync(int workers, int burst, CancellationToken cancellationToken)
    {
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var options = new WorkWorkerOptions();
        var allHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;
        var handler = new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref handled) == burst)
            {
                allHandled.TrySetResult();
            }

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        var running = new List<ConformanceWorker>();

        try
        {
            for (int worker = 0; worker < workers; worker++)
            {
                running.Add(ConformanceWorker.Start(new WorkClient(_database.CreateStore(statements), signals, clock), queue, handler, options));
            }

            await clock.WaitForTimersAsync(workers, start + options.IdleBound, cancellationToken);
            int before = statements.Value;
            clock.Advance(TimeSpan.FromSeconds(1));

            var client = new WorkClient(_database.CreateStore(), signals, clock);

            await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
            {
                await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
                WorkTransaction work = client.Join(transaction);

                for (int invoice = 1; invoice <= burst; invoice++)
                {
                    await work.EnqueueAsync(queue, key: $"invoice-{invoice}", cancellationToken: cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                await work.WakeAsync(cancellationToken);
            }

            await allHandled.Task.WaitAsync(cancellationToken);
            await clock.WaitForTimersAsync(workers, start + TimeSpan.FromSeconds(1) + options.IdleBound, cancellationToken);

            return (double)(statements.Value - before) / burst;
        }
        finally
        {
            foreach (ConformanceWorker worker in running)
            {
                await worker.DisposeAsync();
            }
        }
    }

    // A handler that reports the item of its first attempt and completes it.
    private static DelegateHandler StartingHandler(TaskCompletionSource<WorkItem> started)
    {
        return new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });
    }

    // A handler that reports the token of its attempt, waits until it is cancelled and then completes, as a handler does
    // that stops its work when asked to.
    private static DelegateHandler UntilCancelledHandler(TaskCompletionSource<CancellationToken> started)
    {
        return new DelegateHandler(async (_, token) =>
        {
            started.TrySetResult(token);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
            }

            return WorkHandlerResult.Completed;
        });
    }

    private static CancellationTokenSource StartDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }

    private static void InterlockedMax(ref int location, int value)
    {
        int current = Volatile.Read(ref location);

        while (value > current)
        {
            int seen = Interlocked.CompareExchange(ref location, value, current);

            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    // Enqueues an item with a delay in a transaction of its own and commits it, without a wake.
    private async Task EnqueueCommittedAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await store.EnqueueAsync(transaction, queue, key, null, null, delay, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // Enqueues an item through the client in a transaction of its own, commits it and wakes the workers, as an
    // application does.
    private async Task<WorkEnqueueResult> CommitAndWakeAsync(
        WorkClient client,
        WorkQueue queue,
        string key,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);

        WorkEnqueueResult enqueued = await work.EnqueueAsync(queue, key: key, delay: delay, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        return enqueued;
    }
}
