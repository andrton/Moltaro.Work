using System.Data;
using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// A write that ends a hold beside an enqueue of its item's key: the completion of a coalescing item, the completion of
// a log item, which deletes it, the completion of a run and the give-up of a log or run item, which delete the rows of
// its key. The enqueue locks the key's row, the row that names the item and then the item's row; the write locks them
// in the same order, so neither waits for the other in a cycle. A write that locked the item's row first and then
// deleted the key's rows would. Each case has a database of its own, so that no other case's transaction holds a lock
// it meets.
public sealed class LockOrderTests : IClassFixture<MySqlDatabase>
{
    private const string Key = "invoice-7";

    private readonly MySqlDatabase _database;

    public LockOrderTests(MySqlDatabase database)
    {
        _database = database;
    }

    // A third session holds the key's row and the item's row to order the two. The enqueue waits for it at the key's row,
    // and the write behind it: a write that locks the key's row first waits there, one that locks the item's row first at
    // the item's row. Once the third session ended, the enqueue takes the key's row and the item's row and ends its
    // command, and the write waits for the caller's transaction at the key's row; a write that held the item's row would
    // have deadlocked with the enqueue instead. Both end once the caller's transaction committed.
    [Theory]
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

        await database.EnqueueCommittedAsync(store, queue, Key, null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await using DbConnection holding = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction holder = await holding.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await HoldKeyAndItemAsync(holder, queue, cancellationToken);

        string? payload = shape == WorkShapeEnum.Coalescing ? null : "{}";
        Task<WorkEnqueueResult> enqueue = store.EnqueueAsync(caller, queue, Key, null, payload, null, cancellationToken);
        await database.WaitUntilBlockedAsync(holding, cancellationToken);

        Task<bool> written = ConformanceDatabase.WriteAsync(store, claim, write, cancellationToken);
        await database.WaitUntilBlockedAsync(2, holding, cancellationToken);
        await holder.CommitAsync(cancellationToken);

        WorkEnqueueResult enqueued = await enqueue;
        await caller.CommitAsync(cancellationToken);

        Assert.True(await written);
        Assert.Equal(shape == WorkShapeEnum.Coalescing ? WorkEnqueueStatusEnum.Coalesced : WorkEnqueueStatusEnum.KeyActive, enqueued.Status);
        Assert.Equal(claim.Item.Id, enqueued.ItemId);
    }

    // Locks the key's row, and with it the row that names the item and the item's row.
    private static async Task HoldKeyAndItemAsync(DbTransaction transaction, WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbCommand hold = transaction.Connection!.CreateCommand();
        hold.Transaction = transaction;
        hold.CommandText =
            """
            SELECT item.id
            FROM moltaro_work_active_key AS held_key
            STRAIGHT_JOIN moltaro_work_key_item AS held_item ON held_item.queue = held_key.queue AND held_item.item_key = held_key.item_key
            STRAIGHT_JOIN moltaro_work_item AS item ON item.id = held_item.item_id
            WHERE held_key.queue = @queue AND held_key.item_key = @key
            FOR UPDATE
            """;
        hold.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
        hold.Parameters.Add(new MySqlParameter("@key", MySqlDbType.VarChar) { Value = Key });

        Assert.NotNull(await hold.ExecuteScalarAsync(cancellationToken));
    }
}
