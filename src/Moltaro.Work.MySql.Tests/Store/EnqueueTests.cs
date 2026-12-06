using System.Data;
using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// The enqueue of a key on MySQL, one round trip: the insert of the key's row, which, where the row exists, locks it and
// names the item that holds the key, as the latest committed version shows it; then a write into that item, or a new
// item. Each case orders the transactions so that the enqueue meets the item it names. The callers run at REPEATABLE
// READ, MySQL's default, whose snapshot the enqueue's insert does not read; each case has a database of its own.
public sealed class EnqueueTests : IClassFixture<MySqlDatabase>
{
    private const string Key = "invoice-7";

    private readonly MySqlDatabase _database;

    public EnqueueTests(MySqlDatabase database)
    {
        _database = database;
    }

    // The coalescing enqueue locks the key's row and the item's row and no gap, so an enqueue of a new key of another
    // queue does not wait for its transaction.
    [Fact]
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

    // The caller's snapshot begins before another transaction adds the key's item, which the enqueue still meets: it
    // coalesces into it, revives it where it is dead, or reports it as the active item of a run.
    [Theory]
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

    // The caller's snapshot shows the key's item, which another transaction then completes and deletes with its key's
    // row: the enqueue adds an item of the key, or coalesces into one that a third transaction added meanwhile.
    [Theory]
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
        Assert.True(await store.CompleteAsync(null, claim, cancellationToken));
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

    // An enqueue of a new key whose token is cancelled while it waits to insert its item, or the row that names the
    // item, ends cancelled, and the caller's connection stays usable. A session at REPEATABLE READ holds the gap where
    // the insert goes: the end of the item table's primary key, or the key's place in the table of the rows that name
    // items. MySqlConnector can end the command because its one result set comes after both inserts; an enqueue that
    // outlives the deadline has its session ended, so that the case fails instead of hanging.
    [Theory]
    [InlineData("item")]
    [InlineData("row that names the item")]
    public async Task An_enqueue_cancelled_while_it_waits_to_insert_ends_cancelled_and_leaves_its_connection_usable(string insert)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);

        await using DbConnection holding = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction holder = await holding.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using (DbCommand hold = holding.CreateCommand())
        {
            hold.Transaction = holder;
            hold.CommandText = insert == "item"
                ? "SELECT id FROM moltaro_work_item WHERE id > 0 FOR UPDATE"
                : "SELECT item_id FROM moltaro_work_key_item WHERE queue = @queue AND item_key = @key FOR UPDATE";
            hold.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
            hold.Parameters.Add(new MySqlParameter("@key", MySqlDbType.VarChar) { Value = Key });
            await hold.ExecuteNonQueryAsync(cancellationToken);
        }

        await using DbConnection calling = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<WorkEnqueueResult> enqueue = store.EnqueueAsync(caller, queue, Key, null, null, null, cancellation.Token);
        await database.WaitUntilBlockedAsync(holding, cancellationToken);

        await cancellation.CancelAsync();

        if (await Task.WhenAny(enqueue, Task.Delay(ConformanceDatabase.Deadline, cancellationToken)) != enqueue)
        {
            await using DbConnection ending = await database.OpenConnectionAsync(cancellationToken);
            await using DbCommand kill = ending.CreateCommand();
            kill.CommandText = $"KILL {((MySqlConnection)calling).ServerThread}";
            await kill.ExecuteNonQueryAsync(cancellationToken);
            Assert.Fail("The cancelled enqueue did not end.");
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enqueue);
        await caller.RollbackAsync(cancellationToken);
        await using DbCommand read = calling.CreateCommand();
        read.CommandText = "SELECT version FROM moltaro_work_schema";
        Assert.Equal(MySqlWorkStore.SchemaVersion, Convert.ToInt32(await read.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture));
        await holder.RollbackAsync(cancellationToken);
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
