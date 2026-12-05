using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// ApplySchemaAsync of MySqlWorkStore. As every operation of the store, a token that is already cancelled gives a
// cancelled task before anything else; nothing listens on port 1 of the loopback address, so a call that opened a
// connection would fail. MySQL commits every CREATE TABLE at once, so a call that fails halfway leaves the tables it
// created behind; each script writes its version last, so the next call, which finds the version before it, runs the
// script again and creates the tables that are missing. The version write of version 2 inserts 2 and deletes 1, and a
// call deletes a row 1 that it finds beside 2. A call whose token is cancelled while it waits ends cancelled
// (docs/storage.md, "Cancellation"). What the call applies otherwise is stated by the conformance cases of the area
// Schema.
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

    // The script of the version ran up to stop, after the scripts before it ran whole: the script of version 1 up to its
    // item table, so that the version table exists without its row and the item and scope tables do not; the script of
    // version 2 up to its version write, so that the table of reports exists while the version is still 1.
    [Theory]
    [InlineData(1, ItemTable)]
    [InlineData(2, VersionWrite2, Skip = SkipReason.NotImplemented)]
    public async Task A_call_after_one_that_failed_halfway_creates_the_missing_tables(int version, string stop)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await ApplyHalfAsync(empty, version, stop, cancellationToken);

        IWorkStore store = empty.CreateStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckDatabaseAsync(cancellationToken));

        await store.ApplySchemaAsync(cancellationToken);

        await store.CheckDatabaseAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        await empty.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // The script of the version ran up to stop, as in the case above, and the row of the version, which a transaction
    // that stays open inserts, as another call or a migration tool does, so the call's write of the version waits for
    // that transaction. The call's token is cancelled once it waits, and its task ends cancelled, whatever MySqlConnector
    // reports of the command it cancelled. Once that transaction rolled back, a new call completes the schema.
    [Theory]
    [InlineData(1, ItemTable)]
    [InlineData(2, VersionWrite2, Skip = SkipReason.NotImplemented)]
    public async Task An_apply_that_waits_for_another_transaction_ends_cancelled_when_its_token_is_cancelled(int version, string stop)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await ApplyHalfAsync(empty, version, stop, cancellationToken);
        IWorkStore store = empty.CreateStore();

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await InsertVersionAsync(transaction, version, cancellationToken);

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

    // Another call, of 0.1 or of this build, ran the script of version 1 up to its version row, which its transaction
    // still holds: the call of this store finds no version, and its insert of the version row waits for that
    // transaction. Once it committed, the call goes on from version 1 and applies step 2.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_call_that_loses_the_row_of_version_1_to_another_call_applies_step_2()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await ApplyHalfAsync(empty, 1, ItemTable, cancellationToken);
        IWorkStore store = empty.CreateStore();

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await InsertVersionAsync(transaction, 1, cancellationToken);

            Task apply = store.ApplySchemaAsync(cancellationToken);
            await empty.WaitUntilBlockedAsync(connection, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await apply.WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
        }

        Assert.Equal([2], await empty.ReadSchemaVersionsAsync(cancellationToken));
    }

    // A run of the script of version 1 that began before the schema reached version 2, by a process of 0.1, inserts
    // its version row after the version write of version 2. The store reads the highest version, so the check accepts
    // the database, and the next call deletes the row 1.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_row_of_version_1_inserted_after_version_2_is_gone_after_the_next_call()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await InsertVersionAsync(transaction, 1, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await store.CheckDatabaseAsync(cancellationToken);
        await store.ApplySchemaAsync(cancellationToken);

        Assert.Equal([2], await empty.ReadSchemaVersionsAsync(cancellationToken));
    }

    // Where a case stops the script of version 1: before its item table.
    private const string ItemTable = "CREATE TABLE IF NOT EXISTS moltaro_work_item";

    // Where a case stops the script of version 2: before its version write.
    private const string VersionWrite2 = "INSERT IGNORE INTO moltaro_work_schema";

    // The scripts before version whole, then the script of version up to stop, as a run that failed there leaves it.
    private static async Task ApplyHalfAsync(ConformanceDatabase empty, int version, string stop, CancellationToken cancellationToken)
    {
        for (int before = 1; before < version; before++)
        {
            await empty.ApplySchemaScriptAsync(before, cancellationToken);
        }

        string script = MySqlWorkStore.GetSchemaScript(version);

        await using DbConnection connection = await empty.OpenConnectionAsync(cancellationToken);
        await using DbCommand half = connection.CreateCommand();
        half.CommandText = script[..script.IndexOf(stop, StringComparison.Ordinal)];
        await half.ExecuteNonQueryAsync(cancellationToken);
    }

    // Inserts the row of version in transaction, as the version write of another call or of a migration tool does.
    private static async Task InsertVersionAsync(DbTransaction transaction, int version, CancellationToken cancellationToken)
    {
        await using DbCommand insert = transaction.Connection!.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"INSERT INTO moltaro_work_schema (version) VALUES ({version})";
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
