using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// A write that ends a hold and changes the entry of the item's key in the index of the active keys, beside an enqueue
// of that key in a caller's transaction: the completion of a coalescing item without a mark or of a log item, which
// deletes the item, and the completion of a run and the give-up of a log or run item, which clear its key. The write
// locks that entry WITH (UPDLOCK) and then the item's row, and the enqueue holds no lock on the entry while it waits
// for the row, so neither waits for the other in a cycle. SQL Server alone has such an index entry to lock, so this
// case is the provider's own.
public sealed class LockOrderTests
{
    private const string Key = "invoice-7";

    private readonly SqlServerDatabase _database;

    public LockOrderTests(SqlServerDatabase database)
    {
        _database = database;
    }

    // A third session holds the key's entry WITH (UPDLOCK) to order the two. An enqueue that held the entry while it
    // waited for the row would wait for that session there, and a write that locked the row before the entry would wait
    // for the entry behind the enqueue: once the third session ended, each would wait for the other. The store's
    // enqueue reads the entry without keeping a lock, which the third session's lock does not hold up, locks the row
    // and ends before the write starts; the write then waits for the third session at the entry. Both end once the
    // third session and the caller's transaction ended. The case goes on as well once the enqueue waits for the third
    // session, so that an enqueue that held the entry fails it with a deadlock, not with a timeout.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing, "complete")]
    [InlineData(WorkShapeEnum.Log, "complete")]
    [InlineData(WorkShapeEnum.Log, "give-up")]
    [InlineData(WorkShapeEnum.Run, "complete")]
    [InlineData(WorkShapeEnum.Run, "give-up")]
    public async Task A_write_that_ends_a_hold_beside_an_enqueue_of_its_key_never_fails_with_a_deadlock(WorkShapeEnum shape, string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, Key, null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await using DbConnection holding = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction holder = await holding.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await HoldEntryAsync(holder, queue, cancellationToken);

        await using DbConnection calling = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        string? payload = shape == WorkShapeEnum.Coalescing ? null : "{}";
        Task<WorkEnqueueResult> enqueue = store.EnqueueAsync(caller, queue, Key, null, payload, null, cancellationToken);
        await EndedOrBlockedAsync(enqueue, holding, cancellationToken);

        Task<bool> written = ConformanceDatabase.WriteAsync(store, claim, write, cancellationToken);
        await _database.WaitUntilBlockedAsync(1, [holding, calling], except: calling, cancellationToken);
        await holder.CommitAsync(cancellationToken);

        WorkEnqueueResult enqueued = await enqueue;
        await caller.CommitAsync(cancellationToken);

        Assert.True(await written);
        Assert.Equal(shape == WorkShapeEnum.Coalescing ? WorkEnqueueStatusEnum.Coalesced : WorkEnqueueStatusEnum.KeyActive, enqueued.Status);
        Assert.Equal(claim.Item.Id, enqueued.ItemId);
    }

    // Locks the key's entry in the index of the active keys, and no row: the index holds the item's id.
    private static async Task HoldEntryAsync(DbTransaction transaction, WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbCommand hold = transaction.Connection!.CreateCommand();
        hold.Transaction = transaction;
        hold.CommandText =
            """
            SELECT id
            FROM moltaro_work_item WITH (UPDLOCK, INDEX (moltaro_work_item_active_key), FORCESEEK)
            WHERE queue = @queue AND active_key = @key AND active_key IS NOT NULL
            """;
        hold.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
        hold.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, 200) { Value = Key });

        await hold.ExecuteNonQueryAsync(cancellationToken);
    }

    // Completes once the enqueue has ended or waits for a lock of the holding session, whichever comes first, and ends
    // the wait for the other.
    private async Task EndedOrBlockedAsync(Task enqueue, DbConnection holding, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task blocked = _database.WaitUntilBlockedAsync(1, [holding], except: null, waiting.Token);

        await Task.WhenAny(enqueue, blocked);
        await waiting.CancelAsync();

        try
        {
            await blocked;
        }
        catch (Exception) when (waiting.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The wait for a blocked request ended because the enqueue had ended first.
        }
    }
}
