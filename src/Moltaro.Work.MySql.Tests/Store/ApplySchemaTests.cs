using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// ApplySchemaAsync of MySqlWorkStore. As every operation of the store, a token that is already cancelled gives a
// cancelled task before anything else; nothing listens on port 1 of the loopback address, so a call that opened a
// connection would fail. MySQL commits every CREATE TABLE at once, so a call that fails halfway leaves the tables it
// created behind; the script writes its version row last, so the next call, which finds no row, creates the tables that
// are missing. A call whose token is cancelled while it waits ends cancelled (Q4). What the call applies otherwise is
// stated by the conformance cases of the area Schema.
public sealed class ApplySchemaTests : IClassFixture<MySqlDatabase>
{
    private readonly MySqlDatabase _database;

    public ApplySchemaTests(MySqlDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        await using var dataSource = new MySqlDataSource(
            new MySqlConnectionStringBuilder { Server = "127.0.0.1", Port = 1 }.ConnectionString);
        var store = new MySqlWorkStore(dataSource);

        Task apply = store.ApplySchemaAsync(new CancellationToken(canceled: true));

        Assert.True(apply.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
    }

    // The script ran up to its item table: the version table exists without its row, the item and scope tables do not.
    [Fact]
    public async Task A_call_after_one_that_failed_halfway_creates_the_missing_tables()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        string script = MySqlWorkStore.SchemaScript;

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbCommand half = connection.CreateCommand();
            half.CommandText = script[..script.IndexOf("CREATE TABLE IF NOT EXISTS moltaro_work_item", StringComparison.Ordinal)];
            await half.ExecuteNonQueryAsync(cancellationToken);
        }

        IWorkStore store = empty.CreateStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckDatabaseAsync(cancellationToken));

        await store.ApplySchemaAsync(cancellationToken);

        await store.CheckDatabaseAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await empty.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // The version table exists without its row, which a transaction that stays open inserts, as another call or a
    // migration tool does, so the call's insert of the version row waits for that transaction. The call's token is
    // cancelled once it waits, and its task ends cancelled, whatever MySqlConnector reports of the command it cancelled.
    // Once that transaction rolled back, a new call completes the schema.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_apply_that_waits_for_another_transaction_ends_cancelled_when_its_token_is_cancelled()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        string script = MySqlWorkStore.SchemaScript;
        IWorkStore store = empty.CreateStore();

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbCommand versionTable = connection.CreateCommand();
            versionTable.CommandText = script[..script.IndexOf("CREATE TABLE IF NOT EXISTS moltaro_work_item", StringComparison.Ordinal)];
            await versionTable.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (DbCommand insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO moltaro_work_schema (version) VALUES (1)";
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            Task apply = store.ApplySchemaAsync(cancellation.Token);
            await empty.WaitUntilBlockedAsync(connection, cancellationToken);
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply.WaitAsync(ConformanceDatabase.Deadline, cancellationToken));
            Assert.True(apply.IsCanceled);
            await transaction.RollbackAsync(cancellationToken);
        }

        await store.ApplySchemaAsync(cancellationToken);
        await store.CheckDatabaseAsync(cancellationToken);
    }
}
