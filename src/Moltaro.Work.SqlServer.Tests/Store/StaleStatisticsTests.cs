using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// The claim and the look of a scoped queue, and the look of a queue that is not scoped, after a burst that the table's
// statistics predate, and a large scoped claim that waits for a scope row. SQL Server caches one plan of a statement for
// every queue, compiled for the values it saw first; a plan compiled while a queue was small may scan one side once per
// row of the other, read every entry of an index instead of its first, or lock every row it reads. The store's
// statements are written so that no plan does any of it, and each case of a burst bounds its statement by a second.
// Each case has a database of its own, and so plans of its own: it takes the statistics before the burst, keeps them
// with AUTO_UPDATE_STATISTICS OFF, and runs each statement once on a small queue before the burst, so that the plan it
// caches is that of a small queue. The burst is written with SQL of the case, which is faster than as many enqueues and
// leaves the same rows.
[Collection<RunAloneCollection>]
public sealed class StaleStatisticsTests
{
    // Far more than a bounded statement needs on these rows, and far less than one that scans per row.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(1);

    // The numbers from 1 to @count, for a burst.
    private const string Numbers =
        "(SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS numbers";

    private readonly SqlServerDatabase _database;

    public StaleStatisticsTests(SqlServerDatabase database)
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
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        var options = new WorkQueueOptions { Scoped = true };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        WorkQueue small = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await database.EnqueueCommittedAsync(store, small, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);
        await store.ClaimAsync(small, 10, ConformanceDatabase.Lease, cancellationToken);

        await ExecuteAsync(
            database,
            $"""
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, CONCAT(N'invoice-', g), CONCAT(N'invoice-', g), CONCAT(N'customer-', g % 20),
                DATEADD(millisecond, -g, SYSUTCDATETIME()), SYSUTCDATETIME()
            FROM {Numbers}
            """,
            queue,
            5000,
            cancellationToken);

        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (DbCommand lockFirst = connection.CreateCommand())
        {
            lockFirst.Transaction = transaction;
            lockFirst.CommandText =
                """
                DECLARE @first TABLE (id bigint PRIMARY KEY);

                INSERT INTO @first (id)
                SELECT id
                FROM (
                    SELECT id, ROW_NUMBER() OVER (PARTITION BY scope ORDER BY due_at, id) AS position
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 1
                ) AS ranked
                WHERE position = 1;

                SELECT item.id
                FROM @first AS first
                JOIN moltaro_work_item AS item WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON item.id = first.id;
                """;
            lockFirst.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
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
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        var options = new WorkQueueOptions { Scoped = true };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        WorkQueue small = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await database.EnqueueCommittedAsync(store, small, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);
        await store.ClaimAsync(small, 10, ConformanceDatabase.Lease, cancellationToken);

        await ExecuteAsync(
            database,
            $"""
            DELETE FROM moltaro_work_item WHERE queue = @queue;

            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, CONCAT(N'invoice-', g), CONCAT(N'invoice-', g), CONCAT(N'customer-', (g - 1) / 500),
                DATEADD(millisecond, g - 20000, SYSUTCDATETIME()), SYSUTCDATETIME()
            FROM {Numbers};
            """,
            queue,
            10000,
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
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        var options = new WorkQueueOptions { Scoped = true };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        WorkQueue small = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        await database.EnqueueCommittedAsync(store, queue, "invoice-first", "customer-first", cancellationToken);
        await database.EnqueueCommittedAsync(store, small, "invoice-first", "customer-first", cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);
        await store.GetNextDueAsync(small, cancellationToken);
        await store.ClaimAsync(small, 20, ConformanceDatabase.Lease, cancellationToken);

        // The held items and their scope rows, as claims leave them, then the items behind them.
        await ExecuteAsync(
            database,
            $"""
            DELETE FROM moltaro_work_item WHERE queue = @queue;

            INSERT INTO moltaro_work_item (
                queue, state, item_key, active_key, scope, due_at, enqueued_at, lease_until, fence, attempts, claimed_at)
            SELECT @queue, 2, CONCAT(N'invoice-held-', g), CONCAT(N'invoice-held-', g), CONCAT(N'customer-', g),
                SYSUTCDATETIME(), SYSUTCDATETIME(), DATEADD(hour, 1, SYSUTCDATETIME()), 1, 1, SYSUTCDATETIME()
            FROM {Numbers}
            WHERE g <= 1000;

            INSERT INTO moltaro_work_scope (queue, scope, item_id)
            SELECT queue, scope, id FROM moltaro_work_item WHERE queue = @queue;

            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, CONCAT(N'invoice-', g), CONCAT(N'invoice-', g), CONCAT(N'customer-', g % 1000 + 1),
                DATEADD(millisecond, -g, SYSUTCDATETIME()), SYSUTCDATETIME()
            FROM {Numbers};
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
    [Trait("Category", "Scale")]
    public async Task A_look_at_a_queue_that_is_not_scoped_after_a_burst_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue small = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await database.EnqueueCommittedAsync(store, small, "invoice-first", null, cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);
        await store.GetNextDueAsync(small, cancellationToken);

        await ExecuteAsync(
            database,
            $"""
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, due_at, enqueued_at)
            SELECT @queue, 1, CONCAT(N'invoice-', g), CONCAT(N'invoice-', g),
                DATEADD(millisecond, g, DATEADD(hour, 1, SYSUTCDATETIME())), SYSUTCDATETIME()
            FROM {Numbers}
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
    [Trait("Category", "Scale")]
    public async Task A_look_at_a_queue_after_a_burst_of_finished_and_dead_items_that_the_statistics_predate_ends_within_a_second()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        WorkQueue small = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        await database.EnqueueCommittedAsync(store, small, "import-first", null, cancellationToken);
        await TakeStatisticsAsync(database, cancellationToken);
        await store.GetNextDueAsync(small, cancellationToken);

        await ExecuteAsync(
            database,
            $$"""
            INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at)
            SELECT @queue, CASE WHEN g % 3 = 0 THEN 4 ELSE 3 END, N'{}', SYSUTCDATETIME(), SYSUTCDATETIME(), 1, SYSUTCDATETIME(),
                DATEADD(millisecond, -g, SYSUTCDATETIME())
            FROM {{Numbers}}
            """,
            queue,
            150000,
            cancellationToken);

        var watch = Stopwatch.StartNew();
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.InRange(next.UntilExpired!.Value, queue.FinishedRetention - TimeSpan.FromMinutes(10), queue.FinishedRetention);
    }

    // 2,000 due items in as many scopes, each item and scope numbered in the order of its due time. The scoped claim of
    // 300 is the first statement of its kind on the case's database, so its plan is compiled for that count. An open
    // transaction inserts the scope row of the first item; the claim locks the first 301 items and waits for that row,
    // and meanwhile a claim of one through another store skips them and takes an item beyond the 301st, which the
    // waiting claim does not keep locked. Once the transaction rolled back, the waiting claim takes its 300 items.
    [Fact]
    public async Task A_large_scoped_claim_that_waits_for_a_scope_row_keeps_no_item_beyond_its_count_and_one_more_locked()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase database = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });

        await ExecuteAsync(
            database,
            $"""
            INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
            SELECT @queue, 1, CONCAT(N'invoice-', FORMAT(g, '0000')), CONCAT(N'invoice-', FORMAT(g, '0000')),
                CONCAT(N'customer-', FORMAT(g, '0000')), DATEADD(millisecond, g - 3000, SYSUTCDATETIME()), SYSUTCDATETIME()
            FROM {Numbers}
            """,
            queue,
            2000,
            cancellationToken);

        Task<WorkClaimResult> claiming;
        WorkClaimResult other;

        await using (DbConnection connection = await database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (DbCommand insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText =
                    """
                    INSERT INTO moltaro_work_scope (queue, scope, item_id)
                    SELECT queue, scope, id FROM moltaro_work_item WHERE queue = @queue AND item_key = N'invoice-0001'
                    """;
                insert.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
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
        Assert.True(
            int.Parse(taken.Item.Key!["invoice-".Length..], CultureInfo.InvariantCulture) > 301,
            $"The other claim took {taken.Item.Key}.");

        WorkClaimResult claimed = await claiming;
        Assert.Equal(300, claimed.Claims.Count);
    }

    // Takes the statistics of both tables and turns their automatic update off for the database, so that they stay as
    // they are now and the plans compiled on them are not compiled again.
    private static async Task TakeStatisticsAsync(SqlServerDatabase database, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand analyze = connection.CreateCommand();
        analyze.CommandText =
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            UPDATE STATISTICS moltaro_work_item WITH FULLSCAN;
            UPDATE STATISTICS moltaro_work_scope WITH FULLSCAN;
            """;

        await analyze.ExecuteNonQueryAsync(cancellationToken);
    }

    // Runs the SQL of a burst of count rows for the queue.
    private static async Task ExecuteAsync(
        SqlServerDatabase database,
        string sql,
        WorkQueue queue,
        int count,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
        command.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
