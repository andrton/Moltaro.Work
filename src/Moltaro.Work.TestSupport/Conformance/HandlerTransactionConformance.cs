using System.Data;
using System.Data.Common;
using System.Globalization;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The handler's transaction on a real database (rules 2, 5 and 9 of concept section 3, the remarks of
// WorkWorker.RunAsync, of WorkItem.Transaction and of the fenced writes of IWorkStore): in a queue whose
// HandleInTransaction is on, the handler writes a row of an application table of the case through item.Transaction,
// and that row commits with the outcome of its result or not at all. Before the commit another connection sees
// neither; a holder whose lease was reclaimed has its write refused and its row rolled back; a failure, and a
// transaction that ended before the outcome, roll back and are written as a counted failure in a transaction of the
// store's own; an enqueue through the transaction commits with it and wakes its queue; heartbeats, scopes, the stop and
// the attempt timeout work as without the option, and the outcome costs one statement in the transaction.
//
// Each case creates a table of its own, named conformance_row_ and a name of its own: one row per attempt that wrote,
// keyed by the item's id and the attempt, with the item's id.
public abstract class HandlerTransactionConformance
{
    // The item's states, as moltaro_work_item stores them.
    private const int Waiting = 1;

    private const int Held = 2;

    private const int Finished = 3;

    private const int Dead = 4;

    // A worker's lease and heartbeats when a case moves the database's clock past a lease: the lease ends by the
    // database's clock long before the worker's own timer, and no heartbeat renews it meanwhile.
    private static readonly WorkWorkerOptions LongLease = new()
    {
        LeaseDuration = TimeSpan.FromHours(1),
        HeartbeatInterval = TimeSpan.FromMinutes(30),
    };

    // The retry delay of the cases' queues, longer than BeforeTheEnd, so that a case sees a retry wait its whole delay.
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    private readonly ConformanceDatabase _database;

    protected HandlerTransactionConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // Case 1.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task A_completion_commits_with_the_handlers_write_and_another_connection_sees_neither_before(WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var worker = ConformanceWorker.Start(store, queue, WritingHandler(table, written, release));
        await written.Task.WaitAsync(cancellationToken);

        try
        {
            Assert.Equal(0, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
            Assert.Equal(Held, (await ReadItemAsync(enqueued.ItemId, cancellationToken))!.Value.State);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));

        // A completed coalescing or log item is deleted, a completed run is finished.
        (int State, int Attempts, string? Reason)? item = await ReadItemAsync(enqueued.ItemId, cancellationToken);
        Assert.Equal(shape == WorkShapeEnum.Run ? Finished : null, item?.State);
    }

    // Case 2.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_retry_commits_with_the_handlers_write_and_the_item_waits_its_backoff_with_the_reason()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            queue,
            table,
            (_, _) => Task.FromResult(WorkHandlerResult.Retry("The invoice was locked.")),
            cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
        Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        Assert.Equal((Waiting, 1, "The invoice was locked."), await ReadItemAsync(enqueued.ItemId, cancellationToken));
        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            RetryDelay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // Case 2.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_give_up_commits_with_the_handlers_write_and_the_item_is_dead_with_the_reason_and_its_report()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            queue,
            table,
            (_, _) => Task.FromResult(WorkHandlerResult.GiveUp("The invoice is gone.")),
            cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Dead, ended.Outcome);
        Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        Assert.Equal((Dead, 1, "The invoice is gone."), await ReadItemAsync(enqueued.ItemId, cancellationToken));

        WorkDeadReport report = Assert.Single(await store.TakeReportsAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken));
        Assert.Equal(enqueued.ItemId, report.Item.Id);
        Assert.Equal("The invoice is gone.", report.Reason);
    }

    // Case 2.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_defer_commits_with_the_handlers_write_and_the_item_waits_its_delay_with_the_attempt_given_back()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        TimeSpan delay = TimeSpan.FromMinutes(10);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            queue,
            table,
            (_, _) => Task.FromResult(WorkHandlerResult.Defer(delay)),
            cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Deferred, ended.Outcome);
        Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        Assert.Equal((Waiting, 0, null), await ReadItemAsync(enqueued.ItemId, cancellationToken));
        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            delay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // Case 3: the handler waits after its write while its lease ends by the database's clock and another store claims
    // the item; then each result is refused, and the transaction is rolled back with the row.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("completed")]
    [InlineData("retry")]
    [InlineData("give-up")]
    [InlineData("defer")]
    public async Task A_result_of_a_holder_whose_lease_was_reclaimed_is_refused_and_rolled_back_with_the_handlers_write(string result)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing, scoped: true);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkClaim taken;

        await using var worker = ConformanceWorker.Start(store, queue, WritingHandler(table, written, release), LongLease);
        await written.Task.WaitAsync(cancellationToken);

        try
        {
            taken = await ReclaimAsync(queue, cancellationToken);
        }
        finally
        {
            release.TrySetResult(result switch
            {
                "completed" => WorkHandlerResult.Completed,
                "retry" => WorkHandlerResult.Retry("The invoice was locked."),
                "give-up" => WorkHandlerResult.GiveUp("The invoice is gone."),
                _ => WorkHandlerResult.Defer(TimeSpan.FromMinutes(10)),
            });
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Refused, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(0, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        await AssertHeldByAsync(store, queue, taken, "customer-7", cancellationToken);
    }

    // Case 4: the row is rolled back, and the failure is written in a transaction of the store's own: a retry with the
    // reason and the attempt counted before the attempt limit, and the item dead at it.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task A_handler_that_throws_or_returns_null_after_its_write_has_it_rolled_back_and_its_failure_counted(
        bool returnsNull,
        int attemptLimit)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing, attemptLimit);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            queue,
            table,
            (_, _) => returnsNull
                ? Task.FromResult<WorkHandlerResult>(null!)
                : throw new InvalidOperationException("The invoice was locked."),
            cancellationToken);

        Assert.Equal(attemptLimit == 1 ? WorkAttemptOutcomeEnum.Dead : WorkAttemptOutcomeEnum.Retried, ended.Outcome);
        Assert.Contains(returnsNull ? "returned no result" : "The invoice was locked.", ended.Reason, StringComparison.Ordinal);
        Assert.Equal(0, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        Assert.Equal((attemptLimit == 1 ? Dead : Waiting, 1, ended.Reason), await ReadItemAsync(enqueued.ItemId, cancellationToken));
    }

    // Case 5: the server ends the handler's session after its write, which rolls the write back.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_that_the_server_ended_before_the_outcome_fails_the_outcomes_write_and_the_attempt_is_counted(bool reclaimed)
    {
        await AssertTransactionEndedBeforeTheOutcomeAsync(
            (item, token) => _database.EndSessionAsync(item.Transaction!.Connection, token),
            reclaimed,
            rowCommitted: false);
    }

    // Case 5: the handler ends its transaction by a COMMIT of its own, against its rule, which commits its write.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transaction_that_the_handler_committed_before_the_outcome_fails_the_outcomes_write_and_the_attempt_is_counted(bool reclaimed)
    {
        await AssertTransactionEndedBeforeTheOutcomeAsync(
            (item, token) => ExecuteAsync(item.Transaction!, "COMMIT", token),
            reclaimed,
            rowCommitted: true);
    }

    // Case 6: the enqueue commits with the completion, and the wake after the commit starts the other queue's worker,
    // which waits for its signal.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_enqueue_through_the_transaction_commits_with_the_outcome_and_its_queue_starts_the_item_without_a_clock_moved()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue mail = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions();
        var enqueuing = new DelegateHandler(async (item, token) =>
        {
            await item.Transaction!.EnqueueAsync(mail, payload: "{}", cancellationToken: token);

            return WorkHandlerResult.Completed;
        });
        var mailing = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        await using var mailWorker = ConformanceWorker.Start(client, mail, mailing, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        await using var worker = ConformanceWorker.Start(client, queue, enqueuing, options);
        await _database.CommitAndWakeAsync(client, queue, "invoice-7", cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal("{}", (await started.Task.WaitAsync(cancellationToken)).Payload);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // Case 6: the rollback undoes the enqueue.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_enqueue_through_the_transaction_of_a_handler_that_then_throws_enqueues_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue mail = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var handler = new DelegateHandler(async (item, token) =>
        {
            await item.Transaction!.EnqueueAsync(mail, payload: "{}", cancellationToken: token);

            throw new InvalidOperationException("The invoice was locked.");
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);

        Assert.Equal(WorkAttemptOutcomeEnum.Retried, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(store, mail, cancellationToken));
    }

    // Case 7: the enqueue marks the held item to run again at its due time, and the completion in the same transaction
    // applies the mark; a write in a transaction of the store's own would wait for the lock of the enqueue instead.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_enqueue_of_the_items_own_key_with_a_delay_and_a_completion_leave_the_item_waiting_at_that_due_time()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        TimeSpan delay = TimeSpan.FromMinutes(10);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            queue,
            table,
            async (item, token) =>
            {
                WorkEnqueueResult again = await item.Transaction!.EnqueueAsync(queue, key: item.Key, delay: delay, cancellationToken: token);
                Assert.Equal(WorkEnqueueStatusEnum.Coalesced, again.Status);

                return WorkHandlerResult.Completed;
            },
            cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, ended.Outcome);
        Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        Assert.Equal(Waiting, (await ReadItemAsync(enqueued.ItemId, cancellationToken))!.Value.State);
        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            delay,
            () => ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken),
            cancellationToken);
    }

    // Case 8: the heartbeats renew the lease while the transaction stays open, as without the option: 40 seconds after
    // the claim by the database's clock the item is still held, and the outcome commits.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_handler_that_keeps_its_transaction_open_over_three_heartbeat_intervals_keeps_its_lease_and_commits()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            HeartbeatInterval = TimeSpan.FromSeconds(10),
        };

        await using var worker = ConformanceWorker.Start(client, queue, WritingHandler(table, written, release), options);
        await written.Task.WaitAsync(cancellationToken);

        try
        {
            for (int heartbeat = 1; heartbeat <= 4; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * heartbeat), cancellationToken);
                await _database.MoveClockAsync(queue, options.HeartbeatInterval, cancellationToken);
                clock.Advance(options.HeartbeatInterval);
            }

            // The fourth heartbeat has renewed the lease once the fifth is armed.
            await clock.WaitForTimersAsync(1, start + (options.HeartbeatInterval * 5), cancellationToken);
            Assert.False(await ConformanceDatabase.ClaimsAnyAsync(_database.CreateStore(), queue, cancellationToken));
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
    }

    // Case 8: the enqueue of the item's own key locks the item's row until the commit, and a heartbeat skips that row.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_heartbeat_while_the_handlers_transaction_locks_the_items_row_returns_at_once_neither_renewing_nor_refusing_the_claim()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var locked = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            await item.Transaction!.EnqueueAsync(queue, key: item.Key, delay: TimeSpan.FromMinutes(10), cancellationToken: token);
            locked.TrySetResult(item);

            return await release.Task;
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        WorkItem held = await locked.Task.WaitAsync(cancellationToken);

        try
        {
            var item = new WorkItem(queue, held.Id, held.Key, held.Scope, held.Payload, held.Attempt);
            var claim = new WorkClaim(item, await ReadFenceAsync(enqueued.ItemId, cancellationToken));

            WorkHeartbeatResult heartbeat = await _database.CreateStore().HeartbeatAsync([claim], ConformanceDatabase.Lease, cancellationToken);

            Assert.Empty(heartbeat.Renewed);
            Assert.Empty(heartbeat.Refused);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
    }

    // Case 9: the scope's hold, which the claim took, ends with the outcome's write, at the commit.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task No_other_item_of_the_scope_is_claimed_while_the_handlers_transaction_is_open_and_the_next_is_claimed_after_the_commit()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing, scoped: true);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        WorkEnqueueResult second = await _database.EnqueueCommittedAsync(store, queue, "invoice-8", "customer-7", cancellationToken);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            if (item.Id != first.ItemId)
            {
                next.TrySetResult(item);

                return WorkHandlerResult.Completed;
            }

            await WriteRowAsync(table, item, token);
            written.TrySetResult(item);

            return await release.Task;
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        await written.Task.WaitAsync(cancellationToken);

        try
        {
            Assert.False(await ConformanceDatabase.ClaimsAnyAsync(_database.CreateStore(), queue, cancellationToken));
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(second.ItemId, (await next.Task.WaitAsync(cancellationToken)).Id);
    }

    // Case 9: the retry, written in a transaction of the store's own after the rollback, ends the scope's hold.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task After_a_throw_the_retrys_write_frees_the_scope()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing, scoped: true);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        WorkEnqueueResult second = await _database.EnqueueCommittedAsync(store, queue, "invoice-8", "customer-7", cancellationToken);
        var next = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            if (item.Id != first.ItemId)
            {
                next.TrySetResult(item);

                return WorkHandlerResult.Completed;
            }

            await WriteRowAsync(table, item, token);

            throw new InvalidOperationException("The invoice was locked.");
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);

        Assert.Equal(WorkAttemptOutcomeEnum.Retried, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(second.ItemId, (await next.Task.WaitAsync(cancellationToken)).Id);
        Assert.Equal(0, await CountRowsAsync(table, first.ItemId, cancellationToken));
    }

    // Case 10: the handler writes and waits for its token, which the stop cancels; then it throws on the token, or
    // returns.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("throw")]
    [InlineData("completed")]
    [InlineData("retry")]
    public async Task At_the_stop_a_throw_is_rolled_back_and_released_a_completion_commits_and_a_retry_commits_as_a_release(string end)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            await WriteRowAsync(table, item, token);
            written.TrySetResult(item);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (end == "throw")
            {
                token.ThrowIfCancellationRequested();
            }

            return end == "completed" ? WorkHandlerResult.Completed : WorkHandlerResult.Retry("The invoice was locked.");
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        await written.Task.WaitAsync(cancellationToken);
        await worker.StopAsync();

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        if (end == "completed")
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, ended.Outcome);
            Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
            Assert.Null(await ReadItemAsync(enqueued.ItemId, cancellationToken));
        }
        else
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Released, ended.Outcome);
            Assert.Equal(end == "retry" ? 1 : 0, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
            Assert.Equal((Waiting, 0, null), await ReadItemAsync(enqueued.ItemId, cancellationToken));
        }
    }

    // Case 11: the attempt timeout, on the client's clock, cancels the handler's token and nothing else.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_the_attempt_timeout_a_completion_commits_and_a_throw_is_rolled_back_and_retried_as_the_timeout(bool throws)
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WorkWorkerOptions { AttemptTimeout = TimeSpan.FromSeconds(5) };
        var handler = new DelegateHandler(async (item, token) =>
        {
            await WriteRowAsync(table, item, token);
            written.TrySetResult(item);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            return throws ? throw new InvalidOperationException("The invoice was locked.") : WorkHandlerResult.Completed;
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await written.Task.WaitAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.AttemptTimeout, cancellationToken);
        clock.Advance(options.AttemptTimeout);

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        if (throws)
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
            Assert.IsType<TimeoutException>(ended.Exception);
            Assert.Equal(0, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
            Assert.Equal((Waiting, 1, ended.Reason), await ReadItemAsync(enqueued.ItemId, cancellationToken));
        }
        else
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, ended.Outcome);
            Assert.Equal(1, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
        }
    }

    // Case 12.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_handlers_transaction_runs_at_READ_COMMITTED()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var isolation = new TaskCompletionSource<IsolationLevel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            isolation.TrySetResult(await _database.ReadIsolationAsync(item.Transaction!.DbTransaction, token));

            return WorkHandlerResult.Completed;
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal(IsolationLevel.ReadCommitted, await isolation.Task.WaitAsync(cancellationToken));
    }

    // Case 13: the statements of a run that processes one item, counted as its handler starts and as its attempt ends,
    // on the worker's loop before its next pass. The handler with the option writes its row, one statement in the
    // transaction, and the one without it writes nothing. The begin and the commit count as none, as StatementCount
    // says.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task With_the_option_the_outcome_costs_one_statement_in_the_handlers_transaction_and_the_rest_what_it_costs_without_it()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        string table = await CreateTableAsync(cancellationToken);

        (int withAtHandler, int withAtEnd) = await CountOneItemAsync(CreateQueue(WorkShapeEnum.Coalescing), table, cancellationToken);
        (int withoutAtHandler, int withoutAtEnd) = await CountOneItemAsync(
            ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing),
            table: null,
            cancellationToken);

        Assert.Equal(withoutAtHandler, withAtHandler);
        Assert.Equal(1, withoutAtEnd - withoutAtHandler);
        Assert.Equal(1, withAtEnd - withAtHandler - 1);
    }

    // Case 13.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_idle_worker_of_a_queue_with_the_option_sends_what_one_without_it_sends()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;

        int with = await CountIdleAsync(CreateQueue(WorkShapeEnum.Coalescing), cancellationToken);
        int without = await CountIdleAsync(ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), cancellationToken);

        Assert.Equal(without, with);
    }

    // The handler writes its row, then ends its transaction as endTransaction ends it, against its rule, after the lease
    // was reclaimed when reclaimed says so, and returns Completed. The outcome's write fails, sending at most its one
    // command and changing no row, and the attempt is a failure written in a transaction of the store's own: a retry
    // with its attempt counted, or, with the lease reclaimed, a write that the fence refuses, which leaves the new
    // claim's item and scope row untouched. The handler's row committed where rowCommitted says so, as endTransaction
    // left it.
    protected async Task AssertTransactionEndedBeforeTheOutcomeAsync(
        Func<WorkItem, CancellationToken, Task> endTransaction,
        bool reclaimed,
        bool rowCommitted)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing, scoped: true);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            await WriteRowAsync(table, item, token);
            written.TrySetResult(item);
            await go.Task;
            await endTransaction(item, token);

            return WorkHandlerResult.Completed;
        });
        WorkClaim? taken = null;

        await using var worker = ConformanceWorker.Start(store, queue, handler, LongLease);
        await written.Task.WaitAsync(cancellationToken);

        try
        {
            if (reclaimed)
            {
                taken = await ReclaimAsync(queue, cancellationToken);
            }
        }
        finally
        {
            go.TrySetResult();
        }

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.NotNull(ended.Exception);
        Assert.Equal(rowCommitted ? 1 : 0, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));

        if (taken is null)
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
            Assert.Equal((Waiting, 1, ended.Reason), await ReadItemAsync(enqueued.ItemId, cancellationToken));
        }
        else
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
            await AssertHeldByAsync(store, queue, taken, "customer-7", cancellationToken);
        }
    }

    // One attempt of a queue's one item, whose handler writes its row through the attempt's transaction, then commits
    // and begins again as commitAndBegin does, against its rule, after the lease was reclaimed when reclaimed says so,
    // and returns Completed: the attempt's outcome and the item's rows that committed. A case of a provider states what
    // its database does.
    protected async Task<(WorkAttemptOutcomeEnum Outcome, int Rows)> CommitAndBeginAgainAsync(
        Func<WorkItem, CancellationToken, Task> commitAndBegin,
        bool reclaimed)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string table = await CreateTableAsync(cancellationToken);
        WorkQueue queue = CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var written = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            await WriteRowAsync(table, item, token);
            written.TrySetResult(item);
            await go.Task;
            await commitAndBegin(item, token);

            return WorkHandlerResult.Completed;
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler, LongLease);
        await written.Task.WaitAsync(cancellationToken);

        try
        {
            if (reclaimed)
            {
                await ReclaimAsync(queue, cancellationToken);
            }
        }
        finally
        {
            go.TrySetResult();
        }

        WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);

        return (ended.Outcome, await CountRowsAsync(table, enqueued.ItemId, cancellationToken));
    }

    // Runs sql on the attempt's connection, in its transaction.
    protected static async Task ExecuteAsync(WorkTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using DbCommand command = transaction.Connection.CreateCommand();
        command.Transaction = transaction.DbTransaction;
        command.CommandText = sql;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // A queue of a name of its own with the handler's transaction on, whose retries wait RetryDelay.
    private static WorkQueue CreateQueue(WorkShapeEnum shape, int attemptLimit = 10, bool scoped = false)
    {
        var options = new WorkQueueOptions
        {
            HandleInTransaction = true,
            AttemptLimit = attemptLimit,
            Scoped = scoped,
            RetryDelay = RetryDelay,
        };

        return ConformanceDatabase.CreateQueue(shape, options);
    }

    // A handler that writes its row through the attempt's transaction, reports its item, and returns the result that the
    // case releases.
    private static DelegateHandler WritingHandler(
        string table,
        TaskCompletionSource<WorkItem> written,
        TaskCompletionSource<WorkHandlerResult> release)
    {
        return new DelegateHandler(async (item, token) =>
        {
            await WriteRowAsync(table, item, token);
            written.TrySetResult(item);

            return await release.Task;
        });
    }

    // Runs a worker of the queue until its first attempt ended, with a handler that writes its row through the attempt's
    // transaction and then does what end does, and stops it.
    private static async Task<WorkAttemptEndedEventArgs> RunOneAttemptAsync(
        IWorkStore store,
        WorkQueue queue,
        string table,
        Func<WorkItem, CancellationToken, Task<WorkHandlerResult>> end,
        CancellationToken cancellationToken)
    {
        var handler = new DelegateHandler(async (item, token) =>
        {
            await WriteRowAsync(table, item, token);

            return await end(item, token);
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);

        return await worker.NextAttemptEndedAsync(cancellationToken);
    }

    // Writes the attempt's row of the item into table through the attempt's transaction.
    private static async Task WriteRowAsync(string table, WorkItem item, CancellationToken cancellationToken)
    {
        WorkTransaction transaction = item.Transaction!;
        await using DbCommand insert = transaction.Connection.CreateCommand();
        insert.Transaction = transaction.DbTransaction;
        insert.CommandText = $"INSERT INTO {table} (row_key, item_id) VALUES (@row_key, @item_id)";
        AddParameter(insert, "@row_key", $"{item.Id}-{item.Attempt}");
        AddParameter(insert, "@item_id", item.Id);

        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    // An application table of the case's own, empty.
    protected async Task<string> CreateTableAsync(CancellationToken cancellationToken)
    {
        string table = "conformance_row_" + Guid.NewGuid().ToString("N");
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand create = connection.CreateCommand();
        create.CommandText = $"CREATE TABLE {table} (row_key varchar(100) NOT NULL PRIMARY KEY, item_id bigint NOT NULL)";

        await create.ExecuteNonQueryAsync(cancellationToken);

        return table;
    }

    // Ends the lease of the queue's held item by the database's clock, past LongLease, and claims the item through
    // another store, as another worker would.
    private async Task<WorkClaim> ReclaimAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        await _database.MoveClockAsync(queue, LongLease.LeaseDuration + TimeSpan.FromSeconds(1), cancellationToken);

        return Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // The item is held by taken, whose heartbeat renews it, and taken holds its scope: no other item of the scope is
    // claimed.
    private async Task AssertHeldByAsync(
        IWorkStore store,
        WorkQueue queue,
        WorkClaim taken,
        string scope,
        CancellationToken cancellationToken)
    {
        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([taken], ConformanceDatabase.Lease, cancellationToken);
        Assert.Same(taken, Assert.Single(heartbeat.Renewed));

        await _database.EnqueueCommittedAsync(store, queue, "invoice-8", scope, cancellationToken);
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(store, queue, cancellationToken));
    }

    // The statements of a counting store's worker of the queue as the handler of its one item starts and as the attempt
    // ends; with a table, the handler writes its row there through the attempt's transaction.
    private async Task<(int AtHandler, int AtEnd)> CountOneItemAsync(WorkQueue queue, string? table, CancellationToken cancellationToken)
    {
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "invoice-7", null, cancellationToken);
        var statements = new StatementCount();
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var atHandler = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var atEnd = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            atHandler.TrySetResult(statements.Value);

            if (table is not null)
            {
                await WriteRowAsync(table, item, token);
            }

            return WorkHandlerResult.Completed;
        });
        var worker = new WorkWorker(client, queue, handler);
        worker.AttemptEnded += (_, _) => atEnd.TrySetResult(statements.Value);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        int end = await atEnd.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        return (await atHandler.Task, end);
    }

    // The statements that a counting store's worker of the queue sent once it waits for its idle bound.
    private async Task<int> CountIdleAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var options = new WorkWorkerOptions();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);

        return statements.Value;
    }

    // The rows of the item in table, as another connection sees them: only what has committed.
    private async Task<int> CountRowsAsync(string table, long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = $"SELECT COUNT(*) FROM {table} WHERE item_id = @item_id";
        AddParameter(read, "@item_id", itemId);

        return Convert.ToInt32(await read.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    // The state, the attempts and the reason of the item, as another connection sees them; null once it is deleted.
    private async Task<(int State, int Attempts, string? Reason)?> ReadItemAsync(long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT state, attempts, reason FROM moltaro_work_item WHERE id = @id";
        AddParameter(read, "@id", itemId);
        await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (
            Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    // The fence of the item, as another connection sees it.
    private async Task<long> ReadFenceAsync(long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT fence FROM moltaro_work_item WHERE id = @id";
        AddParameter(read, "@id", itemId);

        return Convert.ToInt64(await read.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }
}
