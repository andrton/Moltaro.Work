using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// ApplySchemaAsync of MySqlWorkStore. As every operation of the store, a token that is already cancelled gives a
// cancelled task before anything else; nothing listens on port 1 of the loopback address, so a call that opened a
// connection would fail. MySQL commits every CREATE TABLE at once, so a call that fails halfway leaves the tables it
// created behind, and the version row alone does not prove that the others exist: the next call creates the tables that
// are missing. What the call applies otherwise is stated by the conformance cases of the area Schema.
public sealed class ApplySchemaTests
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

    [Fact]
    public async Task Applying_the_schema_is_not_supported_yet()
    {
        await using var dataSource = new MySqlDataSource(
            new MySqlConnectionStringBuilder { Server = "127.0.0.1", Port = 1 }.ConnectionString);
        var store = new MySqlWorkStore(dataSource);

        Assert.Throws<NotSupportedException>(() => { _ = store.ApplySchemaAsync(TestContext.Current.CancellationToken); });
    }

    // The script ran up to its item table: the version table and its row exist, the item and scope tables do not.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_call_after_one_that_failed_halfway_creates_the_missing_tables()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        string script = MySqlWorkStore.SchemaScript;

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbCommand half = connection.CreateCommand();
            half.CommandText = script[..script.IndexOf("CREATE TABLE moltaro_work_item", StringComparison.Ordinal)];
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
}
