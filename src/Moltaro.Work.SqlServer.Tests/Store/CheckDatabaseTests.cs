using Moltaro.Signals;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.SqlServer.Tests.Store;

// The setting of the database that CheckDatabaseAsync of SqlServerWorkStore checks besides the schema version:
// READ_COMMITTED_SNAPSHOT is ON. A worker calls the check first, and its refusal ends the worker's run.
public sealed class CheckDatabaseTests
{
    private readonly SqlServerDatabase _database;

    public CheckDatabaseTests(SqlServerDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_database_without_READ_COMMITTED_SNAPSHOT_is_refused_naming_the_setting()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase other = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: false, cancellationToken);
        IWorkStore store = other.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("READ_COMMITTED_SNAPSHOT", refused.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_worker_on_a_database_without_READ_COMMITTED_SNAPSHOT_ends_its_run_with_InvalidOperationException()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqlServerDatabase other = await _database.CreateEmptyDatabaseAsync(readCommittedSnapshot: false, cancellationToken);
        IWorkStore store = other.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        await using SignalHost signals = LoopbackSignalHost.Create();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var worker = new WorkWorker(new WorkClient(store, signals), ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), handler);

        Task run = worker.RunAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Contains("READ_COMMITTED_SNAPSHOT", refused.Message, StringComparison.Ordinal);
    }
}
