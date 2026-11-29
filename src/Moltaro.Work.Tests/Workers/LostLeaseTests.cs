using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// A handler's token is cancelled once the worker counts its lease as lost by its client's clock (rule 6, LeasePolicy),
// while its heartbeats fail or neither renew nor refuse its claim: the worker cannot tell whether the lease still holds,
// and another worker may claim the item once it ended. Each attempt's own timer judges its lease at its end, so neither
// the timing of the heartbeats, a lane claimed later, a slow subscriber nor a heartbeat that hangs delays it. The lease
// is 30 seconds and a heartbeat is due every 10, so a lease that no heartbeat renews ends 30 seconds after its claim.
public sealed class LostLeaseTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static readonly WorkWorkerOptions Options = new()
    {
        LeaseDuration = TimeSpan.FromSeconds(30),
        HeartbeatInterval = TimeSpan.FromSeconds(10),
        FailureDelay = TimeSpan.FromSeconds(5),
    };

    [Fact]
    public async Task A_handler_whose_heartbeats_fail_has_its_token_cancelled_once_its_lease_counts_as_lost()
    {
        var store = new HandOutWorkStore { HeartbeatException = new UnreachableDatabaseException() };

        await AssertCancelledOnceTheLeaseCountsAsLostAsync(store);
    }

    // As when another transaction keeps the item's row locked, which the heartbeat skips.
    [Fact]
    public async Task A_handler_whose_heartbeats_neither_renew_nor_refuse_its_claim_has_its_token_cancelled_once_its_lease_counts_as_lost()
    {
        var store = new HandOutWorkStore { HeartbeatSkipsLocked = true };

        await AssertCancelledOnceTheLeaseCountsAsLostAsync(store);
    }

    // The lease ends between two tries of the failing heartbeat, which come 7 seconds apart after the first at 10: at 17,
    // at 24 and at 31, after the lease's end at 30.
    [Fact]
    public async Task A_handler_whose_heartbeats_fail_has_its_token_cancelled_at_the_lease_end_between_two_tries()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore { HeartbeatException = new UnreachableDatabaseException() };
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new CancellableHandler();
        var options = new WorkWorkerOptions { FailureDelay = TimeSpan.FromSeconds(7) };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken token = await handler.StartedAsync(7, cancellationToken);

        foreach (int seconds in new[] { 10, 17, 24 })
        {
            DateTimeOffset tryAt = start + TimeSpan.FromSeconds(seconds);
            await clock.WaitForTimersAsync(1, tryAt, cancellationToken);
            clock.Advance(tryAt - clock.GetUtcNow());
        }

        // The try at 24 was handled once the one at 31 is armed.
        DateTimeOffset leaseEnd = start + options.LeaseDuration;
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(31), cancellationToken);
        clock.Advance(leaseEnd - TimeSpan.FromTicks(1) - clock.GetUtcNow());
        Assert.False(token.IsCancellationRequested);

        clock.Advance(TimeSpan.FromTicks(1));
        await handler.CancelledAsync(7, cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // Two lanes, claimed 5 seconds apart. The heartbeats at 10, 20 and 30 renew the first and skip the second, whose row
    // another transaction locks: its lease ends 30 seconds after its own claim, at 35, while the first keeps its lease.
    [Fact]
    public async Task Of_two_attempts_claimed_apart_the_one_whose_heartbeats_skip_its_row_has_its_token_cancelled_at_its_own_lease_end()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new CancellableHandler();
        var options = new WorkWorkerOptions { Lanes = 2 };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken first = await handler.StartedAsync(7, cancellationToken);

        // With a lane free the worker waits for its signal; a set of the queue's key, as a wake does, makes it claim the
        // second item 5 seconds after the first.
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(5));
        store.HandOut(Balances, itemId: 8);
        store.Lock(8);
        await signals.SetAsync("moltaro.work.balances", cancellationToken);
        CancellationToken second = await handler.StartedAsync(8, cancellationToken);

        foreach (int seconds in new[] { 10, 20, 30 })
        {
            DateTimeOffset heartbeatAt = start + TimeSpan.FromSeconds(seconds);
            await clock.WaitForTimersAsync(1, heartbeatAt, cancellationToken);
            clock.Advance(heartbeatAt - clock.GetUtcNow());
        }

        // The heartbeat at 30 was handled once the next one is armed.
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(40), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        Assert.False(second.IsCancellationRequested);

        clock.Advance(TimeSpan.FromTicks(1));
        await handler.CancelledAsync(8, cancellationToken);
        Assert.False(first.IsCancellationRequested);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // Of two attempts claimed together, the first completes at once, and a subscriber of AttemptEnded then holds the
    // worker's loop, so that no heartbeat renews the second's lease. Its token is cancelled at the lease's end, when
    // another worker may claim the item, while the subscriber still holds the loop.
    [Fact]
    public async Task A_slow_subscriber_of_AttemptEnded_does_not_delay_the_cancellation_of_a_lease_that_ends_meanwhile()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        store.HandOut(Balances, itemId: 8);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new CancellableHandler(completingAtOnce: 7);
        var options = new WorkWorkerOptions { Lanes = 2 };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        worker.AttemptEnded += (_, ended) =>
        {
            if (ended.Item.Id == 7)
            {
                holding.TrySetResult();
                release.Wait(cancellationToken);
            }
        };
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);

        try
        {
            CancellationToken second = await handler.StartedAsync(8, cancellationToken);
            await holding.Task.WaitAsync(cancellationToken);

            clock.Advance(options.LeaseDuration - TimeSpan.FromTicks(1));
            Assert.False(second.IsCancellationRequested);

            clock.Advance(TimeSpan.FromTicks(1));
            await handler.CancelledAsync(8, cancellationToken);
            Assert.False(release.IsSet);
        }
        finally
        {
            release.Set();
        }

        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // The heartbeat at 10 waits for a connection that does not come. It ends at the lease's end, where the lease timer
    // cancels the handler; that end is no failure, so the loop goes on without reporting one, and reports the attempt's
    // end.
    [Fact]
    public async Task A_heartbeat_that_hangs_ends_at_the_lease_end_and_the_worker_goes_on()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore { HeartbeatHangs = true };
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new CancellableHandler();
        var options = new WorkWorkerOptions();
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        int failures = 0;
        var ended = new TaskCompletionSource<WorkAttemptEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Failed += (_, _) => Interlocked.Increment(ref failures);
        worker.AttemptEnded += (_, attempt) => ended.TrySetResult(attempt);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken token = await handler.StartedAsync(7, cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.HeartbeatInterval, cancellationToken);
        clock.Advance(options.HeartbeatInterval);

        // The heartbeat's deadline and the lease timer, both at the lease's end.
        await clock.WaitForTimersAsync(2, start + options.LeaseDuration, cancellationToken);
        clock.Advance(options.LeaseDuration - options.HeartbeatInterval);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await ended.Task.WaitAsync(cancellationToken)).Outcome);
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(0, Volatile.Read(ref failures));
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // One heartbeat fails, with a failure delay far above the lease. It is tried again after the heartbeat interval, at
    // 20, which renews the lease before its end at 30, so the lease is kept at that end.
    [Fact]
    public async Task A_heartbeat_that_failed_once_is_tried_again_after_the_heartbeat_interval_and_the_lease_is_kept()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new CancellableHandler();
        var options = new WorkWorkerOptions { FailureDelay = TimeSpan.FromHours(1) };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Failed += (_, _) => failed.TrySetResult();
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken token = await handler.StartedAsync(7, cancellationToken);

        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(10), cancellationToken);
        store.HeartbeatException = new UnreachableDatabaseException();
        clock.Advance(TimeSpan.FromSeconds(10));
        await failed.Task.WaitAsync(cancellationToken);
        store.HeartbeatException = null;

        // The try at 20 renews the lease, whose timer moves from 30 to 50.
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(20), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(10));
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(50), cancellationToken);

        // At the first lease's end, where a lease timer not moved would fire; the heartbeat at 30 was handled once the
        // one at 40 is armed.
        clock.Advance(TimeSpan.FromSeconds(10));
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(40), cancellationToken);
        Assert.False(token.IsCancellationRequested);

        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // Two lanes, claimed 5 seconds apart; the heartbeats renew the first and skip the second, whose row another
    // transaction locks. The heartbeat at 30 waits, as one that waits for a lock or a connection does, until its
    // deadline, the end of the second's lease at 35. That end is no failure: the next heartbeat goes at once, without the
    // second, and renews the first.
    [Fact]
    public async Task A_lease_that_ends_during_a_heartbeat_is_no_failure_and_the_next_heartbeat_renews_the_other_lease_at_once()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var handler = new CancellableHandler();
        var options = new WorkWorkerOptions { Lanes = 2 };
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        int failures = 0;
        worker.Failed += (_, _) => Interlocked.Increment(ref failures);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken first = await handler.StartedAsync(7, cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(5));
        store.HandOut(Balances, itemId: 8);
        store.Lock(8);
        await signals.SetAsync("moltaro.work.balances", cancellationToken);
        await handler.StartedAsync(8, cancellationToken);

        foreach (int seconds in new[] { 10, 20, 30 })
        {
            DateTimeOffset heartbeatAt = start + TimeSpan.FromSeconds(seconds);
            await clock.WaitForTimersAsync(1, heartbeatAt, cancellationToken);

            if (seconds == 30)
            {
                store.HangNextHeartbeat();
            }

            clock.Advance(heartbeatAt - clock.GetUtcNow());
        }

        // The heartbeat at 30 waits: its deadline and the second's lease timer, both at 35.
        await clock.WaitForTimersAsync(2, start + TimeSpan.FromSeconds(35), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(5));

        // The next heartbeat went at 35 and renewed the first, whose lease timer moves to 65.
        await clock.WaitForTimersAsync(1, start + TimeSpan.FromSeconds(65), cancellationToken);
        await handler.CancelledAsync(8, cancellationToken);
        Assert.False(first.IsCancellationRequested);
        Assert.Equal(0, Volatile.Read(ref failures));

        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // Moves the clock five seconds at a time and checks that the token is cancelled only when the lease's end is
    // reached. Each step waits until a timer of the worker is armed by that end, which the attempt's lease timer always
    // is, so the steps do not wait for the heartbeats.
    private static async Task AssertCancelledOnceTheLeaseCountsAsLostAsync(HandOutWorkStore store)
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        store.HandOut(Balances, itemId: 7);
        var clock = new FakeClock();
        DateTimeOffset leaseEnd = clock.GetUtcNow() + Options.LeaseDuration;
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, token) =>
        {
            started.TrySetResult(token);
            token.Register(() => cancelled.TrySetResult());

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
            }

            return WorkHandlerResult.Completed;
        });
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, Options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken token = await started.Task.WaitAsync(cancellationToken);

        while (clock.GetUtcNow() < leaseEnd)
        {
            await clock.WaitForTimerAsync(leaseEnd, cancellationToken);
            Assert.False(token.IsCancellationRequested);
            clock.Advance(TimeSpan.FromSeconds(5));
        }

        await cancelled.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    private static CancellationTokenSource StartDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }
}
