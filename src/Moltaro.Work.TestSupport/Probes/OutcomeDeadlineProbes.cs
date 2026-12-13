using System.Collections.Concurrent;
using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Probes;

public abstract class OutcomeDeadlineProbes
{
    private readonly ConformanceDatabase _database;

    protected OutcomeDeadlineProbes(ConformanceDatabase database)
    {
        _database = database;
    }

    // The wake for the mark went elsewhere. Its due time comes from the completion, or from the
    // claim that skips a locked key that completion saw due. Neither needs a look.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delayed_mark_runs_at_its_due_time_without_a_look_even_behind_a_locked_key(bool locked)
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore producer = _database.CreateStore();
        WorkEnqueueResult item = await _database.EnqueueCommittedAsync(producer, queue, "again", null, token);
        var clock = new FakeClock();
        TimeSpan delay = TimeSpan.FromMinutes(10);
        var options = new WorkWorkerOptions { IdleBound = delay * 2 };
        var statements = new StatementCount();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
            started.TrySetResult() ? release.Task : Task.FromResult(WorkHandlerResult.Completed));

        await using DbConnection connection = await _database.OpenConnectionAsync(token);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(token);
        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await started.Task.WaitAsync(token);
        int before = statements.Requests;
        DateTime beforeMark;

        try
        {
            beforeMark = await _database.ReadNowAsync(token);
            WorkEnqueueResult mark = await _database.EnqueueCommittedAsync(producer, queue, "again", null, delay, token);
            Assert.Equal(WorkEnqueueStatusEnum.Coalesced, mark.Status);

            if (locked)
            {
                await _database.EnqueueCommittedAsync(producer, queue, "locked", null, token);
                await producer.EnqueueAsync(transaction, queue, "locked", null, null, null, token);
            }
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
        DateTimeOffset due = clock.GetUtcNow() + delay;
        await clock.WaitForTimerAsync(due, token);
        TimeSpan elapsed = await _database.ReadNowAsync(token) - beforeMark;
        Assert.False(clock.IsTimerDueBy(due - elapsed - TimeSpan.FromMilliseconds(1)));
        Assert.Equal(locked ? 2 : 1, statements.Requests - before);
        await transaction.RollbackAsync(token);

        if (locked)
        {
            WorkClaim other = Assert.Single((await producer.ClaimAsync(queue, 1, ConformanceDatabase.Lease, token)).Claims);
            Assert.Equal("locked", other.Item.Key);
            Assert.True(await producer.CompleteAsync(null, other, token));
        }

        await _database.MoveClockAsync(queue, delay, token);
        clock.Advance(delay);
        WorkAttemptEndedEventArgs again = await worker.NextAttemptEndedAsync(token);
        Assert.Equal(item.ItemId, again.Item.Id);
        Assert.Equal(1, again.Item.Attempt);
    }

    // A take can return nothing because it dropped a stale report. While claims keep the lane full,
    // the next claim sees the live report and the next attempt must give it its turn.
    [Fact]
    public async Task A_busy_worker_takes_a_live_report_on_the_next_turn_after_dropping_a_stale_one()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult stale = await _database.EnqueueDeadAsync(store, queue, "old", token);
        await _database.MoveClockAsync(queue, TimeSpan.FromMinutes(1), token);
        WorkEnqueueResult live = await _database.EnqueueDeadAsync(store, queue, "live", token);
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, stale.ItemId, token));
        await _database.EnqueueCommittedAsync(store, queue, "second", null, token);
        await _database.EnqueueCommittedAsync(store, queue, "third", null, token);

        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var calls = new ConcurrentQueue<string>();
        var handler = new DelegateReportHandler(
            (_, _) =>
            {
                calls.Enqueue("attempt");
                return Task.FromResult(WorkHandlerResult.Completed);
            },
            (item, _, _) =>
            {
                calls.Enqueue($"report {item.Id}");
                return Task.CompletedTask;
            });

        await using var worker = ConformanceWorker.Start(new WorkClient(store, signals, clock), queue, handler);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
        }

        Assert.Equal(["attempt", "attempt", $"report {live.ItemId}", "attempt"], calls);
    }

    // The failed report became due first. The next claim finds the other report due now, but
    // completing that report still leaves the first one due at the end of its lease.
    [Fact]
    public async Task A_second_report_that_succeeds_does_not_postpone_the_first_reports_retry_until_the_idle_bound()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken token = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueDeadAsync(store, queue, "first", token);
        await _database.MoveClockAsync(queue, TimeSpan.FromMinutes(1), token);
        WorkEnqueueResult second = await _database.EnqueueDeadAsync(store, queue, "second", token);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var options = new WorkWorkerOptions();
        var secondCall = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            async (item, _, cancellationToken) =>
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 1:
                        // The second call's cancellation timer must fall later than the retry.
                        TimeSpan elapsed = TimeSpan.FromSeconds(1);
                        await _database.MoveClockAsync(queue, elapsed, cancellationToken);
                        clock.Advance(elapsed);
                        throw new InvalidOperationException("The ledger was locked.");
                    case 2:
                        secondCall.TrySetResult(item.Id);
                        break;
                    default:
                        retried.TrySetResult(item.Id);
                        break;
                }
            });

        DateTime before = await _database.ReadNowAsync(token);
        await using var worker = ConformanceWorker.Start(new WorkClient(store, signals, clock), queue, handler, options);
        Assert.Equal(first.ItemId, (await worker.NextFailureAsync(token)).Item?.Id);
        Assert.Equal(second.ItemId, await secondCall.Task.WaitAsync(token));

        DateTimeOffset retry = start + options.LeaseDuration;
        await clock.WaitForTimerAsync(retry, token);
        TimeSpan roundTrips = await _database.ReadNowAsync(token) - before;
        Assert.False(clock.IsTimerDueBy(retry - roundTrips - TimeSpan.FromMilliseconds(1)));
        TimeSpan remaining = retry - clock.GetUtcNow();
        await _database.MoveClockAsync(queue, remaining, token);
        clock.Advance(remaining);
        Assert.Equal(first.ItemId, await retried.Task.WaitAsync(token));
    }
}
