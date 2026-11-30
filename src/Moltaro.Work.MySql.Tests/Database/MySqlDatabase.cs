using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

[assembly: AssemblyFixture(typeof(MySqlDatabase))]

namespace Moltaro.Work.MySql.Tests.Database;

// The database of one test run: created empty on the server that MOLTARO_WORK_MYSQL names, given the schema script,
// shared by every test of the run and dropped at its end. Without the variable every test fails, because a provider is
// never tested without its database. A case of the area Schema gets an empty database of its own.
public sealed class MySqlDatabase : ConformanceDatabase, IAsyncLifetime
{
    private const string VariableName = "MOLTARO_WORK_MYSQL";

    private readonly string _name = "moltaro_work_test_" + Guid.NewGuid().ToString("N");

    // The connection string of the server, to create and drop the database; null until the run has created it.
    private string? _serverConnectionString;

    private MySqlDataSource? _dataSource;

    private MySqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("The database of the run has not been created.");

    // The MySQL store refuses every operation after its checks until S15.
    public override bool StoreImplemented => false;

    public async ValueTask InitializeAsync()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await CreateAsync(cancellationToken);

        // MySQL commits every CREATE TABLE at once, so a transaction would not keep a failure from leaving half of the
        // schema behind; the database is dropped at the end of the run either way.
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var apply = new MySqlCommand(MySqlWorkStore.SchemaScript, connection);
        await apply.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        if (_serverConnectionString is null)
        {
            return;
        }

        await using var server = new MySqlConnection(_serverConnectionString);
        await server.OpenAsync();

        await using var drop = new MySqlCommand($"DROP DATABASE `{_name}`", server);
        await drop.ExecuteNonQueryAsync();
    }

    public override async Task<ConformanceDatabase> CreateEmptyDatabaseAsync(CancellationToken cancellationToken)
    {
        var empty = new MySqlDatabase();
        await empty.CreateAsync(cancellationToken);

        return empty;
    }

    public override IWorkStore CreateStore()
    {
        return new MySqlWorkStore(DataSource);
    }

    // S15 counts the store's statements through the ActivitySource of MySqlConnector, with the store's commands told apart by a name of its
    // data source.
    public override IWorkStore CreateStore(StatementCount statements)
    {
        throw new NotSupportedException("Counting the statements of the MySQL store is not implemented yet.");
    }

    // S15 makes a store over a data source of a port where no server listens, as the PostgreSQL project does.
    public override IWorkStore CreateUnreachableStore()
    {
        throw new NotSupportedException("A MySQL store of a server that cannot be reached is not implemented yet.");
    }

    public override async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        return await DataSource.OpenConnectionAsync(cancellationToken);
    }

    // S15 reads the sessions that wait for a lock of blocker's session from the server's own views.
    protected override Task WaitUntilBlockedCoreAsync(DbConnection blocker, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Waiting until a session of MySQL is blocked is not implemented yet.");
    }

    // The one statement of this project that moves the database's clock: every time of the queue's items, NULL
    // staying NULL, is shifted back.
    public override async Task MoveClockAsync(WorkQueue queue, TimeSpan by, CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new MySqlCommand(
            """
            UPDATE moltaro_work_item
            SET due_at = due_at - INTERVAL @microseconds MICROSECOND,
                again_due_at = again_due_at - INTERVAL @microseconds MICROSECOND,
                lease_until = lease_until - INTERVAL @microseconds MICROSECOND,
                enqueued_at = enqueued_at - INTERVAL @microseconds MICROSECOND,
                claimed_at = claimed_at - INTERVAL @microseconds MICROSECOND,
                finished_at = finished_at - INTERVAL @microseconds MICROSECOND
            WHERE queue = @queue
            """,
            connection);
        command.Parameters.AddWithValue("@microseconds", by.Ticks / TimeSpan.TicksPerMicrosecond);
        command.Parameters.AddWithValue("@queue", queue.Name);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Creates the database empty, without the schema, and the data source over it.
    private async Task CreateAsync(CancellationToken cancellationToken)
    {
        string? serverConnectionString = Environment.GetEnvironmentVariable(VariableName);

        if (string.IsNullOrEmpty(serverConnectionString))
        {
            throw new InvalidOperationException(
                $"Set {VariableName} to the connection string of a MySQL 8.4 or later on which the tests may create a database.");
        }

        await using (var server = new MySqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new MySqlCommand($"CREATE DATABASE `{_name}`", server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        _serverConnectionString = serverConnectionString;

        var builder = new MySqlConnectionStringBuilder(serverConnectionString) { Database = _name };
        _dataSource = new MySqlDataSource(builder.ConnectionString);
    }
}
