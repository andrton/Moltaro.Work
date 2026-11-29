using Moltaro.Signals;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// A handler's token is cancelled once the worker counts its lease as lost by its client's clock (rule 6, LeasePolicy),
// while its heartbeats fail or neither renew nor refuse its claim: the worker cannot tell whether the lease still holds,
// and another worker may claim the item once it ended. The lease is 30 seconds, a heartbeat is due every 10 and one
// that failed is tried again after 5, so the lease counts as lost 30 seconds after the claim was sent.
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

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_handler_whose_heartbeats_fail_has_its_token_cancelled_once_its_lease_counts_as_lost()
    {
        var store = new HandOutWorkStore { HeartbeatException = new UnreachableDatabaseException() };

        await AssertCancelledOnceTheLeaseCountsAsLostAsync(store);
    }

    // As when another transaction keeps the item's row locked, which the heartbeat skips.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_handler_whose_heartbeats_neither_renew_nor_refuse_its_claim_has_its_token_cancelled_once_its_lease_counts_as_lost()
    {
        var store = new HandOutWorkStore { HeartbeatSkipsLocked = true };

        await AssertCancelledOnceTheLeaseCountsAsLostAsync(store);
    }

    // Moves the clock five seconds at a time, each time once the worker has armed its next heartbeat, and checks that the
    // token is cancelled only when the lease's end is reached.
    private static async Task AssertCancelledOnceTheLeaseCountsAsLostAsync(HandOutWorkStore store)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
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
}
