using System.Data.Common;
using System.Diagnostics;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using Npgsql;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// The claim and the look of a scoped queue, and the look of a queue that is not scoped, after a burst that the table's
// statistics predate. Statistics taken while a queue was small make PostgreSQL choose nested loops, where a statement
// that may scan its other side once per row it scans costs the product of the two, and an aggregate that reads every
// entry of an index instead of its first; the store's statements are written so that no plan does either, and each case
// bounds its statement by a second. Each case has a database of its own, whose tables autovacuum leaves alone, so that
// the statistics it takes before the burst are still those of the small queue when the statement runs. The burst is
// written with SQL of the case, which is faster than as many enqueues and leaves the same rows.
[Collection<RunAloneCollection>]
public sealed class StaleStatisticsTests
{
    // Far more than a bounded statement needs on these rows, and far less than one that scans per row.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(1);

    private readonly PostgreSqlDatabase _database;

    public StaleStatisticsTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    // 5,000 due items over 20 scopes, and another transaction locks the first item of each scope, as concurrent claims
    // do: the claim skips them and takes nothing, without scanning the burst once per item.
    [Fact]
    [Trait("Category", "Scale")]
    public async Task A_scoped_claim_after_a_burst_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase database = await _database.CreateEmptyDatabaseAsync("UTF8", cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            """
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, 'invoice-' || g, 'invoice-' || g, 'customer-' || (g % 20), now() - g * interval '1 millisecond', now()
            FROM generate_series(1, 5000) AS g
            """,
            queue,
            cancellationToken);

        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (DbCommand lockFirst = connection.CreateCommand())
        {
            lockFirst.Transaction = transaction;
            lockFirst.CommandText =
                """
                SELECT id
                FROM moltaro_work_item
                WHERE id IN (
                    SELECT DISTINCT ON (scope) id
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 1
                    ORDER BY scope, due_at, id
                )
                FOR UPDATE
                """;
            lockFirst.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
            await lockFirst.ExecuteNonQueryAsync(cancellationToken);
        }

        var watch = Stopwatch.StartNew();
        WorkClaimResult claimed = await store
            .ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)
            .WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The claim took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.Empty(claimed.Claims);
        await transaction.RollbackAsync(cancellationToken);
    }

    // 10,000 due items over 20 scopes, written in the order of their due times, the items of each scope due in one block:
    // the claim of 20 takes the first item of each scope, without reading the waiting items before an item once per item
    // it passes over.
    [Fact]
    [Trait("Category", "Scale")]
    public async Task A_scoped_claim_after_a_burst_of_scopes_due_in_blocks_that_the_statistics_predate_takes_one_item_of_each_scope_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase database = await _database.CreateEmptyDatabaseAsync("UTF8", cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            """
            DELETE FROM moltaro_work_item WHERE queue = @queue;
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, 'invoice-' || g, 'invoice-' || g, 'customer-' || ((g - 1) / 500), now() + (g - 20000) * interval '1 millisecond', now()
            FROM generate_series(1, 10000) AS g
            """,
            queue,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkClaimResult claimed = await store
            .ClaimAsync(queue, 20, ConformanceDatabase.Lease, cancellationToken)
            .WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The claim took {watch.Elapsed.TotalMilliseconds} ms.");

        string[] firsts = Enumerable.Range(0, 20).Select(scope => $"invoice-{scope * 500 + 1}").ToArray();
        Assert.Equal(firsts.Order(), claimed.Claims.Select(claim => claim.Item.Key).Order());
    }

    // 1,000 held scopes, none of whose leases has ended, with 20,000 due items behind them, and a scope table whose
    // statistics were taken while it was empty: the look finds no claimable item, and a claim of 20 takes nothing and
    // reports no more claimable work, neither scanning the scope rows once per item.
    [Fact]
    [Trait("Category", "Scale")]
    public async Task A_look_at_a_scoped_queue_behind_many_held_scopes_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase database = await _database.CreateEmptyDatabaseAsync("UTF8", cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);

        // The held items and their scope rows, as claims leave them, then the items behind them.
        await ExecuteAsync(
            database,
            """
            DELETE FROM moltaro_work_item WHERE queue = @queue;
            INSERT INTO moltaro_work_item (
                queue, state, item_key, active_key, scope, due_at, enqueued_at, lease_until, fence, attempts, claimed_at)
            SELECT @queue, 2, 'invoice-held-' || g, 'invoice-held-' || g, 'customer-' || g, now(), now(),
                now() + interval '1 hour', 1, 1, now()
            FROM generate_series(1, 1000) AS g;
            INSERT INTO moltaro_work_scope (queue, scope, item_id)
            SELECT queue, scope, id FROM moltaro_work_item WHERE queue = @queue;
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, 'invoice-' || g, 'invoice-' || g, 'customer-' || (g % 1000 + 1),
                now() - g * interval '1 millisecond', now()
            FROM generate_series(1, 20000) AS g
            """,
            queue,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.Null(next.UntilClaimable);

        watch.Restart();
        WorkClaimResult claimed = await store
            .ClaimAsync(queue, 20, ConformanceDatabase.Lease, cancellationToken)
            .WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The claim took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.Empty(claimed.Claims);
        Assert.False(claimed.MoreClaimable);
    }

    // 100,000 waiting items of a queue that is not scoped, due from an hour on, which the statistics do not know: the
    // look ends within a second, a plain bound that a look reading every waiting item meets as well.
    [Fact]
    [Trait("Category", "Scale")]
    public async Task A_look_at_a_queue_that_is_not_scoped_after_a_burst_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase database = await _database.CreateEmptyDatabaseAsync("UTF8", cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            """
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, due_at, enqueued_at)
            SELECT @queue, 1, 'invoice-' || g, 'invoice-' || g, now() + interval '1 hour' + g * interval '1 millisecond', now()
            FROM generate_series(1, 100000) AS g
            """,
            queue,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.InRange(next.UntilClaimable!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
    }

    // 100,000 finished and 50,000 dead items of a queue, ended in the last minutes, which the statistics do not know: the
    // look, which every batch of a delete pass sends, reads the earliest ended item of each state from the first entry of
    // its range, and ends within a second, a plain bound that a look reading every entry of both ranges meets as well.
    // The next expiry is the finished one, under the default retention of 7 days.
    [Fact]
    [Trait("Category", "Scale")]
    public async Task A_look_at_a_queue_after_a_burst_of_finished_and_dead_items_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase database = await _database.CreateEmptyDatabaseAsync("UTF8", cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            """
            INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at)
            SELECT @queue, CASE WHEN g % 3 = 0 THEN 4 ELSE 3 END, '{}', now(), now(), 1, now(),
                now() - g * interval '1 millisecond'
            FROM generate_series(1, 150000) AS g
            """,
            queue,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.InRange(next.UntilExpired!.Value, queue.FinishedRetention - TimeSpan.FromMinutes(10), queue.FinishedRetention);
    }

    // Turns autovacuum off for both tables, so that their statistics stay as they are now, and takes them.
    private static async Task TakeStatisticsAsync(PostgreSqlDatabase database, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand analyze = connection.CreateCommand();
        analyze.CommandText =
            """
            ALTER TABLE moltaro_work_item SET (autovacuum_enabled = false);
            ALTER TABLE moltaro_work_scope SET (autovacuum_enabled = false);
            ANALYZE moltaro_work_item;
            ANALYZE moltaro_work_scope
            """;

        await analyze.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(
        PostgreSqlDatabase database,
        string sql,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
