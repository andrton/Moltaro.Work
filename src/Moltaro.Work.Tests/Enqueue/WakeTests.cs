using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// The check of WorkTransaction.WakeAsync: the application commits its transaction first. Waking itself is not
// implemented yet, so a call after the commit that passes the check throws NotSupportedException.
public sealed class WakeTests : IAsyncDisposable
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    private readonly SignalHost _signals = LoopbackSignalHost.Create();

    private readonly FakeDbTransaction _dbTransaction = new(new FakeDbConnection());

    private readonly WorkTransaction _transaction;

    public WakeTests()
    {
        _transaction = new WorkClient(new RecordingWorkStore(), _signals).Join(_dbTransaction);
    }

    public ValueTask DisposeAsync()
    {
        return _signals.DisposeAsync();
    }

    // A call with a token that is already cancelled passes the check and gives a cancelled task in every stage, so the
    // cancelled task shows that the refusal before the commit left the call open for after it.
    [Fact]
    public void A_wake_while_the_transaction_is_open_is_refused_and_stays_callable_after_the_commit()
    {
        Assert.Throws<InvalidOperationException>(() => { _ = _transaction.WakeAsync(Cancelled); });

        _dbTransaction.Commit();

        Assert.True(_transaction.WakeAsync(Cancelled).IsCanceled);
    }

    [Fact]
    public void A_wake_after_the_commit_is_not_supported_yet()
    {
        _dbTransaction.Commit();

        Assert.Throws<NotSupportedException>(() => { _ = _transaction.WakeAsync(TestContext.Current.CancellationToken); });
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        _dbTransaction.Commit();

        Task wake = _transaction.WakeAsync(Cancelled);

        Assert.True(wake.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wake);
    }
}
