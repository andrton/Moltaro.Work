using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// WorkClient.WakeAsync, a wake without an enqueue: it sets the queue's signal on the key and in the group that
// WorkTransaction.WakeAsync sets after an enqueue (the remarks of WorkQueue), where a member stands for a waiting
// worker of the queue, and returns the SignalSetResult of the set. It sends nothing to the store and never waits for a
// connection.
public sealed class WakeWithoutEnqueueTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    private static readonly CancellationToken Cancelled = new(canceled: true);

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_wakes_a_waiting_worker_of_the_queue_and_reports_Applied_with_1_group()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);
        using ISignalSubscription member = signals.Subscribe("moltaro.work.balances", "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await member.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> woken = member.WaitAsync(null, cancellationToken).AsTask();

        SignalSetResult result = await client.WakeAsync(Balances, cancellationToken);

        Assert.Equal(SignalSetStatusEnum.Applied, result.Status);
        Assert.Equal(1, result.Groups);
        Assert.Equal(SignalWaitResultEnum.Signaled, await woken);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_of_a_queue_without_a_worker_reports_Applied_with_0_groups()
    {
        await using SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        SignalSetResult result = await client.WakeAsync(Balances, TestContext.Current.CancellationToken);

        Assert.Equal(SignalSetStatusEnum.Applied, result.Status);
        Assert.Equal(0, result.Groups);
    }

    // The member does not wait while both wakes come, so the first leaves the signal pending and the second does
    // nothing: the member's next wait takes the one signal, and the wait after it reaches its deadline.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Two_wakes_while_the_signal_is_pending_wake_the_worker_once()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(new RecordingWorkStore(), signals, clock);
        using ISignalSubscription member = signals.Subscribe("moltaro.work.balances", "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await member.WaitAsync(null, cancellationToken));

        SignalSetResult first = await client.WakeAsync(Balances, cancellationToken);
        SignalSetResult second = await client.WakeAsync(Balances, cancellationToken);

        Assert.Equal((SignalSetStatusEnum.Applied, 1), (first.Status, first.Groups));
        Assert.Equal((SignalSetStatusEnum.Applied, 1), (second.Status, second.Groups));
        Assert.Equal(SignalWaitResultEnum.Signaled, await member.WaitAsync(null, cancellationToken));

        DateTimeOffset deadline = clock.GetUtcNow() + TimeSpan.FromSeconds(1);
        Task<SignalWaitResultEnum> next = member.WaitAsync(deadline, cancellationToken).AsTask();
        await clock.WaitForTimersAsync(1, deadline, cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(SignalWaitResultEnum.DeadlineReached, await next);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_over_a_signal_client_that_is_not_connected_completes_at_once_with_Unavailable()
    {
        await using SignalClient signals = UnstartedSignalClient.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Task<SignalSetResult> wake = client.WakeAsync(Balances, TestContext.Current.CancellationToken);

        Assert.True(wake.IsCompletedSuccessfully);
        Assert.Equal(SignalSetStatusEnum.Unavailable, (await wake).Status);
    }

    // Every operation of the store but the enqueue and the requeue throws, and those two record their calls.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_sends_nothing_to_the_store()
    {
        await using SignalHost signals = LoopbackSignalHost.Create();
        var store = new RecordingWorkStore();
        var client = new WorkClient(store, signals);

        SignalSetResult result = await client.WakeAsync(Balances, TestContext.Current.CancellationToken);

        Assert.Equal(SignalSetStatusEnum.Applied, result.Status);
        Assert.Empty(store.EnqueueCalls);
        Assert.Empty(store.RequeueCalls);
    }

    [Fact]
    public async Task A_wake_refuses_a_null_queue_by_the_call()
    {
        await using SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Assert.Throws<ArgumentNullException>("queue", () => { _ = client.WakeAsync(null!, Cancelled); });
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_whose_token_is_already_cancelled_gives_a_cancelled_task_and_sets_nothing()
    {
        await using SignalHost signals = LoopbackSignalHost.Create();
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Task<SignalSetResult> wake = client.WakeAsync(Balances, Cancelled);

        Assert.True(wake.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wake);
        Assert.Equal(0, sets.Value);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_over_disposed_signals_faults_its_task_with_ObjectDisposedException()
    {
        SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);
        await signals.DisposeAsync();

        Task<SignalSetResult> wake = client.WakeAsync(Balances, TestContext.Current.CancellationToken);

        Assert.True(wake.IsFaulted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => wake);
    }
}
