using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// The claim and the look of a scoped queue, and the look of a queue that is not scoped, after a burst that the tables'
// statistics predate, and a large scoped claim that waits for a scope row. Statistics taken while a queue was small may
// make MySQL choose a plan that reads one side once per row of the other, or every entry of an index instead of its
// first; the store's statements are written so that no plan does, and each case of a burst bounds its statement by a
// second. Each case has a database of its own, whose statistics it takes before the burst with ANALYZE TABLE and keeps
// with STATS_AUTO_RECALC = 0. MySQL caches no plan, so no statement runs on a small queue first. The burst is written
// with SQL of the case, which is faster than as many enqueues and leaves the same items; it leaves out the rows of their
// keys, which no claim and no look reads.
[Collection<RunAloneCollection>]
public sealed class StaleStatisticsTests : IClassFixture<MySqlDatabase>
{
    // Far more than a bounded statement needs on these rows, and far less than one that scans per row.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(1);

    // The numbers from 1 to @count, for a burst, as a recursive common table expression whose depth the session allows.
    private const string Numbers =
        """
        SET SESSION cte_max_recursion_depth = 1000000;
        INSERT INTO moltaro_work_item ({0})
        WITH RECURSIVE numbers (g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM numbers WHERE g < @count)
        """;

    private readonly MySqlDatabase _database;

    public StaleStatisticsTests(MySqlDatabase database)
    {
        _database = database;
    }

    // 5,000 due items over 20 scopes, and another transaction locks the first item of each scope, as concurrent claims
    // do: the claim skips them and takes nothing, without scanning the burst once per item.
    [Fact]
    public async Task A_scoped_claim_after_a_burst_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            Burst("queue, state, item_key, scope, due_at, enqueued_at")
            + """
            SELECT @queue, 1, CONCAT('invoice-', g), CONCAT('customer-', g % 20),
                UTC_TIMESTAMP(6) - INTERVAL g * 1000 MICROSECOND, UTC_TIMESTAMP(6)
            FROM numbers
            """,
            queue,
            5000,
            cancellationToken);

        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);

        await using (DbCommand lockFirst = connection.CreateCommand())
        {
            lockFirst.Transaction = transaction;
            lockFirst.CommandText =
                """
                SELECT item.id
                FROM (
                    SELECT id
                    FROM (
                        SELECT id, ROW_NUMBER() OVER (PARTITION BY scope ORDER BY due_at, id) AS position
                        FROM moltaro_work_item
                        WHERE queue = @queue AND state = 1
                    ) AS ranked
                    WHERE position = 1
                ) AS first
                JOIN moltaro_work_item AS item ON item.id = first.id
                FOR UPDATE OF item
                """;
            lockFirst.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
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

    // 5,000 due items over 20 scopes, written in the order of their due times, the items of each scope due in one block:
    // the claim of 20 takes the first item of each scope, without reading the waiting items before an item once per item
    // it passes over. The burst is half the other providers' because the walk reads two index entries per item, and the
    // forced index rules out the plan that their size guards against.
    [Fact]
    public async Task A_scoped_claim_after_a_burst_of_scopes_due_in_blocks_that_the_statistics_predate_takes_one_item_of_each_scope_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(database, "DELETE FROM moltaro_work_item WHERE queue = @queue", queue, 0, cancellationToken);
        await ExecuteAsync(
            database,
            Burst("queue, state, item_key, scope, due_at, enqueued_at")
            + """
            SELECT @queue, 1, CONCAT('invoice-', g), CONCAT('customer-', (g - 1) DIV 250),
                UTC_TIMESTAMP(6) - INTERVAL (10000 - g) * 1000 MICROSECOND, UTC_TIMESTAMP(6)
            FROM numbers
            """,
            queue,
            5000,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkClaimResult claimed = await store
            .ClaimAsync(queue, 20, ConformanceDatabase.Lease, cancellationToken)
            .WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The claim took {watch.Elapsed.TotalMilliseconds} ms.");

        string[] firsts = Enumerable.Range(0, 20).Select(scope => $"invoice-{scope * 250 + 1}").ToArray();
        Assert.Equal(firsts.Order(), claimed.Claims.Select(claim => claim.Item.Key).Order());
    }

    // 1,000 held scopes, none of whose leases has ended, with 20,000 due items behind them, and a scope table whose
    // statistics were taken while it was empty: the look finds no claimable item, and a claim of 20 takes nothing and
    // reports no more claimable work, neither scanning the scope rows once per item.
    [Fact]
    public async Task A_look_at_a_scoped_queue_behind_many_held_scopes_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);

        // The held items and their scope rows, as claims leave them, then the items behind them.
        await ExecuteAsync(database, "DELETE FROM moltaro_work_item WHERE queue = @queue", queue, 0, cancellationToken);
        await ExecuteAsync(
            database,
            Burst("queue, state, item_key, scope, due_at, enqueued_at, lease_until, fence, attempts, claimed_at")
            + """
            SELECT @queue, 2, CONCAT('invoice-held-', g), CONCAT('customer-', g),
                UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) + INTERVAL 1 HOUR, 1, 1, UTC_TIMESTAMP(6)
            FROM numbers;

            INSERT INTO moltaro_work_scope (queue, scope, item_id)
            SELECT queue, scope, id FROM moltaro_work_item WHERE queue = @queue
            """,
            queue,
            1000,
            cancellationToken);
        await ExecuteAsync(
            database,
            Burst("queue, state, item_key, scope, due_at, enqueued_at")
            + """
            SELECT @queue, 1, CONCAT('invoice-', g), CONCAT('customer-', g % 1000 + 1),
                UTC_TIMESTAMP(6) - INTERVAL g * 1000 MICROSECOND, UTC_TIMESTAMP(6)
            FROM numbers
            """,
            queue,
            20000,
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
    public async Task A_look_at_a_queue_that_is_not_scoped_after_a_burst_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            Burst("queue, state, item_key, due_at, enqueued_at")
            + """
            SELECT @queue, 1, CONCAT('invoice-', g),
                UTC_TIMESTAMP(6) + INTERVAL 1 HOUR + INTERVAL g * 1000 MICROSECOND, UTC_TIMESTAMP(6)
            FROM numbers
            """,
            queue,
            100000,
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
    public async Task A_look_at_a_queue_after_a_burst_of_finished_and_dead_items_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        await TakeStatisticsAsync(database, cancellationToken);

        await ExecuteAsync(
            database,
            Burst("queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at")
            + """
            SELECT @queue, CASE WHEN g % 3 = 0 THEN 4 ELSE 3 END, '{}', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 1, UTC_TIMESTAMP(6),
                UTC_TIMESTAMP(6) - INTERVAL g * 1000 MICROSECOND
            FROM numbers
            """,
            queue,
            150000,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.InRange(next.UntilExpired!.Value, queue.FinishedRetention - TimeSpan.FromMinutes(10), queue.FinishedRetention);
    }

    // 2,000 due items in as many scopes, each item and scope numbered in the order of its due time. An open transaction
    // inserts the scope row of the first item; the scoped claim of 300 locks the first 301 items and waits for that row,
    // and meanwhile a claim of one through another store skips them and takes the 302nd, which the
    // waiting claim does not keep locked. Once the transaction rolled back, the waiting claim takes its 300 items.
    [Fact]
    public async Task A_large_scoped_claim_that_waits_for_a_scope_row_keeps_no_item_beyond_its_count_and_one_more_locked()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await CreateDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });

        await ExecuteAsync(
            database,
            Burst("queue, state, item_key, scope, due_at, enqueued_at")
            + """
            SELECT @queue, 1, CONCAT('invoice-', LPAD(g, 4, '0')), CONCAT('customer-', LPAD(g, 4, '0')),
                UTC_TIMESTAMP(6) - INTERVAL (3000 - g) * 1000 MICROSECOND, UTC_TIMESTAMP(6)
            FROM numbers
            """,
            queue,
            2000,
            cancellationToken);

        Task<WorkClaimResult> claiming;
        WorkClaimResult other;

        await using (DbConnection connection = await database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);

            await using (DbCommand insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText =
                    """
                    INSERT INTO moltaro_work_scope (queue, scope, item_id)
                    SELECT queue, scope, id FROM moltaro_work_item WHERE queue = @queue AND item_key = 'invoice-0001'
                    """;
                insert.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            claiming = store.ClaimAsync(queue, 300, ConformanceDatabase.Lease, cancellationToken);
            await database.WaitUntilBlockedAsync(connection, cancellationToken);

            other = await database
                .CreateStore()
                .ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)
                .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
            Assert.False(claiming.IsCompleted);

            await transaction.RollbackAsync(cancellationToken);
        }

        WorkClaim taken = Assert.Single(other.Claims);
        Assert.Equal("invoice-0302", taken.Item.Key);

        WorkClaimResult claimed = await claiming;
        Assert.Equal(300, claimed.Claims.Count);
    }

    private async Task<ConformanceDatabase> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        ConformanceDatabase database = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await database.CreateStore().ApplySchemaAsync(cancellationToken);

        return database;
    }

    // The head of a burst into the columns given, whose SELECT follows.
    private static string Burst(string columns)
    {
        return string.Format(CultureInfo.InvariantCulture, Numbers, columns) + "\n";
    }

    // Takes the statistics of both tables and keeps them from being taken again, so that they stay as they are now.
    private static async Task TakeStatisticsAsync(ConformanceDatabase database, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand analyze = connection.CreateCommand();
        analyze.CommandText =
            """
            ALTER TABLE moltaro_work_item STATS_AUTO_RECALC = 0;
            ALTER TABLE moltaro_work_scope STATS_AUTO_RECALC = 0;
            ANALYZE TABLE moltaro_work_item, moltaro_work_scope;
            """;

        await analyze.ExecuteNonQueryAsync(cancellationToken);
    }

    // Runs the SQL of a burst of count rows for the queue.
    private static async Task ExecuteAsync(
        ConformanceDatabase database,
        string sql,
        WorkQueue queue,
        int count,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        command.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
        command.Parameters.Add(new MySqlParameter("@count", MySqlDbType.Int32) { Value = count });

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
