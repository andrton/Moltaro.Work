using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// WorkTransaction.WakeAsync, which checks nothing of the transaction: the library cannot tell from it whether it was
// committed. It sets the signal of each queue that a successful enqueue of the transaction reached, on the queue's key
// in the group moltaro.work (W11), where a member of each queue waits as a worker of it does. Waking itself is not
// implemented yet, so a call whose token is not cancelled throws NotSupportedException.
public sealed class WakeTests : IAsyncDisposable
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    private readonly SignalHost _signals = LoopbackSignalHost.Create();

    private readonly RecordingWorkStore _store = new();

    private readonly WorkTransaction _transaction;

    public WakeTests()
    {
        _transaction = new WorkClient(_store, _signals).Join(new FakeDbTransaction(new FakeDbConnection()));
    }

    public ValueTask DisposeAsync()
    {
        return _signals.DisposeAsync();
    }

    [Fact]
    public void A_wake_is_not_supported_yet()
    {
        Assert.Throws<NotSupportedException>(() => { _ = _transaction.WakeAsync(TestContext.Current.CancellationToken); });
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        Task wake = _transaction.WakeAsync(Cancelled);

        Assert.True(wake.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wake);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_whose_token_is_already_cancelled_sets_nothing()
    {
        using var sets = new SignalSetCount(_signals);
        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _transaction.WakeAsync(Cancelled));

        Assert.Equal(0, sets.Value);
    }

    // The enqueue into Mail reached the store, but its task faulted: the item may not exist, so its queue is not woken.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_wake_sets_the_signal_only_of_the_queues_whose_enqueue_succeeded()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using var sets = new SignalSetCount(_signals);
        using ISignalSubscription balancesMember = _signals.Subscribe("moltaro.work.balances", "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await balancesMember.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> balancesSignal = balancesMember.WaitAsync(null, cancellationToken).AsTask();

        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: cancellationToken);
        _store.EnqueueResult = Task.FromException<WorkEnqueueResult>(new TimeoutException("The database did not answer."));
        await Assert.ThrowsAsync<TimeoutException>(() => _transaction.EnqueueAsync(Mail, payload: "{}", cancellationToken: cancellationToken));

        await _transaction.WakeAsync(cancellationToken);

        Assert.Equal(SignalWaitResultEnum.Signaled, await balancesSignal);
        Assert.Equal(1, sets.Value);
    }
}
