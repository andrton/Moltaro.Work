using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Requeue;

// WorkClient.RequeueAsync: its checks, and the set of the queue's signal once the store's requeue committed (W8). The
// set does not take the caller's token, so a requeue that committed completes with its status, and a set that fails is
// not reported.
public sealed class RequeueTests
{
    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    private static readonly CancellationToken Cancelled = new(canceled: true);

    [Fact]
    public async Task A_requeue_refuses_a_null_queue_first()
    {
        await using var signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Assert.Throws<ArgumentNullException>("queue", () => { _ = client.RequeueAsync(null!, 0, Cancelled); });
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public async Task A_requeue_refuses_an_item_id_below_1(long itemId)
    {
        await using var signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Assert.Throws<ArgumentOutOfRangeException>("itemId", () => { _ = client.RequeueAsync(Mail, itemId, Cancelled); });
    }

    [Fact]
    public async Task A_requeue_with_a_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        await using var signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Task<WorkRequeueStatusEnum> requeue = client.RequeueAsync(Mail, 1, Cancelled);

        Assert.True(requeue.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requeue);
    }

    [Fact]
    public async Task A_requeue_that_passes_its_checks_is_not_supported_yet()
    {
        await using var signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);

        Assert.Throws<NotSupportedException>(
            () => { _ = client.RequeueAsync(Mail, 1, TestContext.Current.CancellationToken); });
    }

    // The member stands for a worker of the queue, which waits for its signal.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_requeue_that_requeued_its_item_sets_the_signal_of_its_queue_once_after_the_store_answered()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using var signals = LoopbackSignalHost.Create();
        using var sets = new SignalSetCount(signals);
        var committed = new TaskCompletionSource<WorkRequeueStatusEnum>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingWorkStore { RequeueResult = committed.Task };
        var client = new WorkClient(store, signals);
        using ISignalSubscription member = signals.Subscribe("moltaro.work.mail", "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await member.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> woken = member.WaitAsync(null, cancellationToken).AsTask();

        Task<WorkRequeueStatusEnum> requeue = client.RequeueAsync(Mail, 7, cancellationToken);
        Assert.Equal((Mail, 7L), Assert.Single(store.RequeueCalls));
        Assert.Equal(0, sets.Value);
        committed.SetResult(WorkRequeueStatusEnum.Requeued);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await requeue);
        Assert.Equal(SignalWaitResultEnum.Signaled, await woken);
        Assert.Equal(1, sets.Value);
    }

    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(WorkRequeueStatusEnum.NotDead)]
    [InlineData(WorkRequeueStatusEnum.KeyActive)]
    public async Task A_requeue_that_wrote_nothing_reports_its_status_and_sets_no_signal(WorkRequeueStatusEnum status)
    {
        await using var signals = LoopbackSignalHost.Create();
        using var sets = new SignalSetCount(signals);
        var store = new RecordingWorkStore { RequeueResult = Task.FromResult(status) };
        var client = new WorkClient(store, signals);

        Assert.Equal(status, await client.RequeueAsync(Mail, 7, TestContext.Current.CancellationToken));
        Assert.Equal(0, sets.Value);
    }

    // The store completes a requeue that committed with its status, also when the token was cancelled meanwhile.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_requeue_whose_token_is_cancelled_after_the_store_began_completes_with_its_status_and_sets_the_signal()
    {
        await using var signals = LoopbackSignalHost.Create();
        using var sets = new SignalSetCount(signals);
        var committed = new TaskCompletionSource<WorkRequeueStatusEnum>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingWorkStore { RequeueResult = committed.Task };
        var client = new WorkClient(store, signals);
        using var cancel = new CancellationTokenSource();

        Task<WorkRequeueStatusEnum> requeue = client.RequeueAsync(Mail, 7, cancel.Token);
        await cancel.CancelAsync();
        committed.SetResult(WorkRequeueStatusEnum.Requeued);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await requeue);
        Assert.Equal(1, sets.Value);
    }

    // The signals were disposed, so the set fails: the requeue has committed, and the workers' idle bound covers it.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_requeue_whose_set_of_the_signal_fails_reports_its_status()
    {
        SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(new RecordingWorkStore(), signals);
        await signals.DisposeAsync();

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await client.RequeueAsync(Mail, 7, TestContext.Current.CancellationToken));
    }
}
