using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Threading.Channels;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The report of dead items (rule 13 of concept section 3, IWorkHandler.HandleDeadAsync, the remarks of
// IWorkStore.GiveUpAsync, TakeReportsAsync and CompleteReportAsync, and the lock order of docs/storage.md): every item
// that becomes dead, given up by its handler, at its attempt limit or at a claim beyond it, reaches HandleDeadAsync as
// last claimed, with its reason, at least once: a report that throws is taken again after its lease, and one that no
// worker completed is reported by the next worker. A take leases what it returns, and many takers never return one
// report twice within its lease; a revived item gets no report; a requeue, a revival or retention before the report
// leaves a stale report, which the next take drops, while a later death of the item is reported with the fence of its
// claim; a give-up that waits for a take dropping the stale report leaves the new report pending. The look tells when
// the next report may be taken, and a claim whether one is due, so that a report that only a busy worker's claim found
// takes its turn on the next lane that an attempt frees; a locked report costs no statement until the idle bound; a
// give-up stays one statement, a take one round trip and a completion one statement. A report holds no scope, takes a
// lane, takes turns with the items of a busy queue on it, and is cancelled at the stop, after which none is taken.
//
// A case of waiting gives the signal host and the client one FakeClock and moves it, and the database's clock, only
// once the worker has armed the timer of its wait, as WorkerConformance does.
public abstract class DeadReportsConformance
{
    private readonly ConformanceDatabase _database;

    protected DeadReportsConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // Rule 6: the holder of the last attempt died, so the next claim is beyond the attempt limit, and the worker gives
    // the item up without its handler. Its report comes once: once the worker has stopped, nothing more came, and no
    // report is pending.
    [Fact]
    public async Task An_item_dead_at_a_claim_beyond_the_attempt_limit_is_reported_once_as_last_claimed_with_the_reason_of_that_claim()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        int handled = 0;
        Channel<(WorkItem Item, string Reason)> reports = Channel.CreateUnbounded<(WorkItem Item, string Reason)>();
        var handler = new DelegateReportHandler(
            (_, _) =>
            {
                Interlocked.Increment(ref handled);

                return Task.FromResult(WorkHandlerResult.Completed);
            },
            Record(reports));

        await using (var worker = ConformanceWorker.Start(store, queue, handler))
        {
            (WorkItem item, string reason) = await reports.Reader.ReadAsync(cancellationToken);

            Assert.Equal(enqueued.ItemId, item.Id);
            Assert.Equal("invoice-7", item.Key);
            Assert.Equal(2, item.Attempt);
            Assert.Equal(
                "Attempt 2 is beyond the attempt limit of 1: the lease of the attempt before it ended without an outcome.",
                reason);
        }

        Assert.Equal(0, Volatile.Read(ref handled));
        Assert.False(reports.Reader.TryRead(out _));
        Assert.Equal(0, await CountReportsAsync(enqueued.ItemId, cancellationToken));
    }

    // A queue of one attempt: the handler gives invoice-1 up with its reason, and invoice-2 fails at its only attempt,
    // whose reason is the text of the exception.
    [Fact]
    public async Task A_give_up_by_the_handler_and_a_failure_at_the_attempt_limit_are_reported_with_their_reasons()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);
        Channel<(WorkItem Item, string Reason)> reports = Channel.CreateUnbounded<(WorkItem Item, string Reason)>();
        var handler = new DelegateReportHandler(
            (item, _) =>
            {
                if (item.Key == "invoice-1")
                {
                    return Task.FromResult(WorkHandlerResult.GiveUp("The invoice is gone."));
                }

                throw new InvalidOperationException("The ledger is locked.");
            },
            Record(reports));

        var reasons = new Dictionary<string, (int Attempt, string Reason)>();

        await using (var worker = ConformanceWorker.Start(store, queue, handler))
        {
            for (int report = 0; report < 2; report++)
            {
                (WorkItem item, string reason) = await reports.Reader.ReadAsync(cancellationToken);
                reasons.Add(item.Key!, (item.Attempt, reason));
            }
        }

        Assert.Equal((1, "The invoice is gone."), reasons["invoice-1"]);
        Assert.Equal(1, reasons["invoice-2"].Attempt);
        Assert.StartsWith(
            "System.InvalidOperationException: The ledger is locked.",
            reasons["invoice-2"].Reason,
            StringComparison.Ordinal);
    }

    // The report fails twice and then succeeds. Each failure raises Failed with the item, and the report is taken again
    // at the end of its lease from its take, which both clocks reach.
    [Fact]
    public async Task A_report_that_throws_is_taken_again_after_its_lease_until_a_call_succeeds_and_each_failure_raises_Failed_with_its_item()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        int calls = 0;
        var succeeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) <= 2)
                {
                    throw new InvalidOperationException("The ledger of dead invoices is locked.");
                }

                succeeded.TrySetResult();

                return Task.CompletedTask;
            });
        var options = new WorkWorkerOptions();

        await using (var worker = ConformanceWorker.Start(client, queue, handler, options))
        {
            for (int failure = 1; failure <= 2; failure++)
            {
                WorkWorkerFailedEventArgs failed = await worker.NextFailureAsync(cancellationToken);

                Assert.NotNull(failed.Item);
                Assert.Equal(dead.ItemId, failed.Item.Id);
                Assert.IsType<InvalidOperationException>(failed.Exception);

                // The worker waits for the end of the report's lease, which a take sent when the clock showed the
                // start, and then the end of the last lease, gave.
                await clock.WaitForTimerAsync(start + (options.LeaseDuration * failure), cancellationToken);
                Assert.Equal(failure, Volatile.Read(ref calls));
                await MoveBothClocksAsync(queue, clock, options.LeaseDuration, cancellationToken);
            }

            await succeeded.Task.WaitAsync(cancellationToken);
        }

        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.Equal(0, await CountReportsAsync(dead.ItemId, cancellationToken));
    }

    // The crash cases: the give-up of invoice-7 committed with no worker to report it, and the report of invoice-8 was
    // taken by a worker that died during its call, whose lease the database's clock then passed.
    [Fact]
    public async Task A_dead_item_whose_report_no_worker_completed_is_reported_by_the_next_worker()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult crashedInCall = await _database.EnqueueDeadAsync(store, queue, "invoice-8", cancellationToken);
        WorkDeadReport taken = Assert.Single(
            await _database.CreateStore().TakeReportsAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken));
        Assert.Equal(crashedInCall.ItemId, taken.Item.Id);
        WorkEnqueueResult neverTaken = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease, cancellationToken);
        Channel<(WorkItem Item, string Reason)> reports = Channel.CreateUnbounded<(WorkItem Item, string Reason)>();
        var handler = new DelegateReportHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed), Record(reports));

        var reportedIds = new List<long>();

        await using (var worker = ConformanceWorker.Start(store, queue, handler))
        {
            for (int report = 0; report < 2; report++)
            {
                (WorkItem item, string reason) = await reports.Reader.ReadAsync(cancellationToken);

                Assert.Equal("The item is gone.", reason);
                reportedIds.Add(item.Id);
            }
        }

        Assert.Equal(new[] { crashedInCall.ItemId, neverTaken.ItemId }.Order(), reportedIds.Order());
        Assert.Equal(0, await CountReportsAsync(crashedInCall.ItemId, cancellationToken));
        Assert.Equal(0, await CountReportsAsync(neverTaken.ItemId, cancellationToken));
    }

    // The take leases the report for 10 minutes, so that the database's clock, moved to a minute before the lease ends,
    // has not reached its end however long the case's statements take.
    [Fact]
    public async Task A_taken_report_is_not_returned_again_before_its_lease_ends_and_is_after_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan lease = TimeSpan.FromMinutes(10);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);

        WorkDeadReport report = Assert.Single(await store.TakeReportsAsync(queue, 10, lease, cancellationToken));

        Assert.Equal(dead.ItemId, report.Item.Id);
        Assert.Equal("invoice-7", report.Item.Key);
        Assert.Equal(1, report.Item.Attempt);
        Assert.Equal("The item is gone.", report.Reason);
        Assert.Empty(await TakeAsync(store, queue, cancellationToken));

        IReadOnlyList<WorkDeadReport> taken = [];

        await _database.AssertEndsAtItsWholeDurationAsync(
            queue,
            lease,
            async () =>
            {
                taken = await TakeAsync(store, queue, cancellationToken);

                return taken.Count > 0;
            },
            cancellationToken);

        WorkDeadReport again = Assert.Single(taken);
        Assert.Equal(dead.ItemId, again.Item.Id);
        Assert.Equal(report.Fence, again.Fence);
    }

    // Each taker has a store of its own, as the workers of several processes do, and takes until it finds nothing.
    [Fact]
    public async Task Many_takers_at_once_never_return_one_report_twice_within_its_lease()
    {
        const int batch = 40;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= batch; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        foreach (WorkClaim claim in await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken))
        {
            Assert.True(await store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));
        }

        List<WorkDeadReport>[] takers = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => TakeUntilNothingAsync(_database.CreateStore(), queue, cancellationToken)));

        long[] takenIds = takers.SelectMany(taken => taken).Select(report => report.Item.Id).ToArray();
        Assert.NotEmpty(takenIds);
        Assert.Equal(takenIds.Length, takenIds.Distinct().Count());
    }

    // An enqueue while the item was held marked it to run again; its give-up revives it, so it is not dead.
    [Fact]
    public async Task A_coalescing_item_revived_at_its_give_up_gets_no_report()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim given = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

        Assert.True(await store.GiveUpAsync(null, given, "The invoice is gone.", cancellationToken));

        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);
        Assert.Empty(await TakeAsync(store, queue, cancellationToken));
        Assert.Equal(0, await CountReportsAsync(given.Item.Id, cancellationToken));
    }

    // The report of the first death was taken before the requeue, and its lease then ended; the next take finds the
    // item waiting, not dead with the report's fence, and drops the report. The item dies again with the fence of its
    // new claim: the completion of the first report is refused, and the new report stays until its own completion.
    [Fact]
    public async Task A_requeued_items_report_is_dropped_by_the_next_take_and_its_next_death_is_reported_with_the_fence_of_its_claim()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, first, "The invoice is gone.", cancellationToken));
        WorkDeadReport firstReport = Assert.Single(await TakeAsync(store, queue, cancellationToken));
        Assert.Equal(first.Fence, firstReport.Fence);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, first.Item.Id, cancellationToken));
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease, cancellationToken);

        Assert.Empty(await TakeAsync(store, queue, cancellationToken));
        Assert.Equal(0, await CountReportsAsync(first.Item.Id, cancellationToken));
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);

        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.True(await store.GiveUpAsync(null, second, "The invoice is gone again.", cancellationToken));

        Assert.False(await store.CompleteReportAsync(firstReport, cancellationToken));
        Assert.Equal(1, await CountReportsAsync(first.Item.Id, cancellationToken));

        WorkDeadReport secondReport = Assert.Single(await TakeAsync(store, queue, cancellationToken));
        Assert.Equal(second.Fence, secondReport.Fence);
        Assert.Equal(1, secondReport.Item.Attempt);
        Assert.Equal("The invoice is gone again.", secondReport.Reason);
        Assert.True(await store.CompleteReportAsync(secondReport, cancellationToken));
        Assert.Equal(0, await CountReportsAsync(first.Item.Id, cancellationToken));
    }

    // A take is one round trip, which a case cannot hold between its statements, so an open transaction does what a
    // take does with a stale report: it locks the report, whose item a requeue made waiting and a new claim holds, and
    // then deletes it. The give-up of the new claim locks the item and waits for that report; once the transaction
    // commits, the give-up adds the new report.
    [Fact]
    public async Task A_give_up_that_waits_for_a_take_dropping_the_stale_report_of_its_item_leaves_the_new_report_pending()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, first, "The invoice is gone.", cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, first.Item.Id, cancellationToken));
        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Task<bool> givenUp;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ExecuteOnReportAsync(transaction, "UPDATE moltaro_work_report SET fence = fence WHERE item_id = @item_id", first.Item.Id, cancellationToken);

            givenUp = store.GiveUpAsync(null, second, "The invoice is gone again.", cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(givenUp.IsCompleted);

            await ExecuteOnReportAsync(transaction, "DELETE FROM moltaro_work_report WHERE item_id = @item_id", first.Item.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.True(await givenUp);
        WorkDeadReport report = Assert.Single(await TakeAsync(store, queue, cancellationToken));
        Assert.Equal(second.Fence, report.Fence);
        Assert.Equal("The invoice is gone again.", report.Reason);
    }

    // Retention deletes the dead item and writes nothing else; the next take finds no dead item with the report's fence.
    [Fact]
    public async Task A_report_whose_dead_item_retention_deleted_is_dropped_by_the_next_take()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.MoveClockAsync(queue, queue.DeadRetention + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 10, cancellationToken));

        Assert.Empty(await TakeAsync(store, queue, cancellationToken));

        Assert.Equal(0, await CountReportsAsync(dead.ItemId, cancellationToken));
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);
    }

    // The time is a duration from the database's now, as the time until the next claimable item is. The rest of the lease
    // is the lease less the moments between the take and the look, which both fall between the database's two times read
    // around them.
    [Fact]
    public async Task The_time_until_the_next_report_is_zero_once_one_is_due_the_rest_of_its_lease_once_taken_and_null_when_none_is_pending()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);

        await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);

        DateTime beforeTake = await _database.ReadNowAsync(cancellationToken);
        WorkDeadReport report = Assert.Single(await TakeAsync(store, queue, cancellationToken));
        TimeSpan? leased = (await store.GetNextDueAsync(queue, cancellationToken)).UntilReport;
        TimeSpan elapsed = await _database.ReadNowAsync(cancellationToken) - beforeTake;
        Assert.InRange(leased!.Value, ConformanceDatabase.Lease - elapsed - TimeSpan.FromMilliseconds(1), ConformanceDatabase.Lease);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease, cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);

        Assert.True(await store.CompleteReportAsync(report, cancellationToken));
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);
    }

    // A claim says whether a report of its queue was due at its now, as a look's UntilReport of zero says: a stale one
    // and a locked one included, a taken one not until its lease ended. It reads without a lock, so it waits for no
    // transaction that locks the report.
    [Fact]
    public async Task A_claim_says_whether_a_report_of_its_queue_was_due()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue other = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaimResult first = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);
        Assert.False(first.ReportDue);

        WorkClaim claim = Assert.Single(first.Claims);
        Assert.True(await store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));
        Assert.True((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).ReportDue);
        Assert.False((await store.ClaimAsync(other, 1, ConformanceDatabase.Lease, cancellationToken)).ReportDue);

        Assert.Single(await TakeAsync(store, queue, cancellationToken));
        Assert.False((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).ReportDue);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease, cancellationToken);
        Assert.True((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).ReportDue);

        // The requeue makes the item waiting and leaves its report stale; the claim takes the item.
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, claim.Item.Id, cancellationToken));
        WorkClaimResult requeued = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);
        Assert.Equal(claim.Item.Id, Assert.Single(requeued.Claims).Item.Id);
        Assert.True(requeued.ReportDue);

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteOnReportAsync(transaction, "UPDATE moltaro_work_report SET fence = fence WHERE item_id = @item_id", claim.Item.Id, cancellationToken);

        Assert.True((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).ReportDue);
        await transaction.RollbackAsync(cancellationToken);
    }

    // An open transaction keeps the due report's row locked, and no wake comes at its end. After a take that returns
    // nothing at once after a look that said zero, and a second look that says zero, the worker waits for its signal or
    // its idle bound, with no timer that would wake it sooner, so it sends no statement. At the idle bound it looks
    // and takes the report, which the transaction no longer locks: the look and the take are all it sent since.
    [Fact]
    public async Task A_due_report_locked_by_an_open_transaction_costs_no_statement_until_the_idle_bound()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(_database.CreateStore(), queue, "invoice-7", cancellationToken);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            (_, _, _) =>
            {
                reported.TrySetResult(statements.Value);

                return Task.CompletedTask;
            });
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteOnReportAsync(transaction, "UPDATE moltaro_work_report SET fence = fence WHERE item_id = @item_id", dead.ItemId, cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int waiting = statements.Value;

        Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));
        Assert.False(reported.Task.IsCompleted);

        await transaction.CommitAsync(cancellationToken);
        clock.Advance(options.IdleBound);

        Assert.Equal(waiting + 2, await reported.Task.WaitAsync(cancellationToken));
    }

    // As above, and while the worker waits for its idle bound an item is committed and woken, a second later by the
    // worker's clock, so that the wait after it has a deadline of its own. The item's claim fills the lane, and the lane
    // its completion frees sends no take for the report that the look found locked: it looks, and the take and the look
    // after that look are what the guard costs. Without the guard the freed lane would take first.
    [Fact]
    public async Task A_lane_that_an_attempt_frees_while_a_locked_report_waits_for_the_idle_bound_looks_before_it_takes()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(_database.CreateStore(), queue, "invoice-7", cancellationToken);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var application = new WorkClient(_database.CreateStore(), signals, clock);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            (_, _, _) => Task.CompletedTask);
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteOnReportAsync(transaction, "UPDATE moltaro_work_report SET fence = fence WHERE item_id = @item_id", dead.ItemId, cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int waiting = statements.Value;

        clock.Advance(TimeSpan.FromSeconds(1));
        await _database.CommitAndWakeAsync(application, queue, "invoice-8", cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(1) + options.IdleBound, cancellationToken);

        // The claim, the completion, the look, the take at once after it and the look after that take.
        Assert.Equal(waiting + 5, statements.Value);
    }

    // A store whose statements are counted gives up a batch, takes the reports of half of it, requeues the other half,
    // whose reports become stale, takes again, which drops them, and completes the reports it took: each give-up and
    // each completion is one statement, as the rule "Statements" of docs/storage.md fixes it, and each take one round
    // trip.
    [Fact]
    public async Task A_give_up_and_a_completion_each_cost_one_statement_per_item_and_a_take_one_round_trip()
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
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken);

        double giveUp = await ConformanceDatabase.CountPerItemAsync(
            statements,
            claims,
            claim => store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));

        int beforeTake = statements.Value;
        IReadOnlyList<WorkDeadReport> taken = await store.TakeReportsAsync(queue, batch / 2, ConformanceDatabase.Lease, cancellationToken);
        int take = statements.Value - beforeTake;
        Assert.Equal(batch / 2, taken.Count);

        foreach (WorkClaim claim in claims.Where(claim => !taken.Any(report => report.Item.Id == claim.Item.Id)))
        {
            Assert.Equal(WorkRequeueStatusEnum.Requeued, await enqueuing.RequeueAsync(queue, claim.Item.Id, cancellationToken));
        }

        int beforeStaleTake = statements.Value;
        Assert.Empty(await store.TakeReportsAsync(queue, batch, ConformanceDatabase.Lease, cancellationToken));
        int staleTake = statements.Value - beforeStaleTake;

        int beforeCompletions = statements.Value;

        foreach (WorkDeadReport report in taken)
        {
            Assert.True(await store.CompleteReportAsync(report, cancellationToken));
        }

        double completion = (double)(statements.Value - beforeCompletions) / taken.Count;

        Assert.Equal(1, giveUp);
        Assert.Equal(1, take);
        Assert.Equal(1, staleTake);
        Assert.Equal(1, completion);
    }

    // Rule 3: the idle worker of a queue whose dead item was reported sends what the idle worker of an empty queue
    // sends: until it waits, the same statements; then none before its idle bound, and one look at it.
    [Fact]
    public async Task An_idle_worker_of_a_queue_whose_dead_items_were_reported_sends_what_one_of_an_empty_queue_sends()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue empty = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue reported = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueDeadAsync(store, reported, "invoice-7", cancellationToken);
        WorkDeadReport report = Assert.Single(await TakeAsync(store, reported, cancellationToken));
        Assert.True(await store.CompleteReportAsync(report, cancellationToken));

        (int Waiting, int AfterIdleBound) ofEmpty = await CountIdleWorkerAsync(empty, cancellationToken);
        (int Waiting, int AfterIdleBound) ofReported = await CountIdleWorkerAsync(reported, cancellationToken);

        Assert.Equal(ofEmpty, ofReported);
        Assert.Equal(ofReported.Waiting + 1, ofReported.AfterIdleBound);
    }

    // One lane: the handler, which keeps the default HandleDeadAsync, gives invoice-7 up. Its report takes the lane that
    // the give-up freed before invoice-8 is claimed there, and the default completes it at once; so once invoice-8 has
    // run, no report is pending.
    [Fact]
    public async Task A_handler_without_its_own_HandleDeadAsync_leaves_no_pending_report()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult seven = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkEnqueueResult eight = await _database.EnqueueCommittedAsync(store, queue, "invoice-8", null, cancellationToken);
        var handler = new DelegateHandler((item, _) => Task.FromResult(
            item.Key == "invoice-7" ? WorkHandlerResult.GiveUp("The invoice is gone.") : WorkHandlerResult.Completed));

        await using (var worker = ConformanceWorker.Start(store, queue, handler))
        {
            WorkAttemptEndedEventArgs dead = await worker.NextAttemptEndedAsync(cancellationToken);
            Assert.Equal(seven.ItemId, dead.Item.Id);
            Assert.Equal(WorkAttemptOutcomeEnum.Dead, dead.Outcome);

            WorkAttemptEndedEventArgs completed = await worker.NextAttemptEndedAsync(cancellationToken);
            Assert.Equal(eight.ItemId, completed.Item.Id);
        }

        Assert.Equal(0, await CountReportsAsync(seven.ItemId, cancellationToken));
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilReport);
    }

    // A scoped queue: the next item of a dead item's scope is claimed while that dead item's report is taken and
    // pending.
    [Fact]
    public async Task A_taken_report_holds_no_scope()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-1", first.Item.Key);
        Assert.True(await store.GiveUpAsync(null, first, "The invoice is gone.", cancellationToken));

        WorkDeadReport report = Assert.Single(await TakeAsync(store, queue, cancellationToken));

        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-2", next.Item.Key);
        Assert.True(await store.CompleteReportAsync(report, cancellationToken));
    }

    // Two lanes: the worker's first claim takes the one claimable item, whose handler runs until the case releases it,
    // and the take after its look asks for the one lane left: of the two due reports it takes one, whose call runs
    // until the case releases it. The other report is still due, so a take of the case returns it.
    [Fact]
    public async Task A_report_takes_a_lane_so_that_a_worker_takes_no_more_reports_than_it_has_free_lanes()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueDeadAsync(store, queue, "invoice-1", cancellationToken);
        WorkEnqueueResult second = await _database.EnqueueDeadAsync(store, queue, "invoice-2", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-3", null, cancellationToken);
        var attemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportStarted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            async (_, _) =>
            {
                attemptStarted.TrySetResult();
                await release.Task;

                return WorkHandlerResult.Completed;
            },
            async (item, _, _) =>
            {
                reportStarted.TrySetResult(item.Id);
                await release.Task;
            });

        await using var worker = ConformanceWorker.Start(store, queue, handler, new WorkWorkerOptions { Lanes = 2 });

        try
        {
            await attemptStarted.Task.WaitAsync(cancellationToken);
            long takenId = await reportStarted.Task.WaitAsync(cancellationToken);

            WorkDeadReport other = Assert.Single(await TakeAsync(_database.CreateStore(), queue, cancellationToken));

            Assert.Equal(new[] { first.ItemId, second.ItemId }.Order(), new[] { takenId, other.Item.Id }.Order());
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // One lane and three due reports, and a clock that does not move: while the first report runs, thirty items become
    // claimable without a wake. The lane that the first report frees looks and claims an item; the lane that item frees
    // takes the second report, not the next item, and so on: reports and items take turns, and the due reports are not
    // left behind the stream of claims until an idle bound.
    [Fact]
    public async Task On_one_lane_due_reports_and_claimable_items_take_turns()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int dead = 1; dead <= 3; dead++)
        {
            await _database.EnqueueDeadAsync(store, queue, $"dead-{dead}", cancellationToken);
        }

        var order = new ConcurrentQueue<string>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reports = 0;
        var handler = new DelegateReportHandler(
            (item, _) =>
            {
                order.Enqueue(item.Key!);

                return Task.FromResult(WorkHandlerResult.Completed);
            },
            async (item, _, _) =>
            {
                order.Enqueue("report of " + item.Key);
                int report = Interlocked.Increment(ref reports);

                if (report == 1)
                {
                    firstReport.TrySetResult();
                    await releaseFirst.Task;
                }
                else if (report == 3)
                {
                    thirdReport.TrySetResult();
                }
            });
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);

        await using var worker = ConformanceWorker.Start(new WorkClient(store, signals, clock), queue, handler);

        try
        {
            await firstReport.Task.WaitAsync(cancellationToken);

            for (int invoice = 1; invoice <= 30; invoice++)
            {
                await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
            }
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        await thirdReport.Task.WaitAsync(cancellationToken);

        string[] first = [.. order.Take(5)];
        Assert.Equal(5, first.Length);
        Assert.StartsWith("report of dead-", first[0], StringComparison.Ordinal);
        Assert.StartsWith("invoice-", first[1], StringComparison.Ordinal);
        Assert.StartsWith("report of dead-", first[2], StringComparison.Ordinal);
        Assert.StartsWith("invoice-", first[3], StringComparison.Ordinal);
        Assert.StartsWith("report of dead-", first[4], StringComparison.Ordinal);
    }

    // One lane, three items due, a report that another store's give-up left before the worker started, and a clock that
    // does not move. The worker's first claim takes invoice-1 and says the report is due, so the lane that invoice-1
    // frees takes the report before it claims invoice-2. Without it, the claims, each finding more, would bring no look
    // that finds the report before invoice-3 ran.
    [Fact]
    public async Task A_report_due_when_the_worker_starts_takes_its_turn_after_the_first_item_while_claims_keep_the_one_lane_full()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore other = _database.CreateStore();
        await _database.EnqueueDeadAsync(other, queue, "dead-1", cancellationToken);

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(other, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        var order = new ConcurrentQueue<string>();
        var lastRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (item, _) =>
            {
                order.Enqueue(item.Key!);

                if (item.Key == "invoice-3")
                {
                    lastRan.TrySetResult();
                }

                return Task.FromResult(WorkHandlerResult.Completed);
            },
            (item, _, _) =>
            {
                order.Enqueue("report of " + item.Key);

                return Task.CompletedTask;
            });
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);

        await using var worker = ConformanceWorker.Start(new WorkClient(_database.CreateStore(), signals, clock), queue, handler);
        await lastRan.Task.WaitAsync(cancellationToken);

        Assert.Equal(["invoice-1", "report of dead-1", "invoice-2", "invoice-3"], [.. order]);
    }

    // As above, with the report left by another store's give-up while invoice-1 runs: the claim of invoice-2, on the
    // lane that invoice-1 frees, says the report is due, and the lane that invoice-2 frees takes it before it claims
    // invoice-3.
    [Fact]
    public async Task A_report_that_another_store_leaves_while_claims_keep_the_one_lane_full_takes_its_turn_after_the_next_item()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore other = _database.CreateStore();
        await _database.EnqueueCommittedAsync(other, queue, "dead-1", null, cancellationToken);
        WorkClaim dying = Assert.Single((await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(other, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        var order = new ConcurrentQueue<string>();
        var firstRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            async (item, _) =>
            {
                order.Enqueue(item.Key!);

                if (item.Key == "invoice-1")
                {
                    firstRuns.TrySetResult();
                    await givenUp.Task;
                }
                else if (item.Key == "invoice-3")
                {
                    lastRan.TrySetResult();
                }

                return WorkHandlerResult.Completed;
            },
            (item, _, _) =>
            {
                order.Enqueue("report of " + item.Key);

                return Task.CompletedTask;
            });
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);

        await using var worker = ConformanceWorker.Start(new WorkClient(_database.CreateStore(), signals, clock), queue, handler);

        try
        {
            await firstRuns.Task.WaitAsync(cancellationToken);
            Assert.True(await other.GiveUpAsync(null, dying, "The invoice is gone.", cancellationToken));
        }
        finally
        {
            givenUp.TrySetResult();
        }

        await lastRan.Task.WaitAsync(cancellationToken);

        Assert.Equal(["invoice-1", "invoice-2", "report of dead-1", "invoice-3"], [.. order]);
    }

    // One lane, four dead items whose reports keep failing, and a clock that does not move: an item is committed,
    // without a wake, while the first report runs. The lane that the report frees gives the item the first chance: at
    // most one report call starts after the commit before the item's handler does, however many reports are due.
    [Fact]
    public async Task An_item_committed_while_failing_reports_hold_the_only_lane_runs_after_at_most_one_more_report_call()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int dead = 1; dead <= 4; dead++)
        {
            await _database.EnqueueDeadAsync(store, queue, $"dead-{dead}", cancellationToken);
        }

        var order = new ConcurrentQueue<string>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var itemStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) =>
            {
                order.Enqueue("item");
                itemStarted.TrySetResult();

                return Task.FromResult(WorkHandlerResult.Completed);
            },
            async (_, _, _) =>
            {
                order.Enqueue("report");

                if (firstReport.TrySetResult())
                {
                    await releaseFirst.Task;
                }

                throw new InvalidOperationException("The alert endpoint is down.");
            });
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);

        await using var worker = ConformanceWorker.Start(new WorkClient(store, signals, clock), queue, handler);

        try
        {
            await firstReport.Task.WaitAsync(cancellationToken);
            await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
            order.Enqueue("commit");
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        await itemStarted.Task.WaitAsync(cancellationToken);

        string[] afterCommit = [.. order.SkipWhile(entry => entry != "commit").Skip(1).TakeWhile(entry => entry != "item")];
        Assert.True(afterCommit.Length <= 1, $"Report calls after the commit before the item: {afterCommit.Length}.");
    }

    // One lane and two due reports: the worker takes one, whose call ends at its token's cancellation once the case lets
    // it. The stop cancels it, and the lane it frees during the stop takes nothing. Once the run has ended, the other
    // report is due and untaken, and the cancelled one is pending, due again at the end of its lease.
    [Fact]
    public async Task A_running_report_is_cancelled_at_the_stop_and_stays_pending_and_no_report_is_taken_after_the_stop_began()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueDeadAsync(store, queue, "invoice-1", cancellationToken);
        WorkEnqueueResult second = await _database.EnqueueDeadAsync(store, queue, "invoice-2", cancellationToken);
        var started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            async (item, _, token) =>
            {
                started.TrySetResult(item.Id);
                token.Register(() => cancelled.TrySetResult());
                await release.Task;
                token.ThrowIfCancellationRequested();
            });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        long takenId = await started.Task.WaitAsync(cancellationToken);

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

        long untakenId = takenId == first.ItemId ? second.ItemId : first.ItemId;
        IWorkStore other = _database.CreateStore();
        WorkDeadReport untaken = Assert.Single(await TakeAsync(other, queue, cancellationToken));
        Assert.Equal(untakenId, untaken.Item.Id);
        Assert.True(await other.CompleteReportAsync(untaken, cancellationToken));

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease, cancellationToken);
        WorkDeadReport cancelledReport = Assert.Single(await TakeAsync(other, queue, cancellationToken));
        Assert.Equal(takenId, cancelledReport.Item.Id);
    }

    // A take of up to ten reports with the suite's lease.
    private static Task<IReadOnlyList<WorkDeadReport>> TakeAsync(IWorkStore store, WorkQueue queue, CancellationToken cancellationToken)
    {
        return store.TakeReportsAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken);
    }

    // Takes three reports at a time until a take returns nothing.
    private static async Task<List<WorkDeadReport>> TakeUntilNothingAsync(
        IWorkStore store,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        var taken = new List<WorkDeadReport>();

        while (true)
        {
            IReadOnlyList<WorkDeadReport> next = await store.TakeReportsAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken);

            if (next.Count == 0)
            {
                return taken;
            }

            taken.AddRange(next);
        }
    }

    // A report call that writes each report it is given to reports, and succeeds.
    private static Func<WorkItem, string, CancellationToken, Task> Record(Channel<(WorkItem Item, string Reason)> reports)
    {
        return (item, reason, _) =>
        {
            reports.Writer.TryWrite((item, reason));

            return Task.CompletedTask;
        };
    }

    // The statements of an idle worker of queue over a counted store of its own: those it sent until it waits for its
    // idle bound, and those it sent once it looked at the idle bound and waits again.
    private async Task<(int Waiting, int AfterIdleBound)> CountIdleWorkerAsync(WorkQueue queue, CancellationToken cancellationToken)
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
        int waiting = statements.Value;
        Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));

        clock.Advance(options.IdleBound);
        await statements.WaitForAsync(waiting + 1, cancellationToken);
        await clock.WaitForTimersAsync(1, start + (options.IdleBound * 2), cancellationToken);

        return (waiting, statements.Value);
    }

    // Moves the database's clock and the worker's forward by "by".
    private async Task MoveBothClocksAsync(WorkQueue queue, FakeClock clock, TimeSpan by, CancellationToken cancellationToken)
    {
        await _database.MoveClockAsync(queue, by, cancellationToken);
        clock.Advance(by);
    }

    // The pending reports of an item, as an application reads its tables with its own SQL, the same SQL in every
    // provider.
    private async Task<int> CountReportsAsync(long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM moltaro_work_report WHERE item_id = @item_id";
        AddItemId(read, itemId);

        return Convert.ToInt32(await read.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    // Runs a statement on the report of an item in the transaction of a case, which keeps the row locked until it ends.
    private static async Task ExecuteOnReportAsync(
        DbTransaction transaction,
        string sql,
        long itemId,
        CancellationToken cancellationToken)
    {
        await using DbCommand command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        AddItemId(command, itemId);

        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
    }

    private static void AddItemId(DbCommand command, long itemId)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = "@item_id";
        parameter.Value = itemId;
        command.Parameters.Add(parameter);
    }
}
