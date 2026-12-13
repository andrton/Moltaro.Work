using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgreSqlDatabase))]

namespace Moltaro.Work.PostgreSql.Tests.Database;

// The database of one test run: created empty on the server that MOLTARO_WORK_POSTGRESQL names, given the schema
// scripts, shared by every test of the run and dropped at its end. Without the variable every test fails, because a
// provider is never tested without its database. A case of the area Schema gets an empty database of its own.
public sealed class PostgreSqlDatabase : ConformanceDatabase, IAsyncLifetime
{
    private const string VariableName = "MOLTARO_WORK_POSTGRESQL";

    private readonly string _name = "moltaro_work_test_" + Guid.NewGuid().ToString("N");

    // The connection string of the server, to create and drop the database; null until the run has created it.
    private string? _serverConnectionString;

    // The connection string of the database, password included, which the data source no longer shows; null until the
    // run has created it.
    private string? _connectionString;

    private NpgsqlDataSource? _dataSource;

    // Guards _storeDataSources and _listener, which the cases of the run reach at once.
    private readonly Lock _storeLock = new();

    // The data sources of the stores and the connections made for one case, which count their statements or reach no
    // server, disposed with the run.
    private readonly List<NpgsqlDataSource> _storeDataSources = [];

    // Listens to Npgsql's ActivitySource, without which Npgsql runs no filter of its tracing; created with the first
    // counting store and disposed with the run. It samples nothing, so no activity is created.
    private ActivityListener? _listener;

    private NpgsqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("The database of the run has not been created.");

    // The connection string of the database, for a test that needs a data source of its own, such as one of a single
    // connection.
    public string ConnectionString =>
        _connectionString ?? throw new InvalidOperationException("The database of the run has not been created.");

    public async ValueTask InitializeAsync()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await CreateAsync("UTF8", cancellationToken);
        await ApplySchemaScriptAsync(1, cancellationToken);
        await ApplySchemaScriptAsync(2, cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        _listener?.Dispose();

        foreach (NpgsqlDataSource storeDataSource in _storeDataSources)
        {
            await storeDataSource.DisposeAsync();
        }

        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        if (_serverConnectionString is null)
        {
            return;
        }

        await using var server = new NpgsqlConnection(_serverConnectionString);
        await server.OpenAsync();

        await using var drop = new NpgsqlCommand($"DROP DATABASE \"{_name}\" WITH (FORCE)", server);
        await drop.ExecuteNonQueryAsync();
    }

    public override async Task<ConformanceDatabase> CreateEmptyDatabaseAsync(CancellationToken cancellationToken)
    {
        return await CreateEmptyDatabaseAsync("UTF8", cancellationToken);
    }

    // An empty database of its own in the given encoding, for a case of a database that is not in UTF8. The test
    // disposes it, which drops it.
    public async Task<PostgreSqlDatabase> CreateEmptyDatabaseAsync(string encoding, CancellationToken cancellationToken)
    {
        var empty = new PostgreSqlDatabase();
        await empty.CreateAsync(encoding, cancellationToken);

        return empty;
    }

    public override string GetSchemaScript(int version)
    {
        return PostgreSqlWorkStore.GetSchemaScript(version);
    }

    // The script runs in one transaction, so that a failure leaves no half of it behind.
    public override async Task ApplySchemaScriptAsync(int version, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var apply = new NpgsqlCommand(GetSchemaScript(version), connection, transaction);
        await apply.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public override int TransactionRequests => 1;

    public override IWorkStore CreateStore()
    {
        return new PostgreSqlWorkStore(DataSource);
    }

    public override IWorkStore CreateStore(StatementCount statements)
    {
        return new PostgreSqlWorkStore(CreateCountingDataSource(statements));
    }

    public override async Task<DbConnection> OpenConnectionAsync(StatementCount statements, CancellationToken cancellationToken)
    {
        return await CreateCountingDataSource(statements).OpenConnectionAsync(cancellationToken);
    }

    // The run's server, but on port 1 of the loopback address, where no server listens: every connection is refused.
    public override IWorkStore CreateUnreachableStore()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { Host = "127.0.0.1", Port = 1 };
        NpgsqlDataSource dataSource = NpgsqlDataSource.Create(builder);

        lock (_storeLock)
        {
            _storeDataSources.Add(dataSource);
        }

        return new PostgreSqlWorkStore(dataSource);
    }

    public override async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        return await DataSource.OpenConnectionAsync(cancellationToken);
    }

    // Npgsql calls the filters of a data source's tracing once for each command and each batch it executes, and for
    // nothing it sends by itself, such as BEGIN and COMMIT. They count and return false, so that nothing is traced.
    private NpgsqlDataSource CreateCountingDataSource(StatementCount statements)
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString);
        builder.UseLoggerFactory(new TransactionLog(statements, separateBegin: false));
        builder.ConfigureTracing(tracing => tracing
            .ConfigureCommandFilter(_ => Count(statements))
            .ConfigureBatchFilter(_ => Count(statements)));
        NpgsqlDataSource dataSource = builder.Build();

        lock (_storeLock)
        {
            _storeDataSources.Add(dataSource);
            _listener ??= ListenToNpgsql();
        }

        return dataSource;
    }

    // pg_terminate_backend with a timeout waits until the backend has exited, or fails the case after Deadline.
    public override async Task EndSessionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand end = DataSource.CreateCommand("SELECT pg_terminate_backend(@pid, @timeout)");
        end.Parameters.Add(new NpgsqlParameter<int>("pid", ((NpgsqlConnection)connection).ProcessID));
        end.Parameters.Add(new NpgsqlParameter<long>("timeout", (long)Deadline.TotalMilliseconds));

        Assert.True((bool)(await end.ExecuteScalarAsync(cancellationToken))!);
    }

    public override async Task<IsolationLevel> ReadIsolationAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        var npgsqlTransaction = (NpgsqlTransaction)transaction;
        await using var read = new NpgsqlCommand("SHOW transaction_isolation", npgsqlTransaction.Connection, npgsqlTransaction);

        return (string?)await read.ExecuteScalarAsync(cancellationToken) switch
        {
            "read uncommitted" => IsolationLevel.ReadUncommitted,
            "read committed" => IsolationLevel.ReadCommitted,
            "repeatable read" => IsolationLevel.RepeatableRead,
            "serializable" => IsolationLevel.Serializable,
            _ => IsolationLevel.Unspecified,
        };
    }

    // Asks at once, again and again, how many sessions of the server wait for a lock of blocker's backend, directly or
    // behind other sessions that wait for it, until count do: pg_blocking_pids names the backends that hold a lock a
    // session waits for, or are ahead of it in the lock's queue. A session that waits for a row that another session
    // already waits for waits for that session's lock of the row, so it is found through that session.
    protected override async Task WaitUntilBlockedCoreAsync(int count, DbConnection blocker, CancellationToken cancellationToken)
    {
        int blockerProcessId = ((NpgsqlConnection)blocker).ProcessID;
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var blocked = new NpgsqlCommand(
            """
            WITH RECURSIVE waiting (pid) AS (
                SELECT pid FROM pg_stat_activity WHERE @blocker = ANY (pg_blocking_pids(pid))
                UNION
                SELECT activity.pid
                FROM pg_stat_activity AS activity
                JOIN waiting ON waiting.pid = ANY (pg_blocking_pids(activity.pid))
            )
            SELECT COUNT(*) FROM waiting
            """,
            connection);
        blocked.Parameters.Add(new NpgsqlParameter<int>("blocker", blockerProcessId));

        while ((long)(await blocked.ExecuteScalarAsync(cancellationToken))! < count)
        {
        }
    }

    // The one command of this project that moves the database's clock: every time of the queue's items, NULL
    // staying NULL, and the due time of each of its pending reports are shifted back. The shift is whole microseconds,
    // as the store adds its durations: Npgsql sends a TimeSpan of a day or more as an interval of days, which PostgreSQL
    // subtracts as calendar days in the session's time zone.
    public override async Task MoveClockAsync(WorkQueue queue, TimeSpan by, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = DataSource.CreateCommand(
            """
            UPDATE moltaro_work_item
            SET due_at = due_at - @by * interval '1 microsecond',
                again_due_at = again_due_at - @by * interval '1 microsecond',
                lease_until = lease_until - @by * interval '1 microsecond',
                enqueued_at = enqueued_at - @by * interval '1 microsecond',
                claimed_at = claimed_at - @by * interval '1 microsecond',
                finished_at = finished_at - @by * interval '1 microsecond'
            WHERE queue = @queue;

            UPDATE moltaro_work_report
            SET due_at = due_at - @by * interval '1 microsecond'
            WHERE queue = @queue;
            """);
        command.Parameters.Add(new NpgsqlParameter<long>("by", by.Ticks / TimeSpan.TicksPerMicrosecond));
        command.Parameters.AddWithValue("queue", queue.Name);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task InsertDeadAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = DataSource.CreateCommand(
            """
            INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at, reason)
            SELECT @queue, 4, '{}', now(), now(), 1, now(), now() - g * interval '1 millisecond', 'The file is gone.'
            FROM generate_series(1, @count) AS g
            """);
        command.Parameters.AddWithValue("queue", queue.Name);
        command.Parameters.Add(new NpgsqlParameter<int>("count", count));
        command.CommandTimeout = 300;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DateTime> ReadNowAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = DataSource.CreateCommand("SELECT statement_timestamp()");

        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public override async Task<HashSet<long>> ReadKeyHoldersAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = DataSource.CreateCommand(
            "SELECT id FROM moltaro_work_item WHERE queue = @queue AND active_key IS NOT NULL");
        command.Parameters.AddWithValue("queue", queue.Name);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new HashSet<long>();

        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    private static bool Count(StatementCount statements)
    {
        statements.Add();

        return false;
    }

    private static ActivityListener ListenToNpgsql()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
        };
        ActivitySource.AddActivityListener(listener);

        return listener;
    }

    // Creates the database empty, without the schema, with its encoding, and the data source over it. An encoding other
    // than UTF8 has to fit the server's locale, as SQL_ASCII fits every locale.
    private async Task CreateAsync(string encoding, CancellationToken cancellationToken)
    {
        string? serverConnectionString = Environment.GetEnvironmentVariable(VariableName);

        if (string.IsNullOrEmpty(serverConnectionString))
        {
            throw new InvalidOperationException(
                $"Set {VariableName} to the connection string of a PostgreSQL 15 or later on which the tests may create a database.");
        }

        await using (var server = new NpgsqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{_name}\" TEMPLATE template0 ENCODING '{encoding}'",
                server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        _serverConnectionString = serverConnectionString;

        var builder = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = _name };
        _connectionString = builder.ConnectionString;
        _dataSource = NpgsqlDataSource.Create(builder);
    }
}
