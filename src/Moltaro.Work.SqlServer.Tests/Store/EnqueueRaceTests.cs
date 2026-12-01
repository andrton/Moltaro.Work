using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// Two enqueues of one key in callers' transactions that race to add its item: the later one coalesces into the item of
// the earlier one once that committed, never with a unique violation (2601) or an update conflict (3960), and its
// transaction can still commit. Each case orders the two through a lock that it observes, so that the enqueue's batch
// takes the path the case names; the shared case of two transactions at once leaves the path to chance.
public sealed class EnqueueRaceTests
{
    private const string Key = "invoice-7";

    private readonly SqlServerDatabase _database;

    public EnqueueRaceTests(SqlServerDatabase database)
    {
        _database = database;
    }

    // The second transaction's snapshot begins before the first one adds the key, so the item it then finds is not in
    // its snapshot: the enqueue waits for the first transaction's entry, and once that committed it updates the item
    // through a read of its latest committed version.
    [Fact]
    public async Task At_SNAPSHOT_an_enqueue_behind_an_uncommitted_enqueue_of_its_key_coalesces_into_its_item_once_it_committed()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        await ExecuteAsync(database, "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON", cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);

        await using DbConnection secondConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction second = await secondConnection.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        await ReadSchemaVersionAsync(second, cancellationToken);

        await using DbConnection firstConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction first = await firstConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        WorkEnqueueResult added = await store.EnqueueAsync(first, queue, Key, null, null, null, cancellationToken);

        Task<WorkEnqueueResult> waiting = store.EnqueueAsync(second, queue, Key, null, null, null, cancellationToken);
        await database.WaitUntilBlockedAsync(firstConnection, cancellationToken);
        await first.CommitAsync(cancellationToken);

        WorkEnqueueResult coalesced = await waiting;
        await second.CommitAsync(cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, coalesced.Status);
        Assert.Equal(added.ItemId, coalesced.ItemId);
    }

    // A third session reads the missing key at SERIALIZABLE and keeps the range up to the next key, invoice-9, locked:
    // both enqueues find no item, which that lock does not hold up, and their inserts wait for it, the second in the
    // lock's queue behind the first, which SQL Server then names as its blocker. Once the third session ended, one
    // insert adds the key and the other waits for that entry; once the first transaction committed, the other insert
    // fails with a duplicate key inside its enqueue, which finds and updates the first one's item. The range begins at
    // the entry before invoice-7, of another queue in a shared database, whose enqueues would wait for the reader ahead
    // of these inserts, so the case has a database of its own.
    [Fact]
    public async Task Of_two_enqueues_that_found_no_item_of_their_key_the_later_insert_coalesces_into_the_earlier_ones_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await database.EnqueueCommittedAsync(store, queue, "invoice-9", null, cancellationToken);

        await using DbConnection reading = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction reader = await reading.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await ReadKeyAsync(reader, queue, cancellationToken);

        await using DbConnection oneConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbConnection otherConnection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction one = await oneConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using DbTransaction other = await otherConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        Task<WorkEnqueueResult> oneEnqueue = store.EnqueueAsync(one, queue, Key, null, null, null, cancellationToken);
        Task<WorkEnqueueResult> otherEnqueue = store.EnqueueAsync(other, queue, Key, null, null, null, cancellationToken);
        await database.WaitUntilBlockedAsync(2, [reading, oneConnection, otherConnection], except: null, cancellationToken);
        await reader.CommitAsync(cancellationToken);

        Task<WorkEnqueueResult> earlier = await Task.WhenAny(oneEnqueue, otherEnqueue);
        Task<WorkEnqueueResult> later = earlier == oneEnqueue ? otherEnqueue : oneEnqueue;
        await database.WaitUntilBlockedAsync(1, [oneConnection, otherConnection], except: null, cancellationToken);
        await (earlier == oneEnqueue ? one : other).CommitAsync(cancellationToken);

        WorkEnqueueResult coalesced = await later;
        await (earlier == oneEnqueue ? other : one).CommitAsync(cancellationToken);

        WorkEnqueueResult added = await earlier;
        Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, coalesced.Status);
        Assert.Equal(added.ItemId, coalesced.ItemId);
    }

    // A read in the transaction, so that a transaction at SNAPSHOT takes its snapshot here.
    private static async Task ReadSchemaVersionAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using DbCommand read = transaction.Connection!.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT version FROM moltaro_work_schema";

        await read.ExecuteScalarAsync(cancellationToken);
    }

    // Reads the key through the index of the active keys, where no item has it: at SERIALIZABLE the read keeps the
    // range up to the next key locked until its transaction ends.
    private static async Task ReadKeyAsync(DbTransaction transaction, WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbCommand read = transaction.Connection!.CreateCommand();
        read.Transaction = transaction;
        read.CommandText =
            """
            SELECT id
            FROM moltaro_work_item WITH (INDEX (moltaro_work_item_active_key), FORCESEEK)
            WHERE queue = @queue AND active_key = @key AND active_key IS NOT NULL
            """;
        read.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
        read.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, 200) { Value = Key });

        await read.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(SqlServerDatabase database, string sql, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
