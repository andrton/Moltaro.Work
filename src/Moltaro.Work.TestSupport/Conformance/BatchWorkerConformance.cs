using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The worker over a batch handler on a real database (R4, R7 and R8 of Epic 4, and the remarks of WorkWorker.RunAsync):
// a batch of any size and any mix of results costs the claim of a single item and one outcome command, and one
// heartbeat command per interval; a claim of the batch that another store took cancels the call, and the worker
// writes a completion and releases the batch's other claims, their attempts given back; a stop releases the batch and
// hands the signal on once; a claim whose own lease ended cancels the call, and the failure counts the attempt of
// every item; and a claim of a scoped queue takes one item per scope into its batch.
//
// A case gives the signal host and the client one FakeClock and moves it only once the worker has armed the timer it
// waits for, as WorkerConformance does. Its worker has the default lease of 30 seconds and heartbeat interval of 10.
public abstract class BatchWorkerConformance
{
    private readonly ConformanceDatabase _database;

    protected BatchWorkerConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // One lane of a batch as large as the queue's items, so that the claim fills it, as the claim of one item fills the
    // lane of a worker over a handler of one item: both send the same statements until the call. Between the call and
    // the attempts' ends the batch sends its outcome command alone. The results take turns.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task A_batch_of_any_size_and_any_mix_of_results_costs_one_claim_and_one_outcome_command(int count)
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue single = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore enqueuing = _database.CreateStore();
        await _database.EnqueueCommittedAsync(enqueuing, single, "line-1", null, cancellationToken);

        for (int line = 1; line <= count; line++)
        {
            await _database.EnqueueCommittedAsync(enqueuing, queue, $"line-{line}", null, cancellationToken);
        }

        WorkHandlerResult[] results =
        [
            .. Enumerable.Range(0, count).Select(index => (index % 4) switch
            {
                0 => WorkHandlerResult.Completed,
                1 => WorkHandlerResult.Retry("The order is locked."),
                2 => WorkHandlerResult.Defer(TimeSpan.FromMinutes(1)),
                _ => WorkHandlerResult.GiveUp("The order is gone."),
            }),
        ];
        WorkAttemptOutcomeEnum[] expected =
        [
            .. Enumerable.Range(0, count).Select(index => (index % 4) switch
            {
                0 => WorkAttemptOutcomeEnum.Completed,
                1 => WorkAttemptOutcomeEnum.Retried,
                2 => WorkAttemptOutcomeEnum.Deferred,
                _ => WorkAttemptOutcomeEnum.Dead,
            }),
        ];

        (int singleAtCall, int singleAtEnd, _) = await CountAsync(
            single,
            1,
            (client, atCall, statements) => new WorkWorker(client, single, new DelegateHandler((_, _) =>
            {
                atCall.TrySetResult(statements.Value);

                return Task.FromResult(WorkHandlerResult.Completed);
            })),
            cancellationToken);
        (int atCall, int atEnd, IReadOnlyList<WorkAttemptEndedEventArgs> ended) = await CountAsync(
            queue,
            count,
            (client, atCall, statements) => new WorkWorker(
                client,
                queue,
                new DelegateBatchHandler((_, _) =>
                {
                    atCall.TrySetResult(statements.Value);

                    return Task.FromResult<IReadOnlyList<WorkHandlerResult>>(results);
                }),
                new WorkWorkerOptions { BatchSize = count }),
            cancellationToken);

        Assert.Equal(singleAtCall, atCall);
        Assert.Equal(1, singleAtEnd - singleAtCall);
        Assert.Equal(1, atEnd - atCall);
        Assert.Equal(expected, ended.Select(attempt => attempt.Outcome));
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_leases_of_a_batch_of_50_are_renewed_by_one_heartbeat_command_per_interval()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await EnqueueLinesAsync(queue, 50, cancellationToken);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var called = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<WorkHandlerResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler((_, _) =>
        {
            called.TrySetResult(statements.Value);

            return release.Task;
        });
        var options = new WorkWorkerOptions { BatchSize = 50 };
        TimeSpan beat = options.HeartbeatInterval;

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            int atCall = await called.Task.WaitAsync(cancellationToken);

            for (int heartbeat = 1; heartbeat <= 2; heartbeat++)
            {
                await clock.WaitForTimersAsync(1, start + (beat * heartbeat), cancellationToken);
                Assert.Equal(atCall + heartbeat - 1, statements.Value);
                clock.Advance(beat);
            }

            // The timer of the next heartbeat is armed once the second heartbeat was sent.
            await clock.WaitForTimersAsync(1, start + (beat * 3), cancellationToken);
            Assert.Equal(atCall + 2, statements.Value);
        }
        finally
        {
            release.TrySetResult([.. Enumerable.Repeat(WorkHandlerResult.Completed, 50)]);
        }

        for (int line = 1; line <= 50; line++)
        {
            Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        }
    }

    // Another store takes the second item over while the call runs: the case releases it with the worker's claim, which
    // it makes from the item that the call got and the fence that the item's row holds, and claims it. The heartbeat
    // after it refuses that claim, which cancels the call; the handler then returns Completed and two retries. The
    // worker completes the first item, its write of the second is refused, and it releases the third with its attempt
    // given back, so that its next claim takes the third item as attempt 1 again.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_claim_of_a_batch_that_another_store_took_cancels_the_call_and_the_other_claims_are_released_but_a_completion()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await EnqueueLinesAsync(queue, 3, cancellationToken);
        IWorkStore other = _database.CreateStore();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        Channel<IReadOnlyList<WorkItem>> calls = Channel.CreateUnbounded<IReadOnlyList<WorkItem>>();
        var handler = new DelegateBatchHandler(async (items, token) =>
        {
            calls.Writer.TryWrite(items);

            if (items.Count == 1)
            {
                return [WorkHandlerResult.Completed];
            }

            await WaitForCancellationAsync(token);

            return [WorkHandlerResult.Completed, WorkHandlerResult.Retry(), WorkHandlerResult.Retry()];
        });
        var options = new WorkWorkerOptions { BatchSize = 3 };

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        IReadOnlyList<WorkItem> items = await calls.Reader.ReadAsync(cancellationToken);
        Assert.Equal(["line-1", "line-2", "line-3"], items.Select(item => item.Key));

        var held = new WorkClaim(items[1], await ReadFenceAsync(items[1].Id, cancellationToken));
        Assert.True(await other.ReleaseAsync(null, held, TimeSpan.Zero, cancellationToken));
        WorkClaim taken = Assert.Single((await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(items[1].Id, taken.Item.Id);

        await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
        clock.Advance(options.HeartbeatInterval);
        Dictionary<string, WorkAttemptOutcomeEnum> outcomes = await ReadOutcomesAsync(worker, 3, cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, outcomes["line-1"]);
        Assert.Equal(WorkAttemptOutcomeEnum.Refused, outcomes["line-2"]);
        Assert.Equal(WorkAttemptOutcomeEnum.Released, outcomes["line-3"]);

        WorkItem again = Assert.Single(await calls.Reader.ReadAsync(cancellationToken));
        Assert.Equal(items[2].Id, again.Id);
        Assert.Equal(1, again.Attempt);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);

        // The completed items are deleted, and the new holder keeps its claim.
        Assert.Same(taken, Assert.Single((await other.HeartbeatAsync([taken], ConformanceDatabase.Lease, cancellationToken)).Renewed));
        Assert.False(await ConformanceDatabase.ClaimsAnyAsync(other, queue, cancellationToken));
    }

    // The handler throws once its token is cancelled, as a handler that awaits with its token does: at the stop the
    // worker releases every item of the batch, with its attempt given back, and hands the signal on once.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_stop_releases_the_batch_with_the_attempts_given_back_and_hands_the_signal_on_once()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await EnqueueLinesAsync(queue, 3, cancellationToken);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            called.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);

            throw new UnreachableException();
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler, new WorkWorkerOptions { BatchSize = 3 });
        await called.Task.WaitAsync(cancellationToken);
        long before = sets.Value;

        await worker.StopAsync().WaitAsync(cancellationToken);
        Dictionary<string, WorkAttemptOutcomeEnum> outcomes = await ReadOutcomesAsync(worker, 3, cancellationToken);

        Assert.All(outcomes.Values, outcome => Assert.Equal(WorkAttemptOutcomeEnum.Released, outcome));
        await sets.WaitForAsync(before + 1, cancellationToken);
        Assert.Equal(before + 1, sets.Value);

        IReadOnlyList<WorkClaim> again = await ConformanceDatabase.ClaimBatchAsync(_database.CreateStore(), queue, 3, cancellationToken);
        Assert.All(again, claim => Assert.Equal(1, claim.Item.Attempt));
    }

    // A caller's transaction enqueues the second item's key, which marks the held item and locks its row: the heartbeats
    // renew the first lease and leave the second, which another transaction locks, neither renewed nor refused. The
    // second lease ends at 30 seconds, by the worker's clock, which cancels the call; the handler throws, and the
    // failure counts the attempt of both items. Their outcome command waits for the caller's lock, and the case rolls
    // the caller's transaction back once it does.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_claim_whose_own_lease_ended_cancels_the_call_and_the_failure_counts_the_attempt_of_every_item()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await EnqueueLinesAsync(queue, 2, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(), signals, clock);
        var failure = new InvalidOperationException("The order is locked.");
        var called = new TaskCompletionSource<IReadOnlyList<WorkItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (items, token) =>
        {
            called.TrySetResult(items);
            await WaitForCancellationAsync(token);

            throw failure;
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler, new WorkWorkerOptions { BatchSize = 2 });
        IReadOnlyList<WorkItem> items = await called.Task.WaitAsync(cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "line-2", null, null, null, cancellationToken);

            foreach (int seconds in new[] { 10, 20 })
            {
                await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(seconds), cancellationToken);
                clock.Advance(TimeSpan.FromSeconds(10));
            }

            // The heartbeat at 20 was handled once the next one is armed; the lease of the second item ends with it.
            await clock.WaitForTimersAsync(2, start + TimeSpan.FromSeconds(30), cancellationToken);
            clock.Advance(TimeSpan.FromSeconds(10));
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
        }

        for (int line = 1; line <= 2; line++)
        {
            WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);
            Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
            Assert.Same(failure, ended.Exception);
        }

        foreach (WorkItem item in items)
        {
            Assert.Equal((1, 1), await ReadStateAsync(item.Id, cancellationToken));
        }
    }

    // Two items of order-a, one of order-b and one without a scope: the first batch takes the first of order-a, the
    // item of order-b and the one without a scope, and the second of order-a comes in the next batch, once the first
    // batch's outcome ended its scope's hold.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_claim_of_a_scoped_queue_takes_one_item_per_scope_into_its_batch()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "a-1", "order-a", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "a-2", "order-a", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "b-1", "order-b", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "c-1", null, cancellationToken);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        Channel<string[]> batches = Channel.CreateUnbounded<string[]>();
        var handler = new DelegateBatchHandler((items, _) =>
        {
            batches.Writer.TryWrite([.. items.Select(item => item.Key!)]);

            return Task.FromResult<IReadOnlyList<WorkHandlerResult>>([.. items.Select(_ => WorkHandlerResult.Completed)]);
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler, new WorkWorkerOptions { BatchSize = 10 });

        Assert.Equal(["a-1", "b-1", "c-1"], await batches.Reader.ReadAsync(cancellationToken));
        Assert.Equal(["a-2"], await batches.Reader.ReadAsync(cancellationToken));
    }

    // Enqueues line-1 to line-count, in that order, so that a claim takes them in that order.
    private async Task EnqueueLinesAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        IWorkStore store = _database.CreateStore();

        for (int line = 1; line <= count; line++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"line-{line}", null, cancellationToken);
        }
    }

    // The statements of the worker that create makes over a counting store of the queue, as its handler is called and as
    // the last of count attempts ended, with the attempts in the order they ended. The worker raises AttemptEnded on its
    // loop, one at a time, so the count of the ends needs no lock.
    private async Task<(int AtCall, int AtEnd, IReadOnlyList<WorkAttemptEndedEventArgs> Ended)> CountAsync(
        WorkQueue queue,
        int count,
        Func<WorkClient, TaskCompletionSource<int>, StatementCount, WorkWorker> create,
        CancellationToken cancellationToken)
    {
        var statements = new StatementCount();
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var atCall = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var atEnd = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new List<WorkAttemptEndedEventArgs>();
        WorkWorker worker = create(client, atCall, statements);
        worker.AttemptEnded += (_, attempt) =>
        {
            ended.Add(attempt);

            if (ended.Count == count)
            {
                atEnd.TrySetResult(statements.Value);
            }
        };
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);

        try
        {
            int end = await atEnd.Task.WaitAsync(cancellationToken);

            return (await atCall.Task, end, ended);
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(cancellationToken);
        }
    }

    // The outcomes of the next count attempts that the worker reported, by the key of each item.
    private static async Task<Dictionary<string, WorkAttemptOutcomeEnum>> ReadOutcomesAsync(
        ConformanceWorker worker,
        int count,
        CancellationToken cancellationToken)
    {
        var outcomes = new Dictionary<string, WorkAttemptOutcomeEnum>();

        for (int attempt = 1; attempt <= count; attempt++)
        {
            WorkAttemptEndedEventArgs ended = await worker.NextAttemptEndedAsync(cancellationToken);
            outcomes.Add(ended.Item.Key!, ended.Outcome);
        }

        return outcomes;
    }

    // Completes once the token is cancelled, without throwing, so that a handler goes on to return its results.
    private static Task WaitForCancellationAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => cancelled.TrySetResult());

        return cancelled.Task;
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

    // The state and the attempts of the item, as another connection sees them.
    private async Task<(int State, int Attempts)> ReadStateAsync(long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT state, attempts FROM moltaro_work_item WHERE id = @id";
        AddParameter(read, "@id", itemId);
        await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
        Assert.True(await reader.ReadAsync(cancellationToken));

        return (
            Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture));
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
