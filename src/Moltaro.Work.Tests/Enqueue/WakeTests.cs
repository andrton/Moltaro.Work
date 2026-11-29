using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// WorkTransaction.WakeAsync, which checks nothing of the transaction: the library cannot tell from it whether it was
// committed. Waking itself is not implemented yet, so a call whose token is not cancelled throws NotSupportedException.
public sealed class WakeTests : IAsyncDisposable
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    private readonly SignalHost _signals = LoopbackSignalHost.Create();

    private readonly WorkTransaction _transaction;

    public WakeTests()
    {
        _transaction = new WorkClient(new RecordingWorkStore(), _signals).Join(new FakeDbTransaction(new FakeDbConnection()));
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
}
