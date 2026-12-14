using System.Collections.Concurrent;
using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The worker on a real database (rules 2, 3 and 6 of concept section 3, the remarks of WorkWorker.RunAsync and of its
// event Failed, and those of the constructor of WorkClient): a commit and its wake start the handler, and so does a
// wake without an enqueue, a due time starts it on the database's clock, an idle worker sends no statement before its
// idle bound and none for a locked due item, workers hand the signal on, also at a due time that only a busy worker's
// claim found and at the stop of a worker that knows one, its lanes bound the handlers that run at once,
// heartbeats keep a lease until the attempt's timeout, a handler whose item was claimed again is cancelled and refused,
// a stop waits for the handlers, and the run ends only by the refusal of its database, a subscriber that threw or a
// failed wait for its signal. It measures each claim, each reported outcome and each look through WorkMetrics.
//
// A case of waiting gives the signal host and the client one FakeClock, as the constructor of WorkClient requires, and
// moves it, and the database's clock, only once the worker has armed the timer of its wait. A worker's own deadlines
// are the now of that clock plus a duration, so a case finds them at an instant it knows.
public abstract class WorkerConformance
{
    private readonly ConformanceDatabase _database;

    protected WorkerConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // Positive control: an explicit begin and commit must be visible to the request counter.
    [Fact]
    public async Task The_request_counter_includes_separate_transaction_commands()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        DbTransaction transaction = await store.BeginTransactionAsync(token);
        await using DbConnection connection = transaction.Connection!;
        await using (transaction)
        {
            await transaction.CommitAsync(token);
        }

        Assert.Equal(_database.TransactionRequests, statements.Requests - statements.Value);
    }

    [Fact]
    public async Task A_spare_lane_at_startup_samples_expiry_once_even_when_an_attempt_runs()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "invoice", null, token);
        var statements = new StatementCount();
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var options = new WorkWorkerOptions { Lanes = 2 };
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
        await clock.WaitForTimersAsync(1, clock.GetUtcNow() + options.IdleBound, token);
        // Database check, claim, initial retention snapshot, outcome.
        Assert.Equal(4, statements.Requests);
    }

    // Wait for the worker to return to its idle wait after a short claim. Counting only up to
    // AttemptEnded would miss a redundant look after the outcome.
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task An_isolated_item_or_batch_costs_only_its_claim_and_outcomes(int count)
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var options = new WorkWorkerOptions { Lanes = 2, BatchSize = count };
        DateTimeOffset idle = clock.GetUtcNow() + options.IdleBound;
        var single = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var batch = new DelegateBatchHandler((items, _) =>
            Task.FromResult<IReadOnlyList<WorkHandlerResult>>([.. items.Select(_ => WorkHandlerResult.Completed)]));
        await using ConformanceWorker worker = count == 1
            ? ConformanceWorker.Start(client, queue, single, options)
            : ConformanceWorker.Start(client, queue, batch, options);
        await clock.WaitForTimersAsync(1, idle, token);
        int before = statements.Requests;

        IWorkStore producer = _database.CreateStore();

        for (int index = 0; index < count; index++)
        {
            await _database.EnqueueCommittedAsync(producer, queue, $"invoice-{index}", null, token);
        }

        await client.WakeAsync(queue, token);

        for (int index = 0; index < count; index++)
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
        }

        await clock.WaitForTimersAsync(1, idle, token);
        Assert.Equal(2, statements.Requests - before);
    }

    [Fact]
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
        Assert.Empty((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // The worker's lease is long and its heartbeats rare, so that only the case's move of the database's clock ends the
    // lease while the handler runs.
    [Fact]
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

        WorkEnqueueResult enqueued = await _database.CommitAndWakeAsync(client, queue, "invoice-7", cancellationToken);

        WorkItem item = await started.Task.WaitAsync(cancellationToken);
        Assert.Equal(enqueued.ItemId, item.Id);
        Assert.Equal(start, clock.GetUtcNow());
    }

    [Fact]
    public async Task A_delayed_commit_costs_no_early_claim_and_wakes_another_client_before_its_idle_bound()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        var statements = new StatementCount();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var producer = new WorkClient(_database.CreateStore(), signals, clock);
        var consumer = new WorkClient(_database.CreateStore(statements), signals, clock);
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        await using var worker = ConformanceWorker.Start(consumer, queue, handler, options);
        DateTimeOffset idle = clock.GetUtcNow() + options.IdleBound;
        await clock.WaitForTimersAsync(1, idle, token);
        int before = statements.Requests;
        long wakes = sets.Value;
        TimeSpan delay = TimeSpan.FromMinutes(5);

        await CommitAndWakeAsync(producer, queue, [("invoice", delay * 2)], token);
        await CommitAndWakeAsync(producer, queue, [("invoice", delay)], token);
        await CommitAndWakeAsync(producer, queue, [("invoice", delay * 3)], token);
        Assert.Equal(wakes, sets.Value);
        Assert.Equal(before, statements.Requests);

        await _database.MoveClockAsync(queue, delay, token);
        clock.Advance(delay);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
        await clock.WaitForTimersAsync(1, idle, token);
        Assert.Equal(before + 2, statements.Requests);
        clock.Advance(delay * 2);
        Assert.Equal(wakes + 1, sets.Value);
    }

    // A worker could have skipped the row locked by this enqueue. The original due time can
    // be earlier than the requested delay, even for an active key that rejects the new payload.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing, false)]
    [InlineData(WorkShapeEnum.Coalescing, true)]
    [InlineData(WorkShapeEnum.Log, false)]
    [InlineData(WorkShapeEnum.Run, true)]
    public async Task A_delayed_enqueue_that_unlocks_due_work_signals_at_commit(WorkShapeEnum shape, bool batch)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "invoice", null, token);
        await using SignalHost signals = LoopbackSignalHost.Create();
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals);
        await using DbConnection connection = await _database.OpenConnectionAsync(token);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(token);
        WorkTransaction work = client.Join(transaction);
        string? payload = shape == WorkShapeEnum.Coalescing ? null : "{}";
        TimeSpan delay = TimeSpan.FromMinutes(30);

        WorkEnqueueResult result = batch
            ? Assert.Single(await work.EnqueueAsync([new(queue, Key: "invoice", Payload: payload, Delay: delay)], token))
            : await work.EnqueueAsync(queue, key: "invoice", payload: payload, delay: delay, cancellationToken: token);
        Assert.Equal(first.ItemId, result.ItemId);
        await transaction.CommitAsync(token);
        await work.WakeAsync(token);

        Assert.Equal(1, sets.Value);
    }

    [Fact]
    public async Task An_idle_check_learns_a_delayed_commit_and_retires_the_local_signal()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var options = new WorkWorkerOptions();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, token);
        long before = sets.Value;
        TimeSpan delay = TimeSpan.FromMinutes(30);

        await CommitAndWakeAsync(client, queue, [("invoice", delay)], token);
        Assert.Equal(before, sets.Value);
        await _database.MoveClockAsync(queue, options.IdleBound, token);
        clock.Advance(options.IdleBound);
        await clock.WaitForTimersAsync(1, start + options.IdleBound * 2, token);

        await _database.MoveClockAsync(queue, delay - options.IdleBound, token);
        clock.Advance(delay - options.IdleBound);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
        Assert.Equal(before, sets.Value);
    }

    [Fact]
    public async Task A_repeated_log_key_in_a_batch_does_not_schedule_a_wake_for_the_dropped_request()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        await using DbConnection connection = await _database.OpenConnectionAsync(token);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(token);
        WorkTransaction work = client.Join(transaction);

        IReadOnlyList<WorkEnqueueResult> results = await work.EnqueueAsync(
            [
                new(queue, Key: "invoice", Payload: "first", Delay: TimeSpan.FromMinutes(30)),
                new(queue, Key: "invoice", Payload: "second", Delay: TimeSpan.FromMinutes(1)),
            ], token);
        Assert.Equal(WorkEnqueueStatusEnum.KeyActive, results[1].Status);
        await transaction.CommitAsync(token);
        await work.WakeAsync(token);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, sets.Value);
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(1, sets.Value);
    }

    // Rule 2, a wake without an enqueue: the item is committed through a client whose signals are not connected, so
    // its wake reaches nobody and the idle worker would find the item only at its idle bound of an hour. Another
    // client over the worker's signals wakes the queue.
    [Fact]
    public async Task An_item_whose_wake_reached_nobody_starts_after_another_clients_wake_of_its_queue_without_moving_a_clock()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };

        await using var worker = ConformanceWorker.Start(client, queue, StartingHandler(started), options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

        await using SignalClient unconnected = UnstartedSignalClient.Create();
        var committer = new WorkClient(_database.CreateStore(), unconnected);
        WorkEnqueueResult enqueued = await _database.CommitAndWakeAsync(committer, queue, "invoice-7", cancellationToken);

        var waker = new WorkClient(_database.CreateStore(), signals, clock);
        SignalSetResult woken = await waker.WakeAsync(queue, cancellationToken);

        Assert.Equal(SignalSetStatusEnum.Applied, woken.Status);
        Assert.Equal(1, woken.Groups);
        WorkItem item = await started.Task.WaitAsync(cancellationToken);
        Assert.Equal(enqueued.ItemId, item.Id);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // The database says how long the item has left, and the worker waits that long by its client's clock.
    [Fact]
    public async Task An_item_due_in_30_seconds_starts_once_the_clocks_of_the_database_and_the_worker_moved()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        DateTime beforeEnqueue = await _database.ReadNowAsync(cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, TimeSpan.FromSeconds(30), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var worker = ConformanceWorker.Start(client, queue, StartingHandler(started));
        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
        TimeSpan elapsed = await _database.ReadNowAsync(cancellationToken) - beforeEnqueue;
        Assert.False(started.Task.IsCompleted);

        // The deadline is the 30 seconds that the database counted, less the moments between the enqueue and the look,
        // rounded up to a millisecond. Both fall between the database's two times read around them, so no timer is armed
        // before the 30 seconds less that span.
        Assert.False(clock.IsTimerDueBy(start + TimeSpan.FromSeconds(30) - elapsed - TimeSpan.FromMilliseconds(1)));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal("invoice-7", (await started.Task.WaitAsync(cancellationToken)).Key);
    }

    // Rule 3: the worker waits for its signal or its idle bound and arms no timer that would wake it sooner; at the idle
    // bound it looks once and waits again.
    [Fact]
    public async Task An_idle_worker_sends_no_statement_before_its_idle_bound_and_one_then()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // One wake reaches one of the two waiting workers. The first two handlers wait until both run, which each
    // worker, with its one lane, reaches only if the worker that took the first item handed the signal on to the other.
    [Fact]
    public async Task Two_workers_of_one_lane_each_share_a_commit_of_three_items_without_waiting_for_an_idle_bound()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // The worker knows the due time of the second item from its look, and its one lane is busy with the first when
    // that time comes. The second member stands for another worker that has not looked since the item was enqueued: it
    // is woken only when the busy worker sets the queue's key, once for that time.
    [Fact]
    public async Task A_due_time_reached_while_the_lanes_of_a_worker_are_busy_wakes_another_member_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, TimeSpan.FromSeconds(30), cancellationToken);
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
            await _database.CommitAndWakeAsync(client, queue, "invoice-now", cancellationToken);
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
            await sets.WaitForAsync(wakes + 1, cancellationToken);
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

    // The worker alone is woken for the two items, so only it knows their due times: its look finds invoice-a's, and
    // its claim at that time, which fills its one lane, finds invoice-b's. The member stands for another worker that
    // has not looked since the items were committed: it is woken only when the busy worker sets the queue's key, once,
    // at invoice-b's due time. From its claim to that hand-on the worker sends no statement but its heartbeats.
    [Fact]
    public async Task A_later_due_time_that_a_claim_filling_the_lanes_leaves_is_handed_on_at_that_time_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        TimeSpan beat = options.HeartbeatInterval;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var claimed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
        {
            claimed.TrySetResult(statements.Value);

            return release.Task;
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            // Explicitly wake this worker so it knows the first deadline before the other member joins.
            IWorkStore producer = _database.CreateStore();
            await _database.EnqueueCommittedAsync(producer, queue, "invoice-a", null, beat * 2, cancellationToken);
            await _database.EnqueueCommittedAsync(producer, queue, "invoice-b", null, beat * 4, cancellationToken);
            await client.WakeAsync(queue, cancellationToken);
            await clock.WaitForTimerAsync(start + (beat * 2), cancellationToken);

            using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
            Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
            Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
            long wakes = sets.Value;

            // Both clocks move one heartbeat at a time: the free lane waits for invoice-a's due time.
            for (int heartbeat = 1; heartbeat <= 2; heartbeat++)
            {
                await clock.WaitForTimerAsync(start + (beat * 2), cancellationToken);
                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            int atClaim = await claimed.Task.WaitAsync(cancellationToken);

            // The heartbeats of invoice-a before invoice-b's due time hand nothing on.
            for (int heartbeat = 3; heartbeat <= 4; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (beat * heartbeat), cancellationToken);
                Assert.False(woken.IsCompleted);
                Assert.Equal(wakes, sets.Value);

                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
            await sets.WaitForAsync(wakes + 1, cancellationToken);
            Assert.Equal(wakes + 1, sets.Value);

            // The timer of the next heartbeat is armed once the heartbeat at the hand-on was sent: the claim and two
            // heartbeats are all the worker sent. Once for that time: that next heartbeat sets the key no more.
            await clock.WaitForTimersAsync(1, start + (beat * 5), cancellationToken);
            Assert.Equal(atClaim + 2, statements.Value);
            clock.Advance(beat);
            await clock.WaitForTimersAsync(1, start + (beat * 6), cancellationToken);

            Assert.Equal(wakes + 1, sets.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The three items are committed through a client whose signals reach no host, so no worker is woken for them, and
    // worker 2 is idle. Worker 1 starts and takes invoice-busy, whose handler holds its one lane; its claim finds
    // invoice-a's due time, which it hands on at that time. Worker 2, woken, takes invoice-a, whose handler holds its
    // one lane, and its claim finds invoice-b's due time. The member stands for a third worker: it is woken at that
    // time, once, by worker 2, as worker 1 knows no due time after its hand-on.
    [Fact]
    public async Task A_worker_that_a_hand_on_woke_and_whose_claim_fills_its_lanes_hands_on_the_next_due_time()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        TimeSpan beat = options.HeartbeatInterval;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var busyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoiceAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            if (item.Key == "invoice-busy")
            {
                busyStarted.TrySetResult();
            }
            else
            {
                invoiceAStarted.TrySetResult();
            }

            return release.Task;
        });

        await using var second = ConformanceWorker.Start(new WorkClient(_database.CreateStore(), signals, clock), queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

        await using SignalClient unconnected = UnstartedSignalClient.Create();
        await CommitAndWakeAsync(
            new WorkClient(_database.CreateStore(), unconnected),
            queue,
            [("invoice-busy", null), ("invoice-a", beat * 2), ("invoice-b", beat * 4)],
            cancellationToken);

        await using var first = ConformanceWorker.Start(new WorkClient(_database.CreateStore(), signals, clock), queue, handler, options);

        try
        {
            await busyStarted.Task.WaitAsync(cancellationToken);

            // Both clocks move one heartbeat at a time, at the heartbeats of worker 1.
            for (int heartbeat = 1; heartbeat <= 2; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (beat * heartbeat), cancellationToken);
                Assert.False(invoiceAStarted.Task.IsCompleted);

                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            await invoiceAStarted.Task.WaitAsync(cancellationToken);

            // The hand-on of worker 1 is counted after the wake.
            await sets.WaitForAsync(1, cancellationToken);
            using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
            Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
            Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
            long wakes = sets.Value;

            // The heartbeats of both workers before invoice-b's due time hand nothing on.
            for (int heartbeat = 3; heartbeat <= 4; heartbeat++)
            {
                await clock.WaitForTimersAsync(2, start + (beat * heartbeat), cancellationToken);
                Assert.False(woken.IsCompleted);
                Assert.Equal(wakes, sets.Value);

                await _database.MoveClockAsync(queue, beat, cancellationToken);
                clock.Advance(beat);
            }

            Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
            await sets.WaitForAsync(wakes + 1, cancellationToken);
            Assert.Equal(wakes + 1, sets.Value);

            // Once for that time: the next heartbeats of the two workers set the key no more.
            await clock.WaitForTimersAsync(2, start + (beat * 5), cancellationToken);
            clock.Advance(beat);
            await clock.WaitForTimersAsync(2, start + (beat * 6), cancellationToken);

            Assert.Equal(wakes + 1, sets.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The worker alone is woken for invoice-later, so only it knows its due time, and it is stopped before that time
    // with no attempt ended: it hands the time on, and the member, which stands for another worker that has not looked
    // since the commit, is woken once. A worker of another queue, which is empty, knows no due time and sets nothing at
    // its stop.
    [Fact]
    public async Task A_worker_that_stops_before_a_due_time_that_only_it_knows_hands_that_time_on_and_one_that_knows_none_sets_nothing()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue empty = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        // The stopping worker must have read the deadline, independently of a producer's delayed wake.
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "invoice-later", null, options.HeartbeatInterval * 2, cancellationToken);
        await client.WakeAsync(queue, cancellationToken);
        await clock.WaitForTimerAsync(start + (options.HeartbeatInterval * 2), cancellationToken);

        using ISignalSubscription other = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await other.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> woken = other.WaitAsync(null, cancellationToken).AsTask();
        long wakes = sets.Value;

        await worker.StopAsync().WaitAsync(cancellationToken);

        Assert.Equal(SignalWaitResultEnum.Signaled, await woken.WaitAsync(cancellationToken));
        Assert.Equal(wakes + 1, sets.Value);

        await using var idle = ConformanceWorker.Start(client, empty, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        long beforeStop = sets.Value;

        await idle.StopAsync().WaitAsync(cancellationToken);

        Assert.Equal(beforeStop, sets.Value);
    }

    // The enqueue while the item is held commits without a wake, so the outcome command itself finds the item waiting again.
    [Fact]
    public async Task A_completion_that_applies_a_mark_starts_the_item_again_without_a_signal()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // The worker waits for the earlier item, which another store claims first. Its claim at that deadline takes
    // nothing and returns the deadline of the later item, which starts at its own due time.
    [Fact]
    public async Task An_item_that_another_store_claimed_first_keeps_no_later_item_from_starting_at_its_own_due_time()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-earlier", null, TimeSpan.FromSeconds(10), cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, TimeSpan.FromSeconds(30), cancellationToken);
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

    // An open transaction enqueues the key of the due item and keeps its row locked. The worker's claims skip the
    // row, and the worker waits for its signal or its idle bound, with no timer that would
    // wake it sooner, so it sends no statement; the commit and its wake start the item, at the cost of its claim alone.
    [Fact]
    public async Task A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // The idle bound covers a rollback, which wakes nobody. The worker waits with no timer before its idle bound
    // and sends no statement until then; at the idle bound it looks, finds the item due and claims it.
    [Fact]
    public async Task A_due_item_locked_by_a_transaction_that_rolls_back_starts_at_the_idle_bound_and_costs_no_statement_before_it()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // The handler ends only when the case lets it, after its token was cancelled.
    [Fact]
    public async Task A_stop_cancels_the_handlers_and_the_run_completes_after_they_ended()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // The check of the database is the worker's first statement, and it fails, then fails again once the failure
    // delay has passed.
    [Fact]
    public async Task A_worker_whose_database_cannot_be_reached_raises_Failed_and_goes_on_after_its_failure_delay()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

    // Each counter is measured, with the queue's tag, before the worker reports the event it counts: one item completes,
    // one asks for a retry and completes at its second attempt, and one is given up, from four claims. The worker goes on
    // to the next item while the case reads, so at a report a counter holds at least the reports of its outcome so far,
    // and exactly them once the last attempt has ended and no item is left.
    [Fact]
    public async Task Each_counter_counts_its_event_with_the_queue_as_its_tag()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

            double measured = measurements.Sum(counters[outcome]);
            Assert.True(
                measured >= reported[outcome],
                $"The counter {counters[outcome]} holds {measured}, fewer than the {reported[outcome]} reports of its outcome.");
        }

        Assert.Equal(2, reported[WorkAttemptOutcomeEnum.Completed]);
        Assert.Equal(1, reported[WorkAttemptOutcomeEnum.Retried]);
        Assert.Equal(1, reported[WorkAttemptOutcomeEnum.Dead]);

        foreach ((WorkAttemptOutcomeEnum outcome, string counter) in counters)
        {
            Assert.Equal(reported[outcome], measurements.Sum(counter));
        }

        Assert.Equal(4, measurements.Sum("moltaro.work.claims"));
    }

    // Rule 3: the item committed without a wake is found by the look at the idle bound and taken by the claim at once
    // after it, an idle claim; the item committed with a wake is taken by the claim at the signal, which is not.
    [Fact]
    public async Task Idle_claims_counts_the_items_of_a_claim_at_the_idle_bound_and_not_those_of_a_claim_at_a_signal()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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

        await _database.CommitAndWakeAsync(client, queue, "invoice-woken", cancellationToken);

        Assert.Equal("invoice-woken", (await worker.NextAttemptEndedAsync(cancellationToken)).Item.Key);
        Assert.Equal(1, measurements.Sum("moltaro.work.idle_claims"));
        Assert.Equal(2, measurements.Sum("moltaro.work.claims"));
    }

    // The enqueue while the item is held marks it, so its completion makes it waiting at once; the look after the
    // attempt's end finds it claimable now, and the claim at once after that look takes it, which is no idle claim.
    [Fact]
    public async Task Idle_claims_does_not_count_the_items_of_a_claim_at_once_after_a_look_that_an_attempts_end_brought()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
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
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, TimeSpan.FromHours(1), cancellationToken);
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

    // The item died, and was reported, before the worker started: the first look counts it. Its requeue, which wakes no
    // worker, makes it the waiting item that the look at the idle bound finds, and that look counts no dead item. The
    // handler keeps the claimed item, so that no look follows until the case has read the gauge.
    [Fact]
    public async Task The_gauge_of_dead_items_reports_the_dead_items_of_the_queue_at_each_look()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.CompleteReportsAsync(queue, cancellationToken);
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
            Assert.Equal(1, measurements.Count("moltaro.work.dead_items"));
            Assert.Equal(1, measurements.Last("moltaro.work.dead_items"));

            Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));
            clock.Advance(options.IdleBound);

            Assert.Equal("invoice-7", (await started.Task.WaitAsync(cancellationToken)).Key);
            Assert.Equal(2, measurements.Count("moltaro.work.dead_items"));
            Assert.Equal(0, measurements.Last("moltaro.work.dead_items"));
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Enqueues the items through client in one transaction of its own, each due after its delay, commits it and wakes
    // the workers, as an application does.
    private async Task CommitAndWakeAsync(
        WorkClient client,
        WorkQueue queue,
        IReadOnlyList<(string Key, TimeSpan? Delay)> items,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);

        foreach ((string key, TimeSpan? delay) in items)
        {
            await work.EnqueueAsync(queue, key: key, delay: delay, cancellationToken: cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);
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
}
