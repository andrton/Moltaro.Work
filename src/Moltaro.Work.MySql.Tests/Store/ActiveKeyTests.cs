using System.Data;
using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Store;

// The rows of the active keys beside a caller whose transaction has enqueued a key and is still open. Where the key's
// last item ended, its key's rows were deleted, and a third session keeps a snapshot older than that delete, so InnoDB
// has not purged them yet. The caller's enqueue locks the records of its key's rows alone, at every isolation, so no
// operation on a neighbouring key, item or queue waits for the caller's transaction. Each case has a database of its own,
// with queues whose names sort next to each other.
public sealed class ActiveKeyTests : IClassFixture<MySqlDatabase>
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly MySqlDatabase _database;

    public ActiveKeyTests(MySqlDatabase database)
    {
        _database = database;
    }

    // The caller enqueues the last key of its queue again; the next queue's first item has no key.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task A_delete_of_the_next_queues_first_item_does_not_wait_for_a_caller_that_enqueued_an_ended_key_again(
        IsolationLevel isolation)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        var invoices = new WorkQueue("invoices", WorkShapeEnum.Log);
        var orders = new WorkQueue("orders", WorkShapeEnum.Run, new WorkQueueOptions { DeadRetention = Retention });
        await EnqueueDeadWithoutKeyAsync(database, store, orders, cancellationToken);
        await database.MoveClockAsync(orders, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        await using DbConnection keeping = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction snapshot = await KeepSnapshotAsync(keeping, cancellationToken);
        await EndKeyAsync(database, store, invoices, "invoice-5", cancellationToken);

        await using DbConnection calling = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(isolation, cancellationToken);
        await store.EnqueueAsync(caller, invoices, "invoice-5", null, "{}", null, cancellationToken);

        int deleted = await store.DeleteExpiredAsync(orders, 10, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.Equal(1, deleted);
    }

    // The caller enqueues a key again that sorts just before the key of a held item of its queue.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, "complete")]
    [InlineData(IsolationLevel.RepeatableRead, "complete")]
    [InlineData(IsolationLevel.RepeatableRead, "give-up")]
    [InlineData(IsolationLevel.Serializable, "complete")]
    public async Task A_write_that_ends_the_hold_of_the_next_key_does_not_wait_for_a_caller_that_enqueued_an_ended_key_again(
        IsolationLevel isolation,
        string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        var invoices = new WorkQueue("invoices", WorkShapeEnum.Log);
        await database.EnqueueCommittedAsync(store, invoices, "invoice-8", null, cancellationToken);
        WorkClaim next = Assert.Single((await store.ClaimAsync(invoices, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await using DbConnection keeping = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction snapshot = await KeepSnapshotAsync(keeping, cancellationToken);
        await EndKeyAsync(database, store, invoices, "invoice-5", cancellationToken);

        await using DbConnection calling = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(isolation, cancellationToken);
        await store.EnqueueAsync(caller, invoices, "invoice-5", null, "{}", null, cancellationToken);

        bool written = await ConformanceDatabase.WriteAsync(store, next, write, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.True(written);
    }

    // The caller enqueues a key again, and another transaction a new key that sorts just after it.
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task An_enqueue_of_a_new_key_next_to_it_does_not_wait_for_a_caller_that_enqueued_an_ended_key_again(
        IsolationLevel isolation)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        var invoices = new WorkQueue("invoices", WorkShapeEnum.Log);
        await database.EnqueueCommittedAsync(store, invoices, "invoice-8", null, cancellationToken);
        await using DbConnection keeping = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction snapshot = await KeepSnapshotAsync(keeping, cancellationToken);
        await EndKeyAsync(database, store, invoices, "invoice-5", cancellationToken);

        await using DbConnection calling = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(isolation, cancellationToken);
        await store.EnqueueAsync(caller, invoices, "invoice-5", null, "{}", null, cancellationToken);

        WorkEnqueueResult added = await database
            .EnqueueCommittedAsync(store, invoices, "invoice-6", null, cancellationToken)
            .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);
    }

    // The caller enqueues the first key of a run queue again after its run finished, and an item without a key would be
    // the neighbour of that key in an index of the item table that held the active keys: neither the end of another run
    // of the queue nor an enqueue without a key waits for the caller.
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead, "complete")]
    [InlineData(IsolationLevel.RepeatableRead, "give-up")]
    [InlineData(IsolationLevel.ReadCommitted, "complete")]
    public async Task The_end_of_a_run_and_an_enqueue_without_a_key_do_not_wait_for_a_caller_that_enqueued_the_first_key_of_the_queue_again(
        IsolationLevel isolation,
        string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        var imports = new WorkQueue("imports", WorkShapeEnum.Run);
        await database.EnqueueCommittedAsync(store, imports, "c", null, cancellationToken);
        WorkClaim other = Assert.Single((await store.ClaimAsync(imports, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await using DbConnection keeping = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction snapshot = await KeepSnapshotAsync(keeping, cancellationToken);
        await EndKeyAsync(database, store, imports, "a", cancellationToken);

        await using DbConnection calling = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(isolation, cancellationToken);
        await store.EnqueueAsync(caller, imports, "a", null, "{}", null, cancellationToken);

        bool written = await ConformanceDatabase.WriteAsync(store, other, write, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
        WorkEnqueueResult keyless = await EnqueueWithoutKeyAsync(database, store, imports, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.True(written);
        Assert.Equal(WorkEnqueueStatusEnum.Added, keyless.Status);
    }

    // At REPEATABLE READ: two callers that read first race for one new key. The second waits for the first, and once
    // that committed it coalesces into the first one's item; then an enqueue without a key of another queue, a new row
    // at the end of the item table, does not wait for the second caller's transaction.
    [Fact]
    public async Task Two_callers_that_race_for_a_new_key_keep_no_enqueue_without_a_key_of_another_queue_waiting()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        var invoices = new WorkQueue("invoices", WorkShapeEnum.Coalescing);
        var orders = new WorkQueue("orders", WorkShapeEnum.Log);

        await using DbConnection firstConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction first = await KeepSnapshotAsync(firstConnection, cancellationToken);
        await using DbConnection secondConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction second = await KeepSnapshotAsync(secondConnection, cancellationToken);

        WorkEnqueueResult added = await store.EnqueueAsync(first, invoices, "invoice-7", null, null, null, cancellationToken);
        Task<WorkEnqueueResult> coalescing = store.EnqueueAsync(second, invoices, "invoice-7", null, null, null, cancellationToken);
        await database.WaitUntilBlockedAsync(firstConnection, cancellationToken);

        await first.CommitAsync(cancellationToken);
        WorkEnqueueResult coalesced = await coalescing;
        WorkEnqueueResult after = await EnqueueWithoutKeyAsync(database, store, orders, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
        await second.CommitAsync(cancellationToken);

        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, added.ItemId), coalesced);
        Assert.Equal(WorkEnqueueStatusEnum.Added, after.Status);
    }

    // A requeue of a dead run beside a caller at REPEATABLE READ that enqueued the run's key again, over the key's rows
    // that the give-up deleted and InnoDB has not purged: the requeue locks the dead run's row, waits for the key's row,
    // and once the caller committed it reports KeyActive, once it rolled back it requeues the run, never failing as a
    // deadlock. The caller enqueues the key once more while the requeue waits.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_requeue_beside_an_enqueue_of_its_key_waits_for_it_and_never_fails_as_a_deadlock(bool commit)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        var imports = new WorkQueue("imports", WorkShapeEnum.Run);
        await using DbConnection keeping = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction snapshot = await KeepSnapshotAsync(keeping, cancellationToken);
        WorkEnqueueResult dead = await database.EnqueueDeadAsync(store, imports, "import-7", cancellationToken);
        Task<WorkRequeueStatusEnum> requeue;

        await using (DbConnection calling = await database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction caller = await calling.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            WorkEnqueueResult added = await store.EnqueueAsync(caller, imports, "import-7", null, "{}", null, cancellationToken);

            requeue = store.RequeueAsync(imports, dead.ItemId, cancellationToken);
            await database.WaitUntilBlockedAsync(calling, cancellationToken);
            WorkEnqueueResult again = await store.EnqueueAsync(caller, imports, "import-7", null, "{}", null, cancellationToken);
            Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.KeyActive, added.ItemId), again);

            if (commit)
            {
                await caller.CommitAsync(cancellationToken);
            }
            else
            {
                await caller.RollbackAsync(cancellationToken);
            }
        }

        Assert.Equal(commit ? WorkRequeueStatusEnum.KeyActive : WorkRequeueStatusEnum.Requeued, await requeue);
    }

    private async Task<ConformanceDatabase> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        ConformanceDatabase database = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await database.CreateStore().ApplySchemaAsync(cancellationToken);

        return database;
    }

    // A transaction at REPEATABLE READ that has read, so that its snapshot keeps InnoDB from purging what is deleted
    // after it, until it ends.
    private static async Task<DbTransaction> KeepSnapshotAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT version FROM moltaro_work_schema";
        await read.ExecuteScalarAsync(cancellationToken);

        return transaction;
    }

    // Enqueues an item of the key and completes it: a log item is deleted, a run finished, and its key is free again.
    private static async Task EndKeyAsync(
        ConformanceDatabase database,
        IWorkStore store,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        WorkEnqueueResult enqueued = await database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        WorkClaim claim = Assert.Single(
            (await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims,
            claim => claim.Item.Id == enqueued.ItemId);
        Assert.True(await store.CompleteAsync(null, claim, cancellationToken));
    }

    // A log or run item without a key, in a transaction of its own.
    private static async Task<WorkEnqueueResult> EnqueueWithoutKeyAsync(
        ConformanceDatabase database,
        IWorkStore store,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkEnqueueResult enqueued = await store.EnqueueAsync(transaction, queue, null, null, "{}", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return enqueued;
    }

    // A run without a key, claimed and given up.
    private static async Task EnqueueDeadWithoutKeyAsync(
        ConformanceDatabase database,
        IWorkStore store,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        await EnqueueWithoutKeyAsync(database, store, queue, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, claim, "The file is gone.", cancellationToken));
    }
}
