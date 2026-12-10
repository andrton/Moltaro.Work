using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// An enqueue in a caller's session that bounds its waits for locks with SET LOCK_TIMEOUT. A wait beyond it fails with
// 1222, which under SET XACT_ABORT OFF, as the enqueue's batch sets it, would end that statement alone and let the
// batch go on; whether the read of the key or the update of its item waits, the enqueue fails with that error at once.
public sealed class LockTimeoutTests
{
    // The error of a wait for a lock beyond the session's LOCK_TIMEOUT.
    private const int LockTimeout = 1222;

    private readonly SqlServerDatabase _database;

    public LockTimeoutTests(SqlServerDatabase database)
    {
        _database = database;
    }

    // The batch finds the item of invoice-1 and then reads the key of invoice-2, whose new item another transaction
    // holds: the read fails after the lock timeout, and its error ends the batch, as a single enqueue of invoice-2 ends.
    // A read whose error let the batch go on with the id of invoice-1's item would send the batch round its loop again
    // and again, failing once per lock timeout, until that transaction ended.
    [Fact]
    public async Task A_batch_whose_later_key_another_transaction_holds_fails_with_the_lock_timeout_of_the_callers_session()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);

        await using DbConnection holding = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction holder = await holding.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await store.EnqueueAsync(holder, queue, "invoice-2", null, null, null, cancellationToken);

        await using DbConnection calling = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SetLockTimeoutAsync(caller, cancellationToken);
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline(cancellationToken);

        SqlException failure = await Assert.ThrowsAsync<SqlException>(() => store.EnqueueManyAsync(
            caller,
            [new WorkEnqueueRequest(queue, Key: "invoice-1"), new WorkEnqueueRequest(queue, Key: "invoice-2")],
            deadline.Token));

        Assert.All(failure.Errors.Cast<SqlError>(), error => Assert.Equal(LockTimeout, error.Number));
    }

    // Another transaction's enqueue into the committed item of invoice-1 holds the item's row. The caller's read of the
    // key does not wait, because that enqueue changes no entry of the index of the active keys, but its update of the
    // row does: the update fails after the lock timeout, and its error ends the enqueue, single or in a batch. An update
    // whose error let the enqueue go on would send it round its loop again and again, failing once per lock timeout,
    // until that transaction ended.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing, false)]
    [InlineData(WorkShapeEnum.Coalescing, true)]
    [InlineData(WorkShapeEnum.Log, false)]
    [InlineData(WorkShapeEnum.Log, true)]
    public async Task An_enqueue_of_a_key_whose_item_another_transaction_holds_fails_with_the_lock_timeout_of_the_callers_session(
        WorkShapeEnum shape,
        bool batch)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        string? payload = shape == WorkShapeEnum.Coalescing ? null : "{}";
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);

        await using DbConnection holding = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction holder = await holding.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await store.EnqueueAsync(holder, queue, "invoice-1", null, payload, null, cancellationToken);

        await using DbConnection calling = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SetLockTimeoutAsync(caller, cancellationToken);
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline(cancellationToken);

        SqlException failure = await Assert.ThrowsAsync<SqlException>(() => batch
            ? store.EnqueueManyAsync(caller, [new WorkEnqueueRequest(queue, Key: "invoice-1", Payload: payload)], deadline.Token)
            : store.EnqueueAsync(caller, queue, "invoice-1", null, payload, null, deadline.Token));

        Assert.All(failure.Errors.Cast<SqlError>(), error => Assert.Equal(LockTimeout, error.Number));
    }

    // Bounds every wait for a lock of the transaction's session to one second.
    private static async Task SetLockTimeoutAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using DbCommand set = transaction.Connection!.CreateCommand();
        set.Transaction = transaction;
        set.CommandText = "SET LOCK_TIMEOUT 1000";

        await set.ExecuteNonQueryAsync(cancellationToken);
    }
}
