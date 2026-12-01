using System.Data;
using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// A write that ends a hold beside an enqueue of its item's key whose insert meets the item: the completion of a
// coalescing item, the completion of a log item, which deletes it, the completion of a run and the give-up of a log or
// run item, which clear its key. The insert locks the entry of the key in the index of the active keys and then the
// item's row; the write locks the entry and then the row as well, so neither waits for the other in a cycle. A write
// that locked the row first and then changed the entry would. The enqueue takes this path where its read, on the
// snapshot of its transaction at REPEATABLE READ, found no item of the key, and its insert keeps a gap lock at the end of
// the primary key, so each case has a database of its own.
public sealed class LockOrderTests
{
    private const string Key = "invoice-7";

    private readonly MySqlDatabase _database;

    public LockOrderTests(MySqlDatabase database)
    {
        _database = database;
    }

    // A third session holds the key's entry and the item's row to order the two. The enqueue waits for it at the entry,
    // and the write behind it: a write that locks the entry first waits at the entry, one that locks the row first at the
    // row. Once the third session ended, the enqueue takes the entry and the row and ends its statement, and the write
    // waits for the caller's transaction at the entry; a write that held the row would have deadlocked with the enqueue
    // instead. Both end once the caller's transaction committed.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(WorkShapeEnum.Coalescing, "complete")]
    [InlineData(WorkShapeEnum.Log, "complete")]
    [InlineData(WorkShapeEnum.Log, "give-up")]
    [InlineData(WorkShapeEnum.Run, "complete")]
    [InlineData(WorkShapeEnum.Run, "give-up")]
    public async Task A_write_that_ends_a_hold_beside_an_insert_that_meets_its_key_never_fails_with_a_deadlock(WorkShapeEnum shape, string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using var database = (MySqlDatabase)await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);

        await using DbConnection calling = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await ReadSchemaVersionAsync(caller, cancellationToken);

        await database.EnqueueCommittedAsync(store, queue, Key, null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await using DbConnection holding = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction holder = await holding.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await HoldEntryAndRowAsync(holder, queue, cancellationToken);

        string? payload = shape == WorkShapeEnum.Coalescing ? null : "{}";
        Task<WorkEnqueueResult> enqueue = store.EnqueueAsync(caller, queue, Key, null, payload, null, cancellationToken);
        await database.WaitUntilBlockedAsync(holding, cancellationToken);

        Task<bool> written = ConformanceDatabase.WriteAsync(store, claim, write, cancellationToken);
        await database.WaitUntilBlockedAsync(2, [holding], except: null, cancellationToken);
        await holder.CommitAsync(cancellationToken);

        WorkEnqueueResult enqueued = await enqueue;
        await caller.CommitAsync(cancellationToken);

        Assert.True(await written);
        Assert.Equal(shape == WorkShapeEnum.Coalescing ? WorkEnqueueStatusEnum.Coalesced : WorkEnqueueStatusEnum.KeyActive, enqueued.Status);
        Assert.Equal(claim.Item.Id, enqueued.ItemId);
    }

    // Locks the key's entry in the index of the active keys, and with it the item's row.
    private static async Task HoldEntryAndRowAsync(DbTransaction transaction, WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbCommand hold = transaction.Connection!.CreateCommand();
        hold.Transaction = transaction;
        hold.CommandText =
            """
            SELECT id
            FROM moltaro_work_item FORCE INDEX (moltaro_work_item_active_key)
            WHERE queue = @queue AND active_key = @key
            FOR UPDATE
            """;
        hold.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
        hold.Parameters.Add(new MySqlParameter("@key", MySqlDbType.VarChar) { Value = Key });

        await hold.ExecuteNonQueryAsync(cancellationToken);
    }

    // A read in the transaction, so that a transaction at REPEATABLE READ takes its snapshot here.
    private static async Task ReadSchemaVersionAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using DbCommand read = transaction.Connection!.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT version FROM moltaro_work_schema";

        await read.ExecuteScalarAsync(cancellationToken);
    }
}
