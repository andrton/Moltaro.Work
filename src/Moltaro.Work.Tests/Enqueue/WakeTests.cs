using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// WorkTransaction.WakeAsync, which checks nothing of the transaction: the library cannot tell from it whether it was
// committed. It arranges a wake for each queue a successful enqueue reached, on the queue's key
// in the group moltaro.work (the remarks of WorkQueue), where a member of each queue waits as a worker of it does.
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
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        Task wake = _transaction.WakeAsync(Cancelled);

        Assert.True(wake.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wake);
    }

    [Fact]
    public async Task A_wake_whose_token_is_already_cancelled_sets_nothing()
    {
        using var sets = new SignalSetCount(_signals);
        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _transaction.WakeAsync(Cancelled));

        Assert.Equal(0, sets.Value);
    }

    [Theory(Skip = "Delayed wakes are not implemented yet.")]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(30)]
    public async Task A_commit_signals_only_when_its_delay_has_elapsed(int? minutes)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_store, signals, clock);
        await using var transaction = new FakeDbTransaction(new FakeDbConnection());
        WorkTransaction work = client.Join(transaction);
        TimeSpan? delay = minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value) : null;

        await work.EnqueueAsync(Balances, key: "invoice-7", delay: delay, cancellationToken: token);
        await transaction.CommitAsync(token);
        await work.WakeAsync(token);

        Assert.Equal(minutes > 0 ? 0 : 1, sets.Value);
    }

    [Fact(Skip = "Delayed wakes are not implemented yet.")]
    public async Task A_delay_that_elapsed_before_commit_signals_immediately()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_store, signals, clock);
        await using var transaction = new FakeDbTransaction(new FakeDbConnection());
        WorkTransaction work = client.Join(transaction);
        TimeSpan delay = TimeSpan.FromSeconds(5);

        await work.EnqueueAsync(Balances, key: "invoice-7", delay: delay, cancellationToken: token);
        clock.Advance(delay);
        await transaction.CommitAsync(token);
        await work.WakeAsync(token);

        Assert.Equal(1, sets.Value);
    }

    [Fact(Skip = "Delayed wakes are not implemented yet.")]
    public async Task A_batch_and_single_enqueues_share_the_earliest_wake_of_each_queue()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        using ISignalSubscription mail = signals.Subscribe("moltaro.work.mail", "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await mail.WaitAsync(null, token));
        Task<SignalWaitResultEnum> waiting = mail.WaitAsync(null, token).AsTask();
        var client = new WorkClient(_store, signals, clock);
        await using var transaction = new FakeDbTransaction(new FakeDbConnection());
        WorkTransaction work = client.Join(transaction);
        TimeSpan delay = TimeSpan.FromSeconds(5);

        await work.EnqueueAsync(Balances, key: "invoice-7", delay: delay, cancellationToken: token);
        await work.EnqueueAsync(
            [
                new(Mail, Payload: "{}", Delay: delay * 2),
                new(Balances, Key: "invoice-8"),
                new(Mail, Payload: "{}", Delay: delay),
                new(Balances, Key: "invoice-9", Delay: delay),
            ], token);
        await transaction.CommitAsync(token);
        await work.WakeAsync(token);

        Assert.Equal(1, sets.Value);
        Assert.False(waiting.IsCompleted);
        clock.Advance(delay);
        Assert.Equal(SignalWaitResultEnum.Signaled, await waiting.WaitAsync(token));
        await sets.WaitForAsync(2, token);
        clock.Advance(delay);
        Assert.Equal(2, sets.Value);
    }

    // The enqueue into Mail reached the store, but its task faulted: the item may not exist, so its queue is not woken.
    [Fact]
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
