using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// What a session of the store's data source keeps or sets, which the store's statements do not rely on: its temporary
// table, which a pool that does not reset its connections keeps from one operation to the next, and its time zone.
public sealed class SessionTests
{
    private readonly MySqlDatabase _database;

    public SessionTests(MySqlDatabase database)
    {
        _database = database;
    }

    // One connection serves every operation of the store and keeps its temporary table, which the second claim filled
    // with the item it claimed again. The refused completion of the first claim finds no item of its own there.
    [Fact(Skip = SkipReason.NotImplemented)]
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

    // Every time is UTC_TIMESTAMP(6), which, unlike NOW(), does not follow the session's time zone. Items are enqueued in
    // sessions five hours ahead of UTC: one at once, which a store whose sessions keep the server's time zone, UTC on the
    // servers of the run, claims at once, and one with a delay, which each store sees due after that delay.
    [Fact(Skip = SkipReason.NotImplemented)]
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
