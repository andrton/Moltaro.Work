using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// What a session of the store's data source keeps or sets, which the store's statements do not rely on: its temporary
// table, which a pool that does not reset its connections keeps from one operation to the next, with its estimate of
// rows, and its time zone.
public sealed class SessionTests : IClassFixture<MySqlDatabase>
{
    // The most items a claim is asked for, as many as a worker has lanes.
    private const int Batch = 1000;

    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly MySqlDatabase _database;

    public SessionTests(MySqlDatabase database)
    {
        _database = database;
    }

    // One connection serves every operation of the store and keeps its temporary table, which the second claim filled
    // with the item it claimed again. The refused completion of the first claim finds no item of its own there.
    [Fact]
    public async Task A_store_whose_pool_does_not_reset_its_connection_carries_no_item_from_one_operation_to_the_next()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var builder = new MySqlConnectionStringBuilder(_database.ConnectionString) { ConnectionReset = false, MaximumPoolSize = 1 };
        await using var dataSource = new MySqlDataSource(builder.ConnectionString);
        var store = new MySqlWorkStore(dataSource);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "invoice-7", null, cancellationToken);
        WorkClaim reclaimed = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim current = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.False(await store.CompleteAsync(reclaimed, cancellationToken));
        Assert.Same(reclaimed, Assert.Single((await store.HeartbeatAsync([reclaimed], ConformanceDatabase.Lease, cancellationToken)).Refused));

        Assert.True(await store.CompleteAsync(current, cancellationToken));
    }

    // The store's one connection keeps its temporary table, emptied, from a claim of a batch of another queue, and with it
    // an estimate of about a thousand rows. The queue has three keys: two of dead items whose dead retention has passed,
    // and one of a waiting item, which a caller enqueues again in a transaction that stays open, so that it locks that
    // key's rows. The delete removes the two dead items with the rows of their keys, and reads no row of the third key.
    [Fact]
    public async Task A_delete_on_a_connection_that_the_pool_did_not_reset_waits_for_no_lock_of_another_key_of_its_queue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using MySqlDataSource dataSource = CreateDataSourceWithoutReset(_database);
        var store = new MySqlWorkStore(dataSource);
        IWorkStore enqueuing = _database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        await _database.EnqueueDeadAsync(enqueuing, queue, "invoice-1", cancellationToken);
        await _database.EnqueueDeadAsync(enqueuing, queue, "invoice-2", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        await _database.EnqueueCommittedAsync(enqueuing, queue, "invoice-3", null, cancellationToken);
        await ClaimBatchOfAnotherQueueAsync(store, cancellationToken);

        await using DbConnection calling = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(cancellationToken);
        await enqueuing.EnqueueAsync(caller, queue, "invoice-3", null, null, null, cancellationToken);

        int deleted = await store.DeleteExpiredAsync(queue, 10, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.Equal(2, deleted);
    }

    // As above, over a scoped queue with two held items of two scopes. A transaction that stays open locks the second
    // scope's row, as a claim or a fenced write of that item holds it for a moment. The completion of the first item
    // deletes the first scope's row, and reads no row of the second scope.
    [Fact]
    public async Task A_completion_on_a_connection_that_the_pool_did_not_reset_waits_for_no_lock_of_another_scope_of_its_queue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using MySqlDataSource dataSource = CreateDataSourceWithoutReset(_database);
        var store = new MySqlWorkStore(dataSource);
        IWorkStore claiming = _database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await _database.EnqueueCommittedAsync(claiming, queue, "invoice-1", "customer-1", cancellationToken);
        await _database.EnqueueCommittedAsync(claiming, queue, "invoice-2", "customer-2", cancellationToken);
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(claiming, queue, 2, cancellationToken);
        WorkClaim first = claims.Single(claim => claim.Item.Scope == "customer-1");
        await ClaimBatchOfAnotherQueueAsync(store, cancellationToken);

        await using MySqlConnection locking = (MySqlConnection)await _database.OpenConnectionAsync(cancellationToken);
        await using MySqlTransaction holder = await locking.BeginTransactionAsync(cancellationToken);

        await using (var lockScope = new MySqlCommand(
            "SELECT item_id FROM moltaro_work_scope WHERE queue = @queue AND scope = 'customer-2' FOR UPDATE",
            locking,
            holder))
        {
            lockScope.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
            Assert.NotNull(await lockScope.ExecuteScalarAsync(cancellationToken));
        }

        bool completed = await store.CompleteAsync(first, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await holder.RollbackAsync(cancellationToken);
        Assert.True(completed);
    }

    // On a database of its own, whose item table holds the held item alone, the store's one connection keeps its
    // temporary table from a heartbeat of claims whose items are gone, and with it an estimate of about a thousand rows.
    // A caller enqueues a new key in a transaction that stays open, which adds an item and locks its row. The heartbeat
    // of the held item reads that item alone, through the primary key, and so waits for no lock of the caller's item,
    // whatever the estimates of a table so small.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_heartbeat_on_a_connection_that_the_pool_did_not_reset_waits_for_no_lock_of_another_item_of_a_small_table()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using MySqlDatabase own = await CreateOwnDatabaseAsync(cancellationToken);
        await using MySqlDataSource dataSource = CreateDataSourceWithoutReset(own);
        var store = new MySqlWorkStore(dataSource);
        IWorkStore enqueuing = own.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await own.EnqueueCommittedAsync(enqueuing, queue, "invoice-1", null, cancellationToken);
        WorkClaim held = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await RenewGoneClaimsAsync(store, cancellationToken);

        await using DbConnection calling = await own.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(cancellationToken);
        await enqueuing.EnqueueAsync(caller, queue, "invoice-2", null, null, null, cancellationToken);

        WorkHeartbeatResult heartbeat = await store
            .HeartbeatAsync([held], ConformanceDatabase.Lease, cancellationToken)
            .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.Same(held, Assert.Single(heartbeat.Renewed));
    }

    // As above, over an item table of two items: the held item, and a waiting one, which a caller enqueues again in a
    // transaction that stays open, so that it locks that item's row. The retry of the held item reads it alone.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_retry_on_a_connection_that_the_pool_did_not_reset_waits_for_no_lock_of_another_item_of_a_small_table()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using MySqlDatabase own = await CreateOwnDatabaseAsync(cancellationToken);
        await using MySqlDataSource dataSource = CreateDataSourceWithoutReset(own);
        var store = new MySqlWorkStore(dataSource);
        IWorkStore enqueuing = own.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await own.EnqueueCommittedAsync(enqueuing, queue, "invoice-1", null, cancellationToken);
        WorkClaim held = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await own.EnqueueCommittedAsync(enqueuing, queue, "invoice-2", null, cancellationToken);
        await RenewGoneClaimsAsync(store, cancellationToken);

        await using DbConnection calling = await own.OpenConnectionAsync(cancellationToken);
        await using DbTransaction caller = await calling.BeginTransactionAsync(cancellationToken);
        await enqueuing.EnqueueAsync(caller, queue, "invoice-2", null, null, null, cancellationToken);

        bool retried = await store
            .RetryAsync(held, TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken)
            .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);

        await caller.CommitAsync(cancellationToken);
        Assert.True(retried);
    }

    // Every time is UTC_TIMESTAMP(6), which, unlike NOW(), does not follow the session's time zone. Items are enqueued in
    // sessions five hours ahead of UTC: one at once, which a store whose sessions keep the server's time zone, UTC on the
    // servers of the run, claims at once, and one with a delay, which each store sees due after that delay.
    [Fact]
    public async Task A_session_whose_time_zone_is_not_UTC_counts_due_times_by_the_database_clock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var builder = new MySqlDataSourceBuilder(_database.ConnectionString);
        builder.UseConnectionOpenedCallback(async (context, token) =>
        {
            await using var zone = new MySqlCommand("SET time_zone = '+05:00'", context.Connection);
            await zone.ExecuteNonQueryAsync(token);
        });
        await using MySqlDataSource dataSource = builder.Build();
        var ahead = new MySqlWorkStore(dataSource);
        IWorkStore utc = _database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);

        await EnqueueAsync(dataSource, ahead, queue, "invoice-now", null, cancellationToken);
        await EnqueueAsync(dataSource, ahead, queue, "invoice-later", TimeSpan.FromSeconds(30), cancellationToken);

        Assert.Equal("invoice-now", Assert.Single((await utc.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims).Item.Key);

        foreach (IWorkStore store in new[] { utc, ahead })
        {
            TimeSpan? untilClaimable = (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable;
            Assert.InRange(untilClaimable!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        }
    }

    // A data source of the database with one connection, which its pool does not reset, so that every operation of a
    // store over it runs on that connection and finds its temporary table as the operation before left it.
    private static MySqlDataSource CreateDataSourceWithoutReset(MySqlDatabase database)
    {
        var builder = new MySqlConnectionStringBuilder(database.ConnectionString) { ConnectionReset = false, MaximumPoolSize = 1 };

        return new MySqlDataSource(builder.ConnectionString);
    }

    // A database of its own on the server, with the schema and no item.
    private async Task<MySqlDatabase> CreateOwnDatabaseAsync(CancellationToken cancellationToken)
    {
        var own = (MySqlDatabase)await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await own.CreateStore().ApplySchemaAsync(cancellationToken);

        return own;
    }

    // A heartbeat of the most claims a heartbeat gets, whose items are gone, through store. Its temporary table then held
    // a thousand rows, which the next operation deletes, and MySQL keeps an estimate of about that many.
    private static async Task RenewGoneClaimsAsync(IWorkStore store, CancellationToken cancellationToken)
    {
        WorkQueue gone = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkClaim[] claims =
        [
            .. Enumerable.Range(1, Batch).Select(invoice => new WorkClaim(new WorkItem(gone, 1_000_000 + invoice, $"invoice-{invoice}", null, null, 1), 1)),
        ];

        Assert.Equal(Batch, (await store.HeartbeatAsync(claims, ConformanceDatabase.Lease, cancellationToken)).Refused.Count);
    }

    // Claims a batch of the most items a claim is asked for, of a queue of their own, through store. Its temporary table
    // then held a thousand rows, which the next operation deletes, and MySQL keeps an estimate of about that many.
    private async Task ClaimBatchOfAnotherQueueAsync(IWorkStore store, CancellationToken cancellationToken)
    {
        WorkQueue other = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore enqueuing = _database.CreateStore();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            for (int invoice = 1; invoice <= Batch; invoice++)
            {
                await enqueuing.EnqueueAsync(transaction, other, $"invoice-{invoice}", null, null, null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        await ConformanceDatabase.ClaimBatchAsync(store, other, Batch, cancellationToken);
    }

    // Enqueues an item through a connection of the data source, in a transaction of its own, and commits it.
    private static async Task EnqueueAsync(
        MySqlDataSource dataSource,
        IWorkStore store,
        WorkQueue queue,
        string key,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using MySqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await store.EnqueueAsync(transaction, queue, key, null, null, delay, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
