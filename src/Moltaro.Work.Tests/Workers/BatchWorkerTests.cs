using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// A worker over a batch handler (decision D18 of the concept, the remarks of WorkWorker.RunAsync, IWorkBatchHandler and
// WorkWorkerOptions.BatchSize): its constructor refuses a queue under HandleInTransaction and more than 1,000 claims
// at once, and the constructor over a handler of one item refuses a batch; a claim asks for the free lanes times the
// batch size and splits the items in claim order into batches, the last one the shorter; each result of a batch is
// written on its own, in one outcome command, while a throw or a list that does not fit the items fails every item
// with the backoff of its own attempt; an item beyond its attempt limit is given up without the handler; the call's
// token is cancelled at a refused or ended lease of the batch, at the timeout and at the stop, and the worker releases
// the batch at the stop and after a refusal before the timeout, writing a completion or a defer as such and handing the
// signal on only at the stop, once per batch; reports of dead items take one lane each; AttemptEnded and the counters
// are per item, and a failed outcome command raises Failed once. The store is a double, and the worker's FakeClock
// moves only where a case moves it.
public sealed class BatchWorkerTests : IAsyncDisposable
{
    // Three attempts, and a retry 10 seconds after the first failure, doubled after each further one.
    private static readonly WorkQueue Lines = new(
        "batch-order-lines",
        WorkShapeEnum.Log,
        new WorkQueueOptions { AttemptLimit = 3, RetryDelay = TimeSpan.FromSeconds(10) });

    private static readonly InvalidOperationException Failure = new("The order is locked.");

    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly SignalHost _signals = LoopbackSignalHost.Create();

    private readonly WorkClient _client;

    public BatchWorkerTests()
    {
        _client = new WorkClient(new RecordingWorkStore(), _signals);
    }

    public ValueTask DisposeAsync()
    {
        return _signals.DisposeAsync();
    }

    [Fact]
    public void A_batch_worker_of_a_queue_whose_HandleInTransaction_is_on_is_refused()
    {
        var queue = new WorkQueue("batch-totals", WorkShapeEnum.Coalescing, new WorkQueueOptions { HandleInTransaction = true });

        Assert.Throws<ArgumentException>("queue", () => new WorkWorker(_client, queue, CompletingAll()));
    }

    // 10 lanes of 100 items are the most, 1,000 claims in one claim and one heartbeat.
    [Fact]
    public void A_batch_worker_whose_lanes_times_its_batch_size_pass_1000_is_refused()
    {
        var most = new WorkWorkerOptions { Lanes = 10, BatchSize = 100 };
        var tooMany = new WorkWorkerOptions { Lanes = 11, BatchSize = 100 };

        _ = new WorkWorker(_client, Lines, CompletingAll(), most);

        Assert.Throws<ArgumentException>("BatchSize", () => new WorkWorker(_client, Lines, CompletingAll(), tooMany));
    }

    [Fact]
    public void A_worker_over_a_handler_of_one_item_is_refused_a_batch_size_above_1()
    {
        _ = new WorkWorker(_client, Lines, new CompletingHandler(), new WorkWorkerOptions { BatchSize = 1 });

        Assert.Throws<ArgumentException>(
            "BatchSize",
            () => new WorkWorker(_client, Lines, new CompletingHandler(), new WorkWorkerOptions { BatchSize = 2 }));
    }

    [Fact]
    public void A_batch_worker_refuses_a_null_client_queue_or_handler()
    {
        Assert.Throws<ArgumentNullException>("client", () => new WorkWorker(null!, Lines, CompletingAll()));
        Assert.Throws<ArgumentNullException>("queue", () => new WorkWorker(_client, null!, CompletingAll()));
        Assert.Throws<ArgumentNullException>("handler", () => new WorkWorker(_client, Lines, (IWorkBatchHandler)null!));
    }

    // Two lanes of three: the first claim asks for six of the seven items and makes two calls of three at once, in claim
    // order. The seventh comes in a later claim, as a batch of one.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_claim_asks_for_the_free_lanes_times_the_batch_size_and_splits_its_items_in_claim_order()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3, 4, 5, 6, 7);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var calls = Channel.CreateUnbounded<long[]>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (items, _) =>
        {
            calls.Writer.TryWrite([.. items.Select(item => item.Id)]);
            await release.Task;

            return Completed(items);
        });
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Lines, handler, new WorkWorkerOptions { Lanes = 2, BatchSize = 3 });
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        long[] first = await calls.Reader.ReadAsync(cancellationToken);
        long[] second = await calls.Reader.ReadAsync(cancellationToken);
        release.TrySetResult();
        long[] third = await calls.Reader.ReadAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal([[1L, 2L, 3L], [4L, 5L, 6L]], new[] { first, second }.OrderBy(call => call[0]));
        Assert.Equal([7L], third);
    }

    // The results of one call: a completion, a retry after the first backoff with the handler's reason, a give-up with
    // its reason and its report, and a defer with its delay, each the single write of its kind, all in one command.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Each_result_of_a_batch_is_written_on_its_own_in_one_outcome_command()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3, 4);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new DelegateBatchHandler((_, _) => Task.FromResult<IReadOnlyList<WorkHandlerResult>>(
        [
            WorkHandlerResult.Completed,
            WorkHandlerResult.Retry("The order is locked."),
            WorkHandlerResult.GiveUp("The order is gone."),
            WorkHandlerResult.Defer(TimeSpan.FromMinutes(5)),
        ]));
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, batchSize: 4);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 4, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(
            [
                new FencedWrite("complete", 1, 1, Delay: null, Reason: null, Transaction: null),
                new FencedWrite("retry", 2, 1, TimeSpan.FromSeconds(10), "The order is locked.", Transaction: null),
                new FencedWrite("give-up", 3, 1, Delay: null, "The order is gone.", Transaction: null),
                new FencedWrite("release", 4, 1, TimeSpan.FromMinutes(5), Reason: null, Transaction: null),
            ],
            store.Writes);
        Assert.Equal(1, store.OutcomeCommands);
        Assert.Equal(
            [WorkAttemptOutcomeEnum.Completed, WorkAttemptOutcomeEnum.Retried, WorkAttemptOutcomeEnum.Dead, WorkAttemptOutcomeEnum.Deferred],
            attempts.Select(attempt => attempt.Outcome));
        Assert.Equal([1L, 2L, 3L, 4L], attempts.Select(attempt => attempt.Item.Id));
    }

    // Items at their first, second and last attempt: a call that fails retries the first two with the backoff of their
    // own attempts, 10 and 20 seconds, and gives the last up, each with the failure.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData("throw")]
    [InlineData("null list")]
    [InlineData("shorter list")]
    [InlineData("longer list")]
    [InlineData("null element")]
    public async Task A_batch_that_fails_fails_every_item_with_the_backoff_of_its_own_attempt_and_gives_one_at_its_limit_up(string failure)
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.HandOut(Lines, itemId: 1, attempt: 1);
        store.HandOut(Lines, itemId: 2, attempt: 2);
        store.HandOut(Lines, itemId: 3, attempt: 3);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new DelegateBatchHandler((items, _) => failure switch
        {
            "throw" => throw Failure,
            "null list" => Task.FromResult<IReadOnlyList<WorkHandlerResult>>(null!),
            "shorter list" => Task.FromResult<IReadOnlyList<WorkHandlerResult>>([.. Completed(items).Skip(1)]),
            "longer list" => Task.FromResult<IReadOnlyList<WorkHandlerResult>>([.. Completed(items), WorkHandlerResult.Completed]),
            _ => Task.FromResult<IReadOnlyList<WorkHandlerResult>>([WorkHandlerResult.Completed, null!, WorkHandlerResult.Completed]),
        });
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, batchSize: 3);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 3, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Exception exception = Assert.Single(attempts.Select(attempt => attempt.Exception).Distinct())!;
        Assert.True(failure == "throw" ? ReferenceEquals(Failure, exception) : exception is InvalidOperationException);
        Assert.Equal(
            [WorkAttemptOutcomeEnum.Retried, WorkAttemptOutcomeEnum.Retried, WorkAttemptOutcomeEnum.Dead],
            attempts.Select(attempt => attempt.Outcome));
        Assert.Equal(
            [
                new FencedWrite("retry", 1, 1, TimeSpan.FromSeconds(10), exception.ToString(), Transaction: null),
                new FencedWrite("retry", 2, 1, TimeSpan.FromSeconds(20), exception.ToString(), Transaction: null),
                new FencedWrite("give-up", 3, 1, Delay: null, exception.ToString(), Transaction: null),
            ],
            store.Writes);
        Assert.Equal(1, store.OutcomeCommands);
    }

    // Item 1 was claimed beyond the limit of 3, after an attempt whose lease ended: the call gets item 2 alone, and one
    // command gives item 1 up and completes item 2.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_item_beyond_its_attempt_limit_is_given_up_in_the_outcome_command_without_the_handler()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.HandOut(Lines, itemId: 1, attempt: 4);
        store.HandOut(Lines, itemId: 2, attempt: 1);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var calls = new List<long[]>();
        var handler = new DelegateBatchHandler((items, _) =>
        {
            calls.Add([.. items.Select(item => item.Id)]);

            return Task.FromResult(Completed(items));
        });
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, batchSize: 2);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 2, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal([2L], Assert.Single(calls));
        Assert.Equal(["give-up", "complete"], store.Writes.Select(write => write.Name));
        Assert.Equal([1L, 2L], store.Writes.Select(write => write.ItemId));
        Assert.Contains("beyond the attempt limit of 3", store.Writes[0].Reason, StringComparison.Ordinal);
        Assert.Equal(1, store.OutcomeCommands);
        Assert.Equal([WorkAttemptOutcomeEnum.Dead, WorkAttemptOutcomeEnum.Completed], attempts.Select(attempt => attempt.Outcome));
        Assert.Null(attempts[0].Exception);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_batch_of_items_beyond_their_attempt_limit_alone_calls_no_handler()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.HandOut(Lines, itemId: 1, attempt: 4);
        store.HandOut(Lines, itemId: 2, attempt: 4);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        int calls = 0;
        var handler = new DelegateBatchHandler((items, _) =>
        {
            Interlocked.Increment(ref calls);

            return Task.FromResult(Completed(items));
        });
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, batchSize: 2);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 2, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(0, Volatile.Read(ref calls));
        Assert.Equal(["give-up", "give-up"], store.Writes.Select(write => write.Name));
        Assert.Equal(1, store.OutcomeCommands);
        Assert.All(attempts, attempt => Assert.Equal(WorkAttemptOutcomeEnum.Dead, attempt.Outcome));
    }

    // The heartbeat at 10 seconds refuses the claim of item 2, which another worker took: the call's token is cancelled,
    // and the handler returns a completion for item 1 and retries for items 2 and 3. The completion completes; item 3,
    // whose lease holds, is released with its attempt given back; item 2's own lease ended, so its retry counts, and the
    // fence refuses it.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_claim_that_a_heartbeat_refused_cancels_the_call_and_releases_the_others_while_a_completion_after_it_completes()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3);
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            started.TrySetResult();
            await WaitForCancellationAsync(token);

            return [WorkHandlerResult.Completed, WorkHandlerResult.Retry(), WorkHandlerResult.Retry()];
        });
        var options = new WorkWorkerOptions { BatchSize = 3 };
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await started.Task.WaitAsync(cancellationToken);
        store.Refuse(2);
        await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
        clock.Advance(options.HeartbeatInterval);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 3, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(
            [
                new FencedWrite("complete", 1, 1, Delay: null, Reason: null, Transaction: null),
                new FencedWrite("retry", 2, 1, TimeSpan.FromSeconds(10), "The handler asked for a retry.", Transaction: null),
                new FencedWrite("release", 3, 1, TimeSpan.Zero, Reason: null, Transaction: null),
            ],
            store.Writes);
        Assert.Equal(
            [WorkAttemptOutcomeEnum.Completed, WorkAttemptOutcomeEnum.Refused, WorkAttemptOutcomeEnum.Released],
            attempts.Select(attempt => attempt.Outcome));
    }

    // As above, with a handler that throws once its token is cancelled: items 1 and 3 are released, item 2's failure
    // counts and is refused. Nothing ends an attempt but by a release or a refusal, so no set of the signal follows,
    // neither after the releases nor at the stop: the lane that the batch freed looks instead.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_release_after_a_refusal_hands_nothing_on()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3);
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            started.TrySetResult();
            await WaitForCancellationAsync(token);

            throw Failure;
        });
        var options = new WorkWorkerOptions { BatchSize = 3 };
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await started.Task.WaitAsync(cancellationToken);
        store.Refuse(2);
        await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
        clock.Advance(options.HeartbeatInterval);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 3, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(["release", "retry", "release"], store.Writes.Select(write => write.Name));
        Assert.Equal(
            [WorkAttemptOutcomeEnum.Released, WorkAttemptOutcomeEnum.Refused, WorkAttemptOutcomeEnum.Released],
            attempts.Select(attempt => attempt.Outcome));
        Assert.Equal(0, sets.Value);
    }

    // At the stop: a completion completes and a defer defers, while a retry and a give-up are released with their
    // attempts given back.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_stop_releases_a_running_batch_but_for_a_completion_and_a_defer()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3, 4);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            started.TrySetResult();
            await WaitForCancellationAsync(token);

            return
            [
                WorkHandlerResult.Completed,
                WorkHandlerResult.Defer(TimeSpan.FromMinutes(1)),
                WorkHandlerResult.Retry(),
                WorkHandlerResult.GiveUp("The order is gone."),
            ];
        });
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, batchSize: 4);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await started.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 4, cancellationToken);

        Assert.Equal(
            [
                new FencedWrite("complete", 1, 1, Delay: null, Reason: null, Transaction: null),
                new FencedWrite("release", 2, 1, TimeSpan.FromMinutes(1), Reason: null, Transaction: null),
                new FencedWrite("release", 3, 1, TimeSpan.Zero, Reason: null, Transaction: null),
                new FencedWrite("release", 4, 1, TimeSpan.Zero, Reason: null, Transaction: null),
            ],
            store.Writes);
        Assert.Equal(
            [
                WorkAttemptOutcomeEnum.Completed,
                WorkAttemptOutcomeEnum.Deferred,
                WorkAttemptOutcomeEnum.Released,
                WorkAttemptOutcomeEnum.Released,
            ],
            attempts.Select(attempt => attempt.Outcome));
    }

    // Two lanes of two run two batches, whose handlers throw at the stop: four items are released, and the signal is set
    // once per batch.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_stop_hands_the_signal_on_once_per_batch_it_released()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3, 4);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        int running = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref running) == 2)
            {
                bothStarted.TrySetResult();
            }

            await WaitForCancellationAsync(token);

            throw Failure;
        });
        var options = new WorkWorkerOptions { Lanes = 2, BatchSize = 2 };
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await bothStarted.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 4, cancellationToken);

        Assert.All(attempts, attempt => Assert.Equal(WorkAttemptOutcomeEnum.Released, attempt.Outcome));
        Assert.Equal(2, sets.Value);
    }

    // The heartbeats skip item 2, whose row another transaction locks, so its lease ends 30 seconds after the claim
    // while the others are renewed. That cancels the call, and nothing releases: the handler's throw counts the attempt
    // of every item.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_lease_of_a_batch_that_ended_cancels_the_call_and_a_throw_then_counts_the_attempt_of_every_item()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3);
        store.Lock(2);
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            started.TrySetResult();
            await WaitForCancellationAsync(token);
            cancelled.TrySetResult();

            throw Failure;
        });
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, batchSize: 3);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await started.Task.WaitAsync(cancellationToken);

        foreach (int seconds in new[] { 10, 20 })
        {
            DateTimeOffset heartbeatAt = start + TimeSpan.FromSeconds(seconds);
            await clock.WaitForTimersAsync(1, heartbeatAt, cancellationToken);
            clock.Advance(heartbeatAt - clock.GetUtcNow());
        }

        // The heartbeat at 20 was handled once the next one is armed; the lease of item 2 ends with it, at 30.
        await clock.WaitForTimersAsync(2, start + TimeSpan.FromSeconds(30), cancellationToken);
        Assert.False(cancelled.Task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(10));
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 3, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.All(attempts, attempt => Assert.Equal(WorkAttemptOutcomeEnum.Retried, attempt.Outcome));
        Assert.All(attempts, attempt => Assert.Same(Failure, attempt.Exception));
        Assert.Equal(["retry", "retry", "retry"], store.Writes.Select(write => write.Name));
    }

    // The attempt timeout bounds the whole call: at 5 seconds the token is cancelled, and the throw after it counts the
    // attempt of each item, recorded as the timeout.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task After_the_attempt_timeout_every_result_counts_and_a_throw_is_recorded_as_the_timeout()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2);
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            started.TrySetResult();
            await WaitForCancellationAsync(token);

            throw Failure;
        });
        var options = new WorkWorkerOptions { BatchSize = 2, AttemptTimeout = TimeSpan.FromSeconds(5) };
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await started.Task.WaitAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.AttemptTimeout, cancellationToken);
        clock.Advance(options.AttemptTimeout);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 2, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.All(attempts, attempt => Assert.Equal(WorkAttemptOutcomeEnum.Retried, attempt.Outcome));
        Assert.All(attempts, attempt => Assert.Same(Failure, Assert.IsType<TimeoutException>(attempt.Exception).InnerException));
        Assert.Equal(["retry", "retry"], store.Writes.Select(write => write.Name));
    }

    // A handler that ignores its token: the heartbeat at 10 refuses the claim of item 2, the attempt timeout passes at
    // 15, and only then the handler throws. The refusal came before the timeout, so items 1 and 3 are still released,
    // and item 2's failure counts.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_refusal_before_the_timeout_releases_the_others_also_when_the_handler_ends_after_the_timeout()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3);
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateBatchHandler(async (_, token) =>
        {
            token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await release.Task;

            throw Failure;
        });
        var options = new WorkWorkerOptions { BatchSize = 3, AttemptTimeout = TimeSpan.FromSeconds(15) };
        (WorkWorker worker, Channel<WorkAttemptEndedEventArgs> ended) = CreateWorker(store, signals, clock, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await started.Task.WaitAsync(cancellationToken);
        store.Refuse(2);
        await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
        clock.Advance(options.HeartbeatInterval);
        await cancelled.Task.WaitAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.AttemptTimeout, cancellationToken);
        clock.Advance(options.AttemptTimeout - options.HeartbeatInterval);
        release.TrySetResult();
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 3, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(["release", "retry", "release"], store.Writes.Select(write => write.Name));
        Assert.Equal(
            [WorkAttemptOutcomeEnum.Released, WorkAttemptOutcomeEnum.Refused, WorkAttemptOutcomeEnum.Released],
            attempts.Select(attempt => attempt.Outcome));
    }

    // One lane of three and two pending reports: a take asks for one report, a lane's worth, so the second report is
    // called only after a later take.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_batch_worker_takes_one_report_of_a_dead_item_per_free_lane()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.AddReport(Lines, itemId: 7, "The order is gone.");
        store.AddReport(Lines, itemId: 8, "The order is gone.");
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var reports = Channel.CreateUnbounded<(long ItemId, int Takes)>();
        var handler = new DelegateBatchHandler(
            (items, _) => Task.FromResult(Completed(items)),
            (item, _, _) =>
            {
                reports.Writer.TryWrite((item.Id, store.Takes));

                return Task.CompletedTask;
            });
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Lines, handler, new WorkWorkerOptions { BatchSize = 3 });
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        (long ItemId, int Takes) first = await reports.Reader.ReadAsync(cancellationToken);
        (long ItemId, int Takes) second = await reports.Reader.ReadAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal([7L, 8L], [first.ItemId, second.ItemId]);
        Assert.True(second.Takes > first.Takes);
    }

    // One call of three items: AttemptEnded comes once per item, and each counter counts each item.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_batch_raises_AttemptEnded_for_each_item_and_each_counter_counts_each_item()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var queue = new WorkQueue("batch-counted-order-lines", WorkShapeEnum.Log);
        (HandOutWorkStore store, FakeClock clock) = CreateStore(queue, 1, 2, 3);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new DelegateBatchHandler((_, _) => Task.FromResult<IReadOnlyList<WorkHandlerResult>>(
            [WorkHandlerResult.Completed, WorkHandlerResult.Completed, WorkHandlerResult.Retry()]));
        var counted = new Dictionary<string, List<long>>();
        using MeterListener listener = StartCounters(queue, counted);
        var worker = new WorkWorker(new WorkClient(store, signals, clock), queue, handler, new WorkWorkerOptions { BatchSize = 3 });
        var ended = Channel.CreateUnbounded<WorkAttemptEndedEventArgs>();
        worker.AttemptEnded += (_, attempt) => ended.Writer.TryWrite(attempt);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkAttemptEndedEventArgs[] attempts = await ReadEndedAsync(ended, 3, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal([1L, 2L, 3L], attempts.Select(attempt => attempt.Item.Id));

        lock (counted)
        {
            Assert.Equal([3L], counted["moltaro.work.claims"]);
            Assert.Equal([1L, 1L], counted["moltaro.work.completions"]);
            Assert.Equal([1L], counted["moltaro.work.retries"]);
        }
    }

    // The outcome command fails: Failed is raised once for the batch, no AttemptEnded, and the worker waits its failure
    // delay before its next pass.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_failed_outcome_command_raises_Failed_once_and_no_AttemptEnded()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        (HandOutWorkStore store, FakeClock clock) = CreateStore(Lines, 1, 2, 3);
        var failure = new UnreachableDatabaseException();
        store.OutcomesException = failure;
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var options = new WorkWorkerOptions { BatchSize = 3 };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Lines, CompletingAll(), options);
        var failures = Channel.CreateUnbounded<WorkWorkerFailedEventArgs>();
        int attempts = 0;
        worker.Failed += (_, failed) => failures.Writer.TryWrite(failed);
        worker.AttemptEnded += (_, _) => Interlocked.Increment(ref attempts);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkWorkerFailedEventArgs failed = await failures.Reader.ReadAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, clock.GetUtcNow() + options.FailureDelay, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Same(failure, failed.Exception);
        Assert.Null(failed.Item);
        Assert.False(failures.Reader.TryRead(out _));
        Assert.Equal(0, Volatile.Read(ref attempts));
        Assert.Equal(1, store.OutcomeCommands);
    }

    // A handler that completes every item of its batch.
    private static DelegateBatchHandler CompletingAll()
    {
        return new DelegateBatchHandler((items, _) => Task.FromResult(Completed(items)));
    }

    private static IReadOnlyList<WorkHandlerResult> Completed(IReadOnlyList<WorkItem> items)
    {
        return [.. items.Select(_ => WorkHandlerResult.Completed)];
    }

    // A store that hands out the items of queue with these ids, each at its first attempt, and its clock.
    private static (HandOutWorkStore Store, FakeClock Clock) CreateStore(WorkQueue queue, params long[] itemIds)
    {
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };

        foreach (long itemId in itemIds)
        {
            store.HandOut(queue, itemId);
        }

        return (store, clock);
    }

    // A worker of Lines over the handler with one lane and the batch size, whose AttemptEnded a case reads in order.
    private static (WorkWorker Worker, Channel<WorkAttemptEndedEventArgs> Ended) CreateWorker(
        HandOutWorkStore store,
        SignalHost signals,
        FakeClock clock,
        IWorkBatchHandler handler,
        int batchSize)
    {
        return CreateWorker(store, signals, clock, handler, new WorkWorkerOptions { BatchSize = batchSize });
    }

    private static (WorkWorker Worker, Channel<WorkAttemptEndedEventArgs> Ended) CreateWorker(
        HandOutWorkStore store,
        SignalHost signals,
        FakeClock clock,
        IWorkBatchHandler handler,
        WorkWorkerOptions options)
    {
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Lines, handler, options);
        var ended = Channel.CreateUnbounded<WorkAttemptEndedEventArgs>();
        worker.AttemptEnded += (_, attempt) => ended.Writer.TryWrite(attempt);

        return (worker, ended);
    }

    // The next count attempts that the worker reported, in order.
    private static async Task<WorkAttemptEndedEventArgs[]> ReadEndedAsync(
        Channel<WorkAttemptEndedEventArgs> ended,
        int count,
        CancellationToken cancellationToken)
    {
        var attempts = new WorkAttemptEndedEventArgs[count];

        for (int index = 0; index < count; index++)
        {
            attempts[index] = await ended.Reader.ReadAsync(cancellationToken);
        }

        return attempts;
    }

    // Completes once the token is cancelled, as a handler that stops its work when asked to.
    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // A collector of the counters of the queue, each measurement in the order it came. The case disposes it, and reads
    // counted under its lock.
    private static MeterListener StartCounters(WorkQueue queue, Dictionary<string, List<long>> counted)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meters) =>
        {
            if (instrument.Meter.Name == WorkMetrics.MeterName)
            {
                meters.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "moltaro.work.queue" && Equals(tag.Value, queue.Name))
                {
                    lock (counted)
                    {
                        if (!counted.TryGetValue(instrument.Name, out List<long>? values))
                        {
                            values = [];
                            counted[instrument.Name] = values;
                        }

                        values.Add(measurement);
                    }
                }
            }
        });

        listener.Start();

        return listener;
    }

    private static CancellationTokenSource StartDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }
}
