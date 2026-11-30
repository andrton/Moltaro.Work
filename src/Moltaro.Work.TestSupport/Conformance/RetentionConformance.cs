using System.Data.Common;
using System.Globalization;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// Retention (rule 11 of concept section 3, W7, W16, Q10): expired items are deleted in bounded batches, oldest first, a
// finished run after the finished retention and a dead item after the dead one, by the database's clock, and never an
// item that is not finished or dead; a delete skips an item that a transaction locks, and the next expiry says when the
// next one is due. A worker deletes at that expiry without a signal, with a lane free or none, and at most an idle bound
// late while its claims keep its lanes full; a delete behind a lock costs one delete and one look per idle bound; the
// batches keep neither a due item nor a heartbeat waiting; and a busy worker hands on an item that falls due during its
// pass, so that an idle member starts it at once.
public abstract class RetentionConformance
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    // The retention of the cases of a worker: within its idle bound, so that the expiry is the deadline of its wait.
    private static readonly TimeSpan ShortRetention = TimeSpan.FromSeconds(30);

    // The longest a case waits for what a right worker or store does at once, so that a wrong one fails the case instead
    // of holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly ConformanceDatabase _database;

    protected RetentionConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_delete_removes_expired_items_in_batches_of_at_most_its_count()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        foreach (WorkClaim claim in (await store.ClaimAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken)).Claims)
        {
            Assert.True(await store.GiveUpAsync(claim, "The invoice is gone.", cancellationToken));
        }

        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 2, cancellationToken));

        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);

        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
    }

    // Two finished runs and one dead run, under a finished retention shorter than the dead one: a delete that applied one
    // retention to both states, or swapped them, would count otherwise.
    [Fact]
    public async Task A_finished_run_and_a_dead_item_are_each_deleted_after_the_retention_of_its_state()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention * 2 };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, options);
        IWorkStore store = _database.CreateStore();

        for (int import = 1; import <= 3; import++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"import-{import}", null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(3, claims.Count);
        Assert.True(await store.CompleteAsync(claims[0], cancellationToken));
        Assert.True(await store.CompleteAsync(claims[1], cancellationToken));
        Assert.True(await store.GiveUpAsync(claims[2], "The file is gone.", cancellationToken));

        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 10, cancellationToken));

        await _database.MoveClockAsync(queue, Retention, cancellationToken);
        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
    }

    // Rule 12: a second before its retention ends by the database's clock an item is kept, and a second after it is
    // deleted, a finished run and a dead one alike.
    [Fact]
    public async Task A_dead_item_and_a_finished_run_are_deleted_after_their_retention_by_the_database_clock_and_not_before()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, options);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "import-finished", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "import-dead", null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken)).Claims;
        WorkClaim finished = claims.Single(claim => claim.Item.Key == "import-finished");
        WorkClaim dead = claims.Single(claim => claim.Item.Key == "import-dead");
        Assert.True(await store.CompleteAsync(finished, cancellationToken));
        Assert.True(await store.GiveUpAsync(dead, "The file is gone.", cancellationToken));

        await _database.MoveClockAsync(queue, Retention - TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 10, cancellationToken));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(2), cancellationToken);
        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
        Assert.Null(await ReadStateAsync(finished.Item.Id, cancellationToken));
        Assert.Null(await ReadStateAsync(dead.Item.Id, cancellationToken));
    }

    // Four runs end ten minutes apart, dead and finished in turn, under one retention: a delete of two takes the oldest
    // two, a dead and a finished one, which a delete that took one state before the other would not.
    [Fact]
    public async Task A_delete_removes_the_oldest_expired_items_first_whichever_their_state()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, options);
        IWorkStore store = _database.CreateStore();
        string[] keys = ["import-dead-oldest", "import-finished-older", "import-dead-newer", "import-finished-newest"];

        foreach (string key in keys)
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, keys.Length, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(keys.Length, claims.Count);
        var ids = new Dictionary<string, long>();

        foreach (string key in keys)
        {
            WorkClaim claim = claims.Single(claim => claim.Item.Key == key);
            ids[key] = claim.Item.Id;

            Assert.True(key.Contains("dead", StringComparison.Ordinal)
                ? await store.GiveUpAsync(claim, "The file is gone.", cancellationToken)
                : await store.CompleteAsync(claim, cancellationToken));

            await _database.MoveClockAsync(queue, TimeSpan.FromMinutes(10), cancellationToken);
        }

        await _database.MoveClockAsync(queue, Retention, cancellationToken);

        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
        Assert.Null(await ReadStateAsync(ids["import-dead-oldest"], cancellationToken));
        Assert.Null(await ReadStateAsync(ids["import-finished-older"], cancellationToken));
        Assert.Equal(4, await ReadStateAsync(ids["import-dead-newer"], cancellationToken));
        Assert.Equal(3, await ReadStateAsync(ids["import-finished-newest"], cancellationToken));
    }

    // W6: the next expiry is a duration from the database's now. The dead run ends half an hour before the finished one,
    // under a dead retention twice the finished one: the finished run expires first, an hour from now, which a next
    // expiry that applied one retention to both states, or swapped them, would put elsewhere.
    [Fact]
    public async Task The_next_expiry_is_the_end_of_the_retention_of_the_earliest_finished_run_or_dead_item_by_its_state()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention * 2 };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, options);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "import-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "import-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(2, claims.Count);
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired);

        Assert.True(await store.GiveUpAsync(claims[0], "The file is gone.", cancellationToken));
        await _database.MoveClockAsync(queue, Retention / 2, cancellationToken);
        Assert.True(await store.CompleteAsync(claims[1], cancellationToken));

        TimeSpan? untilExpired = (await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired;
        Assert.InRange(untilExpired!.Value, Retention - TimeSpan.FromMinutes(1), Retention);

        await _database.MoveClockAsync(queue, Retention, cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired);
    }

    [Fact]
    public async Task A_delete_never_removes_an_item_that_waits_or_is_held()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, Retention * 2, cancellationToken);

        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 10, cancellationToken));

        // Both are still there: the waiting one, and the held one, whose lease has ended.
        Assert.Equal(2, (await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims.Count);
    }

    // W8: the enqueue of the key, in a transaction still open, has added an active run, and the requeue of the expired
    // dead run waits for that transaction while it holds the dead run's row. The delete neither waits for the requeue
    // nor deletes the row; once the transaction ended, the dead run is requeued, or stays dead and is deleted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_neither_waits_for_nor_removes_a_dead_item_that_a_requeue_holds_locked(bool commit)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, new WorkQueueOptions { DeadRetention = Retention });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "import-7", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        Task<WorkRequeueStatusEnum> requeue;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "import-7", null, "{}", null, cancellationToken);

            requeue = store.RequeueAsync(queue, dead.ItemId, cancellationToken);
            await WaitUntilBlockedAsync(connection, cancellationToken);

            Assert.Equal(0, await store.DeleteExpiredAsync(queue, 10, cancellationToken).WaitAsync(Deadline, cancellationToken));
            Assert.False(requeue.IsCompleted);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        Assert.Equal(commit ? WorkRequeueStatusEnum.KeyActive : WorkRequeueStatusEnum.Requeued, await requeue);
        Assert.Equal(commit ? 1 : 0, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
        Assert.Equal(commit ? null : 1, await ReadStateAsync(dead.ItemId, cancellationToken));
    }

    // PQ1: the enqueue of the expired dead item's key, in a transaction still open, revives it and keeps its row locked.
    // The delete neither waits for that transaction nor deletes the row; once it ended, the item waits again, or stays
    // dead and is deleted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_neither_waits_for_nor_removes_a_dead_item_that_a_reviving_enqueue_holds_locked(bool commit)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkEnqueueResult revived = await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);
            Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, dead.ItemId), revived);

            Assert.Equal(0, await store.DeleteExpiredAsync(queue, 10, cancellationToken).WaitAsync(Deadline, cancellationToken));
            Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        Assert.Equal(commit ? 0 : 1, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
        Assert.Equal(commit ? 1 : null, await ReadStateAsync(dead.ItemId, cancellationToken));
    }

    // Rule 11: the worker learns the expiry from its look and waits for it on its own clock; nothing sets the queue's
    // key.
    [Fact]
    public async Task A_worker_deletes_an_expired_item_at_its_expiry_without_a_signal()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = ShortRetention });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        // The deadline is the retention that the database counted, less the moments since the give-up, rounded up to a
        // millisecond: it lies within the last second before the retention, and no timer is armed earlier.
        DateTimeOffset expiresAt = start + ShortRetention;
        await clock.WaitForTimerAsync(expiresAt, cancellationToken);
        Assert.False(clock.IsTimerDueBy(expiresAt - TimeSpan.FromSeconds(1)));
        Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

        await _database.MoveClockAsync(queue, ShortRetention, cancellationToken);
        clock.Advance(ShortRetention);

        // The delete and the look after it were done once the worker waits for its idle bound from that look.
        await clock.WaitForTimersAsync(1, expiresAt + options.IdleBound, cancellationToken);
        Assert.Null(await ReadStateAsync(dead.ItemId, cancellationToken));
        Assert.Equal(0, sets.Value);
    }

    // Rule 11, W16: the worker looked before its one lane took the long item, so it knows the expiry, and while no lane
    // is free it waits for that expiry with a timer instead of its signal. The heartbeats come long after the expiry.
    [Fact]
    public async Task A_worker_whose_every_lane_is_busy_deletes_an_expired_item_at_its_expiry()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = ShortRetention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-dead", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions { LeaseDuration = TimeSpan.FromHours(1), HeartbeatInterval = TimeSpan.FromMinutes(30) };

        await using var worker = ConformanceWorker.Start(client, queue, BlockingHandler(started, release), options);

        try
        {
            DateTimeOffset expiresAt = start + ShortRetention;
            await clock.WaitForTimerAsync(expiresAt, cancellationToken);
            await CommitAndWakeAsync(client, queue, "invoice-long", cancellationToken);
            await started.Task.WaitAsync(cancellationToken);

            // The worker waits for the expiry with a timer of its own, as no lane is free: two timers are due by it, that
            // one and the timer of its wait for the signal before the claim, which the subscription keeps armed.
            await clock.WaitForTimersDueByAsync(2, expiresAt, cancellationToken);
            int busy = statements.Value;

            await _database.MoveClockAsync(queue, ShortRetention, cancellationToken);
            clock.Advance(ShortRetention);

            // The delete and the look after it, after which only the heartbeat is due.
            await statements.WaitForAsync(busy + 2, cancellationToken);
            await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
            Assert.Null(await ReadStateAsync(dead.ItemId, cancellationToken));
            Assert.Equal(busy + 2, statements.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Q10: the claims of the one lane keep finding the backlog, so the worker hands on and does not look, and knows of
    // no expiry. Once its last look, at its start, is an idle bound old, the claim that fills the lane is followed by a
    // look, which finds the expired item, and the worker deletes it while the lane is still busy.
    [Fact]
    public async Task A_worker_whose_claims_keep_its_lanes_full_deletes_an_expired_item_at_most_an_idle_bound_late()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-dead", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new Dictionary<string, TaskCompletionSource>();
        var released = new Dictionary<string, TaskCompletionSource<WorkHandlerResult>>();

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            started[$"invoice-{invoice}"] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            released[$"invoice-{invoice}"] = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var handler = new DelegateHandler((item, _) =>
        {
            started[item.Key!].TrySetResult();

            return released[item.Key!].Task;
        });
        var options = new WorkWorkerOptions { LeaseDuration = TimeSpan.FromHours(1), HeartbeatInterval = TimeSpan.FromMinutes(30) };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await started["invoice-1"].Task.WaitAsync(cancellationToken);
            int busy = statements.Value;

            // Half an idle bound after its start the claim of the freed lane is followed by no look.
            clock.Advance(options.IdleBound / 2);
            released["invoice-1"].SetResult(WorkHandlerResult.Completed);
            await started["invoice-2"].Task.WaitAsync(cancellationToken);
            Assert.Equal(busy + 2, statements.Value);
            Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

            // An idle bound after its start it is: the completion, the claim, the look, the delete and the look after it.
            clock.Advance(options.IdleBound / 2);
            released["invoice-2"].SetResult(WorkHandlerResult.Completed);
            await started["invoice-3"].Task.WaitAsync(cancellationToken);
            await statements.WaitForAsync(busy + 7, cancellationToken);
            Assert.Null(await ReadStateAsync(dead.ItemId, cancellationToken));
        }
        finally
        {
            foreach (TaskCompletionSource<WorkHandlerResult> release in released.Values)
            {
                release.TrySetResult(WorkHandlerResult.Completed);
            }
        }
    }

    // W7: an open transaction revives the expired dead item and keeps its row locked, so the worker's delete takes
    // fewer than its batch, none, and its next delete waits an idle bound after the look that follows it: the worker
    // waits for its signal or its idle bound, with no timer that would wake it sooner, and sends no statement; the commit
    // and its wake start the revived item, at the cost of its claim alone.
    [Fact]
    public async Task A_delete_behind_a_reviving_enqueue_costs_no_statement_until_its_commit_and_wake()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);
        await work.EnqueueAsync(queue, key: "invoice-7", cancellationToken: cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, BlockingHandler(started, release), options);

        try
        {
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            int waiting = statements.Value;

            Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));
            Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);

            await started.Task.WaitAsync(cancellationToken);
            Assert.Equal(waiting + 1, statements.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // W7: the idle bound covers a rollback, which wakes nobody. The worker sends no statement before its idle bound, the
    // earliest time of its next delete; at the idle bound it looks, finds the expiry reached, deletes the item and looks.
    [Fact]
    public async Task A_delete_behind_a_reviving_enqueue_that_rolls_back_costs_no_statement_until_the_idle_bound()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        await transaction.RollbackAsync(cancellationToken);
        int waiting = statements.Value;

        Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));
        Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

        clock.Advance(options.IdleBound);

        await clock.WaitForTimersAsync(1, start + (options.IdleBound * 2), cancellationToken);
        Assert.Null(await ReadStateAsync(dead.ItemId, cancellationToken));
        Assert.Equal(waiting + 3, statements.Value);
    }

    // W7, W16: the worker looked before its one lane took the long item, so it knows the expiry. An open transaction
    // revives the expired dead item and keeps its row locked, so the delete at the expiry takes nothing, and the next
    // delete comes no sooner than an idle bound after the look that follows it. With no lane free the worker waits for
    // that time with a timer, and sends no statement before it; then one delete and one look, and an idle bound later,
    // once the transaction rolled back, the delete that takes the item.
    [Fact]
    public async Task A_delete_behind_a_reviving_enqueue_while_every_lane_is_busy_costs_one_delete_and_one_look_per_idle_bound()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = ShortRetention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-dead", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions { LeaseDuration = TimeSpan.FromHours(1), HeartbeatInterval = TimeSpan.FromMinutes(30) };

        await using var worker = ConformanceWorker.Start(client, queue, BlockingHandler(started, release), options);

        try
        {
            DateTimeOffset expiresAt = start + ShortRetention;
            await clock.WaitForTimerAsync(expiresAt, cancellationToken);
            await CommitAndWakeAsync(client, queue, "invoice-long", cancellationToken);
            await started.Task.WaitAsync(cancellationToken);

            // The worker's own timer for the expiry, and that of its wait for the signal before the claim.
            await clock.WaitForTimersDueByAsync(2, expiresAt, cancellationToken);

            // The database's clock moves before the transaction locks the row, which would hold the move.
            await _database.MoveClockAsync(queue, ShortRetention, cancellationToken);
            await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-dead", null, null, null, cancellationToken);
            int busy = statements.Value;

            clock.Advance(ShortRetention);

            // The delete that took nothing and the look after it; the next delete is due an idle bound after that look.
            await statements.WaitForAsync(busy + 2, cancellationToken);
            await clock.WaitForTimersAsync(1, expiresAt + options.IdleBound, cancellationToken);
            Assert.False(clock.IsTimerDueBy(expiresAt + options.IdleBound - TimeSpan.FromTicks(1)));
            Assert.Equal(busy + 2, statements.Value);
            Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

            // An idle bound later, one delete that takes nothing behind the lock, and one look.
            clock.Advance(options.IdleBound);
            await statements.WaitForAsync(busy + 4, cancellationToken);
            await clock.WaitForTimersAsync(1, expiresAt + (options.IdleBound * 2), cancellationToken);
            Assert.Equal(busy + 4, statements.Value);
            Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));

            // Once the transaction rolled back, the next delete takes the item.
            await transaction.RollbackAsync(cancellationToken);
            clock.Advance(options.IdleBound);
            await statements.WaitForAsync(busy + 6, cancellationToken);
            await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
            Assert.Null(await ReadStateAsync(dead.ItemId, cancellationToken));
            Assert.Equal(busy + 6, statements.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The breaker's S9 of S12, W7: an open transaction revives the expired dead item and keeps its row locked, and 20
    // items, each committed and woken after the one before ended, run on the worker's two lanes. Each costs its claim, the
    // look after it, its completion and the look after that, and no delete: the next delete is due an idle bound after
    // the look that followed the delete that took nothing, and the case moves no clock. Each item is committed once the
    // look that followed the completion before it has returned, as the depth that the look measured shows; committed
    // while that look runs, it could be found by it and claimed at once, and its wake, still pending, would cost a claim
    // and a look for nothing. The statement count shows only that the look was sent, and after the first wait the timer
    // of the worker's wait for its idle bound shows nothing: the worker's subscription to its signal keeps that timer
    // armed from one wait to the next.
    [Fact]
    public async Task A_locked_expired_item_while_woken_items_run_costs_no_delete_between_idle_bounds()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        const int items = 20;
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "invoice-dead", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions { Lanes = 2 };
        using var measurements = new WorkMeasurements(queue);

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(transaction, queue, "invoice-dead", null, null, null, cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int before = statements.Value;
        int looks = measurements.Count("moltaro.work.depth");

        for (int invoice = 1; invoice <= items; invoice++)
        {
            await CommitAndWakeAsync(client, queue, $"invoice-{invoice}", cancellationToken);
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

            // The item's second look, the one after its completion, has returned once it measured the depth.
            await measurements.WaitForCountAsync("moltaro.work.depth", looks + (invoice * 2), cancellationToken);
        }

        int sent = statements.Value - before;
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"Statements per item of {items} woken items while a transaction locks an expired item: {(double)sent / items}."));

        Assert.Equal(items * 4, sent);
        Assert.Equal(4, await ReadStateAsync(dead.ItemId, cancellationToken));
    }

    // W16, the breaker's gated variant of S12: the worker deletes three expired items in batches of one, at 30, 40 and 50
    // seconds. At 30 the look after the batch finds two items due, and the claim of its free lane takes one, finds the
    // other and hands it on; the other member takes that one and holds it. An item committed without a wake is due at
    // once, and the next look of the worker, after the batch at 40, is the first since its hand-on: it finds the item
    // claimable now with no lane free and hands it on, and the idle member takes it at once, without waiting for its idle
    // bound.
    [Fact]
    public async Task An_item_due_right_after_another_member_took_the_handed_on_work_is_handed_on_by_the_next_look()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = TimeSpan.FromSeconds(50) });
        IWorkStore store = _database.CreateStore();
        IWorkStore member = _database.CreateStore();
        string[] deadKeys = ["invoice-dead-1", "invoice-dead-2", "invoice-dead-3"];

        foreach (string key in deadKeys)
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        // They die ten seconds apart, so that they expire 30, 40 and 50 seconds from now.
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, deadKeys.Length, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(deadKeys.Length, claims.Count);

        foreach (string key in deadKeys)
        {
            Assert.True(await store.GiveUpAsync(claims.Single(claim => claim.Item.Key == key), "Gone.", cancellationToken));

            if (key != deadKeys[^1])
            {
                await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
            }
        }

        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions
        {
            RetentionBatchSize = 1,
            LeaseDuration = TimeSpan.FromHours(1),
            HeartbeatInterval = TimeSpan.FromMinutes(30),
        };

        await using var worker = ConformanceWorker.Start(client, queue, BlockingHandler(started, release), options);

        try
        {
            // The worker knows the first expiry; the other member waits for its signal, as an idle worker does.
            await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
            using ISignalSubscription idle = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
            Assert.Equal(SignalWaitResultEnum.Joined, await idle.WaitAsync(null, cancellationToken));

            // The batch at 30: the claim after its look takes one item, finds the other and hands it on; the idle member
            // takes that one and holds it.
            await _database.EnqueueCommittedAsync(store, queue, "invoice-first", null, cancellationToken);
            await _database.EnqueueCommittedAsync(store, queue, "invoice-handed-on", null, cancellationToken);
            Task<SignalWaitResultEnum> first = idle.WaitAsync(null, cancellationToken).AsTask();
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(30), heartbeat: false, queue, cancellationToken);
            await started.Task.WaitAsync(cancellationToken);
            Assert.Equal(SignalWaitResultEnum.Signaled, await first.WaitAsync(cancellationToken));
            WorkClaim handedOn = Assert.Single((await member.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.Equal("invoice-handed-on", handedOn.Item.Key);

            // An item due at once, committed without a wake; the worker waits for the batch at 40 and looks after it.
            await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, cancellationToken);
            Task<SignalWaitResultEnum> second = idle.WaitAsync(null, cancellationToken).AsTask();
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(40), heartbeat: false, queue, cancellationToken);
            Assert.Equal(SignalWaitResultEnum.Signaled, await second.WaitAsync(cancellationToken));
            WorkClaim later = Assert.Single((await member.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.Equal("invoice-later", later.Item.Key);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // W16, the breaker's H1 of S12: the worker's one lane is busy, and it deletes three expired items in batches of one,
    // at 30, 40 and 50 seconds. The look after the batch at 30 finds an item due and hands it on, and the other member,
    // an idle worker that waits for its signal, takes it. The look after the batch at 40 finds nothing claimable. A later
    // item, committed without a wake, falls due before the batch at 50, whose look finds it claimable now: the worker
    // hands it on again, and the idle member takes it at once, without waiting for its idle bound.
    [Fact]
    public async Task An_item_that_falls_due_during_a_busy_workers_delete_pass_after_a_look_that_found_nothing_claimable_is_handed_on()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = TimeSpan.FromSeconds(50) });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        IWorkStore member = _database.CreateStore();
        string[] deadKeys = ["invoice-dead-1", "invoice-dead-2", "invoice-dead-3"];

        foreach (string key in deadKeys)
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        // They die ten seconds apart, so that they expire 30, 40 and 50 seconds from now.
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, deadKeys.Length, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(deadKeys.Length, claims.Count);

        foreach (string key in deadKeys)
        {
            Assert.True(await store.GiveUpAsync(claims.Single(claim => claim.Item.Key == key), "Gone.", cancellationToken));

            if (key != deadKeys[^1])
            {
                await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
            }
        }

        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions
        {
            RetentionBatchSize = 1,
            LeaseDuration = TimeSpan.FromHours(1),
            HeartbeatInterval = TimeSpan.FromMinutes(30),
        };

        await using var worker = ConformanceWorker.Start(client, queue, BlockingHandler(started, release), options);

        try
        {
            // The worker knows the first expiry, then its one lane takes the long item, and it waits for the expiry with
            // a timer of its own beside that of its wait for the signal before the claim.
            await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
            await CommitAndWakeAsync(client, queue, "invoice-long", cancellationToken);
            await started.Task.WaitAsync(cancellationToken);
            await clock.WaitForTimersDueByAsync(2, start + TimeSpan.FromSeconds(30), cancellationToken);

            using ISignalSubscription idle = signals.Subscribe("moltaro.work." + queue.Name, "moltaro.work");
            Assert.Equal(SignalWaitResultEnum.Joined, await idle.WaitAsync(null, cancellationToken));

            // The batch at 30: its look finds the item due and hands it on, and the idle member takes it.
            await _database.EnqueueCommittedAsync(store, queue, "invoice-handed-on", null, cancellationToken);
            Task<SignalWaitResultEnum> first = idle.WaitAsync(null, cancellationToken).AsTask();
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(30), heartbeat: false, queue, cancellationToken);
            Assert.Equal(SignalWaitResultEnum.Signaled, await first.WaitAsync(cancellationToken));
            WorkClaim handedOn = Assert.Single((await member.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.Equal("invoice-handed-on", handedOn.Item.Key);
            Assert.True(await member.CompleteAsync(handedOn, cancellationToken));

            // The batch at 40: its look finds nothing claimable, and the worker waits for the batch at 50.
            Task<SignalWaitResultEnum> second = idle.WaitAsync(null, cancellationToken).AsTask();
            int before = statements.Value;
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(40), heartbeat: false, queue, cancellationToken);
            await statements.WaitForAsync(before + 2, cancellationToken);
            await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(50), cancellationToken);
            Assert.False(second.IsCompleted);

            // The later item falls due before the batch at 50, whose look finds it and hands it on.
            await EnqueueCommittedAsync(store, queue, "invoice-later", TimeSpan.FromSeconds(5), cancellationToken);
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(50), heartbeat: false, queue, cancellationToken);
            Assert.Equal(SignalWaitResultEnum.Signaled, await second.WaitAsync(cancellationToken));
            WorkClaim later = Assert.Single((await member.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.Equal("invoice-later", later.Item.Key);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // An item falls due with two expired items, in batches of one: the look after the first batch finds both reached,
    // and the claim goes first, so the second batch comes after it. The worker's one lane is then busy, so no look
    // follows the claim, and the look after the second batch reports a depth of 0; had the second batch come first, the
    // last look would have found the item waiting.
    [Fact]
    public async Task An_item_due_with_two_expired_batches_is_claimed_before_the_second_batch()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = ShortRetention });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult firstDead = await EnqueueDeadAsync(store, queue, "invoice-dead-1", cancellationToken);
        WorkEnqueueResult secondDead = await EnqueueDeadAsync(store, queue, "invoice-dead-2", cancellationToken);

        // Enqueued after both died, so that it falls due a moment after they expire.
        await EnqueueCommittedAsync(store, queue, "invoice-due", ShortRetention, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions
        {
            RetentionBatchSize = 1,
            LeaseDuration = TimeSpan.FromHours(1),
            HeartbeatInterval = TimeSpan.FromMinutes(30),
        };
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, BlockingHandler(started, release), options);

        try
        {
            DateTimeOffset expiresAt = start + ShortRetention;
            await clock.WaitForTimerAsync(expiresAt, cancellationToken);
            int before = statements.Value;

            await _database.MoveClockAsync(queue, ShortRetention, cancellationToken);
            clock.Advance(ShortRetention);

            // The first batch and its look, the claim, the second batch and its look.
            await started.Task.WaitAsync(cancellationToken);
            await statements.WaitForAsync(before + 5, cancellationToken);
            await clock.WaitForTimersAsync(1, expiresAt + options.HeartbeatInterval, cancellationToken);
            Assert.Equal(before + 5, statements.Value);
            Assert.Equal(0, measurements.Last("moltaro.work.depth"));
            Assert.Null(await ReadStateAsync(firstDead.ItemId, cancellationToken));
            Assert.Null(await ReadStateAsync(secondDead.ItemId, cancellationToken));
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // A batch of one item deletes the two items that expire first one after the other, with a look between them, and
    // the two later ones at their own expiries; the item that falls due between those expiries starts at its due time,
    // on the worker's free lane, and the heartbeats of the long attempt on its other lane go on throughout: its lease
    // still holds at the end, when it would have ended had they stopped once the deletes began. Both clocks move to each
    // deadline in turn: the heartbeats every 10 seconds, the expiries at 40, 50 and 60, the due time at 45. Both handlers
    // keep their lanes until the end, so that no attempt's end brings a look while the case moves the clocks: a look
    // whose statement ran before a move of the database's clock and that read the worker's clock after it would wait for
    // the next expiry a move too long.
    [Fact]
    public async Task An_item_that_falls_due_during_a_delete_of_many_batches_starts_at_its_due_time_and_the_heartbeats_go_on()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        TimeSpan retention = TimeSpan.FromMinutes(1);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = retention });
        IWorkStore store = _database.CreateStore();
        string[] deadKeys = ["invoice-dead-1", "invoice-dead-2", "invoice-dead-3", "invoice-dead-4"];

        foreach (string key in deadKeys)
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        // Two die first, then one ten seconds later and the last ten seconds after that, so that they expire 40, 40, 50
        // and 60 seconds from now.
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, deadKeys.Length, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(deadKeys.Length, claims.Count);
        long[] deadIds = [.. deadKeys.Select(key => claims.Single(claim => claim.Item.Key == key).Item.Id)];
        Assert.True(await store.GiveUpAsync(claims.Single(claim => claim.Item.Key == "invoice-dead-1"), "Gone.", cancellationToken));
        Assert.True(await store.GiveUpAsync(claims.Single(claim => claim.Item.Key == "invoice-dead-2"), "Gone.", cancellationToken));
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        Assert.True(await store.GiveUpAsync(claims.Single(claim => claim.Item.Key == "invoice-dead-3"), "Gone.", cancellationToken));
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        Assert.True(await store.GiveUpAsync(claims.Single(claim => claim.Item.Key == "invoice-dead-4"), "Gone.", cancellationToken));

        await _database.EnqueueCommittedAsync(store, queue, "invoice-long", null, cancellationToken);
        await EnqueueCommittedAsync(store, queue, "invoice-due", TimeSpan.FromSeconds(45), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var longStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dueStartedAt = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, token) =>
        {
            if (item.Key == "invoice-long")
            {
                longStarted.TrySetResult(token);

                return release.Task;
            }

            dueStartedAt.TrySetResult(clock.GetUtcNow());

            return release.Task;
        });
        var options = new WorkWorkerOptions { Lanes = 2, RetentionBatchSize = 1 };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            CancellationToken longToken = await longStarted.Task.WaitAsync(cancellationToken);

            // The heartbeats at 10, 20 and 30, and at 40 with the first two batches.
            for (int seconds = 10; seconds <= 40; seconds += 10)
            {
                await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(seconds), heartbeat: true, queue, cancellationToken);
            }

            // The worker waits for the due time at 45: both items that expired at 40 are gone, the later two are not.
            await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(45), cancellationToken);
            Assert.Null(await ReadStateAsync(deadIds[0], cancellationToken));
            Assert.Null(await ReadStateAsync(deadIds[1], cancellationToken));
            Assert.Equal(4, await ReadStateAsync(deadIds[2], cancellationToken));
            Assert.Equal(4, await ReadStateAsync(deadIds[3], cancellationToken));

            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(45), heartbeat: false, queue, cancellationToken);
            Assert.Equal(start + TimeSpan.FromSeconds(45), await dueStartedAt.Task.WaitAsync(cancellationToken));

            // The heartbeats and the expiries at 50 and 60; the heartbeat at 70 is armed once the batch at 60 was done.
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(50), heartbeat: true, queue, cancellationToken);
            await MoveBothClocksToAsync(clock, start + TimeSpan.FromSeconds(60), heartbeat: true, queue, cancellationToken);
            await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(70), cancellationToken);

            Assert.Null((await _database.CreateStore().GetNextDueAsync(queue, cancellationToken)).UntilExpired);
            Assert.False(longToken.IsCancellationRequested);
            Assert.Empty((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // Waits for the worker's timer at "to", a heartbeat at that instant exactly or any timer due by it, then moves the
    // database's clock and the worker's to it.
    private async Task MoveBothClocksToAsync(
        FakeClock clock,
        DateTimeOffset to,
        bool heartbeat,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        if (heartbeat)
        {
            await clock.WaitForTimersAsync(1, to, cancellationToken);
        }
        else
        {
            await clock.WaitForTimerAsync(to, cancellationToken);
        }

        TimeSpan by = to - clock.GetUtcNow();
        await _database.MoveClockAsync(queue, by, cancellationToken);
        clock.Advance(by);
    }

    // An item of the key, claimed and given up: it is dead. The queue has no other claimable item.
    private async Task<WorkEnqueueResult> EnqueueDeadAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(claim, "The item is gone.", cancellationToken));

        return enqueued;
    }

    // The state of an item, as an application reads its tables with its own SQL (PQ4), the same SQL in every provider;
    // null once the item is deleted.
    private async Task<int?> ReadStateAsync(long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT state FROM moltaro_work_item WHERE id = @id";
        DbParameter id = read.CreateParameter();
        id.ParameterName = "@id";
        id.Value = itemId;
        read.Parameters.Add(id);

        object? state = await read.ExecuteScalarAsync(cancellationToken);

        return state is null ? null : Convert.ToInt32(state, CultureInfo.InvariantCulture);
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
    private async Task CommitAndWakeAsync(WorkClient client, WorkQueue queue, string key, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);

        await work.EnqueueAsync(queue, key: key, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);
    }

    // Waits until a session waits for a lock of blocker's transaction, at most Deadline.
    private async Task WaitUntilBlockedAsync(DbConnection blocker, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);

        await _database.WaitUntilBlockedAsync(blocker, deadline.Token);
    }

    // A handler that reports its start and runs until the case releases it.
    private static DelegateHandler BlockingHandler(
        TaskCompletionSource started,
        TaskCompletionSource<WorkHandlerResult> release)
    {
        return new DelegateHandler((_, _) =>
        {
            started.TrySetResult();

            return release.Task;
        });
    }

    private static CancellationTokenSource StartDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }
}
