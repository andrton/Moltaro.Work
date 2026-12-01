using System.Data;
using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Store;

// The two round trips of an enqueue of a key on MySQL: a read of the key's item at the caller's isolation, then a write
// through the item's id where the read found it, and an insert otherwise, which coalesces into an item of the key that
// another transaction added after the read. Each case orders the transactions so that the enqueue takes the path it
// names. The callers run at REPEATABLE READ, MySQL's default, whose read sees the transaction's snapshot and whose
// insert that meets the key keeps a gap lock at the end of the primary key, so each case has a database of its own.
public sealed class EnqueueTests
{
    private const string Key = "invoice-7";

    private readonly MySqlDatabase _database;

    public EnqueueTests(MySqlDatabase database)
    {
        _database = database;
    }

    // An insert that met the item would keep a gap lock at the end of the primary key until the first caller's
    // transaction ends, and the second caller's insert would wait for it.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_coalescing_enqueue_at_REPEATABLE_READ_keeps_no_enqueue_of_a_new_key_of_another_queue_waiting()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue invoices = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue orders = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkEnqueueResult waiting = await database.EnqueueCommittedAsync(store, invoices, Key, null, TimeSpan.FromMinutes(1), cancellationToken);

        await using DbConnection coalescingConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction coalescing = await coalescingConnection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        WorkEnqueueResult coalesced = await store.EnqueueAsync(coalescing, invoices, Key, null, null, null, cancellationToken);

        await using DbConnection addingConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction adding = await addingConnection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        WorkEnqueueResult added = await store
            .EnqueueAsync(adding, orders, "order-7", null, null, null, cancellationToken)
            .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await adding.CommitAsync(cancellationToken);
        await coalescing.CommitAsync(cancellationToken);
        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, waiting.ItemId), coalesced);
        Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);
    }

    // The caller's snapshot begins before another transaction adds the key's item, so its read finds none and its
    // insert meets that item, which it coalesces into, revives where it is dead, or reports as the active item of a run.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(WorkShapeEnum.Coalescing, false, WorkEnqueueStatusEnum.Coalesced)]
    [InlineData(WorkShapeEnum.Coalescing, true, WorkEnqueueStatusEnum.Added)]
    [InlineData(WorkShapeEnum.Run, false, WorkEnqueueStatusEnum.KeyActive)]
    public async Task An_enqueue_whose_snapshot_predates_the_item_of_its_key_writes_into_that_item(
        WorkShapeEnum shape,
        bool dead,
        WorkEnqueueStatusEnum status)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await ReadSchemaVersionAsync(caller, cancellationToken);

        WorkEnqueueResult added = dead
            ? await database.EnqueueDeadAsync(store, queue, Key, cancellationToken)
            : await database.EnqueueCommittedAsync(store, queue, Key, null, cancellationToken);

        WorkEnqueueResult enqueued = await store.EnqueueAsync(caller, queue, Key, null, Payload(shape), null, cancellationToken);
        await caller.CommitAsync(cancellationToken);

        Assert.Equal(new WorkEnqueueResult(status, added.ItemId), enqueued);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(added.ItemId, claim.Item.Id);
        Assert.Equal(1, claim.Item.Attempt);
    }

    // The caller's snapshot shows the key's item, which another transaction then completes and deletes: the read finds
    // the item, the write through its id finds no row, and the enqueue inserts, adding an item of the key, or
    // coalescing into one that a third transaction added meanwhile.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_enqueue_whose_snapshot_shows_an_item_that_has_since_ended_inserts(bool addedMeanwhile)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkEnqueueResult ended = await database.EnqueueCommittedAsync(store, queue, Key, null, cancellationToken);
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await ReadSchemaVersionAsync(caller, cancellationToken);

        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.CompleteAsync(claim, cancellationToken));
        WorkEnqueueResult? meanwhile = addedMeanwhile
            ? await database.EnqueueCommittedAsync(store, queue, Key, null, cancellationToken)
            : null;

        WorkEnqueueResult enqueued = await store.EnqueueAsync(caller, queue, Key, null, null, null, cancellationToken);
        await caller.CommitAsync(cancellationToken);

        if (meanwhile is null)
        {
            Assert.Equal(WorkEnqueueStatusEnum.Added, enqueued.Status);
            Assert.NotEqual(ended.ItemId, enqueued.ItemId);
        }
        else
        {
            Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, meanwhile.Value.ItemId), enqueued);
        }

        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(enqueued.ItemId, next.Item.Id);
    }

    private async Task<ConformanceDatabase> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        ConformanceDatabase database = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await database.CreateStore().ApplySchemaAsync(cancellationToken);

        return database;
    }

    private static string? Payload(WorkShapeEnum shape)
    {
        return shape == WorkShapeEnum.Coalescing ? null : "{}";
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
