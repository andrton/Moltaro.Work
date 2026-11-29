using Moltaro.Signals;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// The setting of the database that CheckDatabaseAsync of PostgreSqlWorkStore checks besides the schema version: the
// database's encoding is UTF8. SQL_ASCII stands for another encoding, because it fits the server's locale. A worker
// calls the check first, and its refusal ends the worker's run.
public sealed class CheckDatabaseTests
{
    private readonly PostgreSqlDatabase _database;

    public CheckDatabaseTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_database_whose_encoding_is_not_UTF8_is_refused_naming_its_encoding()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase other = await _database.CreateEmptyDatabaseAsync("SQL_ASCII", cancellationToken);
        IWorkStore store = other.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("SQL_ASCII", refused.Message, StringComparison.Ordinal);
        Assert.Contains("UTF8", refused.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_worker_on_a_database_whose_encoding_is_not_UTF8_ends_its_run_with_InvalidOperationException()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase other = await _database.CreateEmptyDatabaseAsync("SQL_ASCII", cancellationToken);
        IWorkStore store = other.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        await using SignalHost signals = LoopbackSignalHost.Create();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var worker = new WorkWorker(new WorkClient(store, signals), ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), handler);

        Task run = worker.RunAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Contains("SQL_ASCII", refused.Message, StringComparison.Ordinal);
    }
}
