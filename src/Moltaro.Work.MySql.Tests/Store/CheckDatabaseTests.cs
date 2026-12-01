using Moltaro.Signals;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// The setting that CheckDatabaseAsync of MySqlWorkStore checks besides the schema version: where binary logging is on,
// as on the servers of the run, the store's session logs in ROW format, because a read that skips locked rows is unsafe
// for statement-based replication. The store's data source sets binlog_format to STATEMENT in each session it opens, as
// a server or an application may. A worker calls the check first, and its refusal ends the worker's run.
public sealed class CheckDatabaseTests
{
    private readonly MySqlDatabase _database;

    public CheckDatabaseTests(MySqlDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_session_that_logs_statements_is_refused_naming_the_setting()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using MySqlDataSource dataSource = CreateStatementLoggingDataSource();
        var store = new MySqlWorkStore(dataSource);

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("binlog_format", refused.Message, StringComparison.Ordinal);
        Assert.Contains("STATEMENT", refused.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_worker_whose_session_logs_statements_ends_its_run_with_InvalidOperationException()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using MySqlDataSource dataSource = CreateStatementLoggingDataSource();
        var store = new MySqlWorkStore(dataSource);
        await using SignalHost signals = LoopbackSignalHost.Create();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var worker = new WorkWorker(new WorkClient(store, signals), ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), handler);

        Task run = worker.RunAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Contains("binlog_format", refused.Message, StringComparison.Ordinal);
    }

    // A data source of the run's database whose sessions log in STATEMENT format.
    private MySqlDataSource CreateStatementLoggingDataSource()
    {
        var builder = new MySqlDataSourceBuilder(_database.ConnectionString);
        builder.UseConnectionOpenedCallback(async (context, cancellationToken) =>
        {
            await using var statement = new MySqlCommand("SET SESSION binlog_format = 'STATEMENT'", context.Connection);
            await statement.ExecuteNonQueryAsync(cancellationToken);
        });

        return builder.Build();
    }
}
