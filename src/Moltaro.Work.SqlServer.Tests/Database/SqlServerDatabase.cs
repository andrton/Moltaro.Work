using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

[assembly: AssemblyFixture(typeof(SqlServerDatabase))]

namespace Moltaro.Work.SqlServer.Tests.Database;

// The database of one test run: created empty on the server that MOLTARO_WORK_SQLSERVER names, with
// READ_COMMITTED_SNAPSHOT ON as the store needs it, given the schema scripts, shared by every test of the run and dropped
// at its end. Without the variable every test fails, because a provider is never tested without its database. A case of
// the area Schema gets an empty database of its own.
public sealed class SqlServerDatabase : ConformanceDatabase, IAsyncLifetime
{
    private const string VariableName = "MOLTARO_WORK_SQLSERVER";

    private readonly string _name = "moltaro_work_test_" + Guid.NewGuid().ToString("N");

    // The connection string of the server, to create and drop the database; null until the run has created it.
    private string? _serverConnectionString;

    // The connection string of the database, password included, which the data source no longer shows; null until the
    // run has created it.
    private string? _connectionString;

    private DbDataSource? _dataSource;

    // Guards _storeDataSources, _statements and _commands, which the cases of the run reach at once.
    private readonly Lock _storeLock = new();

    // The data sources of the stores and the connections made for one case, which count their statements or reach no
    // server, disposed with the run.
    private readonly List<DbDataSource> _storeDataSources = [];

    // The count of each counting store, by the Application Name of its data source's connections.
    private readonly Dictionary<string, StatementCount> _statements = new(StringComparer.Ordinal);

    // The one subscription to the diagnostics of Microsoft.Data.SqlClient, made with the first counting store and
    // disposed with the run.
    private SqlClientCommandObserver? _commands;

    private DbDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("The database of the run has not been created.");

    // The connection string of the database, for a test that needs a data source or a connection of its own.
    public string ConnectionString =>
        _connectionString ?? throw new InvalidOperationException("The database of the run has not been created.");

    public async ValueTask InitializeAsync()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await CreateAsync(readCommittedSnapshot: true, cancellationToken);
        await ApplySchemaScriptAsync(1, cancellationToken);
        await ApplySchemaScriptAsync(2, cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        _commands?.Dispose();

        foreach (DbDataSource storeDataSource in _storeDataSources)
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

        await using var server = new SqlConnection(_serverConnectionString);
        await server.OpenAsync();

        // The pool still holds connections to the database; SINGLE_USER closes them, so that the drop does not wait.
        await using var drop = new SqlCommand(
            $"ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}];",
            server);
        await drop.ExecuteNonQueryAsync();
    }

    public override async Task<ConformanceDatabase> CreateEmptyDatabaseAsync(CancellationToken cancellationToken)
    {
        return await CreateEmptyDatabaseAsync(readCommittedSnapshot: true, cancellationToken);
    }

    // An empty database of its own, with READ_COMMITTED_SNAPSHOT as given, for a case of a database without it. The
    // test disposes it, which drops it.
    public async Task<SqlServerDatabase> CreateEmptyDatabaseAsync(bool readCommittedSnapshot, CancellationToken cancellationToken)
    {
        var empty = new SqlServerDatabase();
        await empty.CreateAsync(readCommittedSnapshot, cancellationToken);

        return empty;
    }

    public override string GetSchemaScript(int version)
    {
        return SqlServerWorkStore.GetSchemaScript(version);
    }

    // The script runs in one transaction, so that a failure leaves no half of it behind.
    public override async Task ApplySchemaScriptAsync(int version, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using DbCommand apply = connection.CreateCommand();
        apply.Transaction = transaction;
        apply.CommandText = GetSchemaScript(version);
        await apply.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public override IWorkStore CreateStore()
    {
        return new SqlServerWorkStore(DataSource);
    }

    public override IWorkStore CreateStore(StatementCount statements)
    {
        return new SqlServerWorkStore(CreateCountingDataSource(statements));
    }

    // A connection of a pool of its own, which no transaction has used, so a transaction that names no isolation runs
    // at READ COMMITTED.
    public override async Task<DbConnection> OpenConnectionAsync(StatementCount statements, CancellationToken cancellationToken)
    {
        return await CreateCountingDataSource(statements).OpenConnectionAsync(cancellationToken);
    }

    // The run's server, but on port 1 of the loopback address, where no server listens: every connection is refused,
    // within the second of its connect timeout.
    public override IWorkStore CreateUnreachableStore()
    {
        var builder = new SqlConnectionStringBuilder(ConnectionString) { DataSource = "127.0.0.1,1", ConnectTimeout = 1 };
        DbDataSource dataSource = SqlClientFactory.Instance.CreateDataSource(builder.ConnectionString);

        lock (_storeLock)
        {
            _storeDataSources.Add(dataSource);
        }

        return new SqlServerWorkStore(dataSource);
    }

    // A pooled connection keeps the isolation level of its last transaction, which Microsoft.Data.SqlClient does not
    // reset, so a connection that a case gets is set to READ COMMITTED: a transaction that names no isolation runs at it,
    // as it would on a new connection.
    public override async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        DbConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);

        await using (DbCommand readCommitted = connection.CreateCommand())
        {
            readCommitted.CommandText = "SET TRANSACTION ISOLATION LEVEL READ COMMITTED";
            await readCommitted.ExecuteNonQueryAsync(cancellationToken);
        }

        return connection;
    }

    // The data source names its connections with an Application Name of their own, which also gives them a pool of their
    // own. SqlClientCommandObserver hands this project every command that Microsoft.Data.SqlClient sends, and the count
    // of the data source whose connection sent it adds one.
    private DbDataSource CreateCountingDataSource(StatementCount statements)
    {
        string applicationName = "moltaro-work-statements-" + Guid.NewGuid().ToString("N");
        var builder = new SqlConnectionStringBuilder(ConnectionString) { ApplicationName = applicationName };
        DbDataSource dataSource = SqlClientFactory.Instance.CreateDataSource(builder.ConnectionString);

        lock (_storeLock)
        {
            _storeDataSources.Add(dataSource);
            _statements.Add(applicationName, statements);
            _commands ??= new SqlClientCommandObserver(Count);
        }

        return dataSource;
    }

    // KILL takes the session's id as a literal. The server rolls the session's transaction back and ends the session;
    // the connection's next command fails.
    public override async Task EndSessionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        int session = ((SqlConnection)connection).ServerProcessId;
        await using DbConnection killer = await DataSource.OpenConnectionAsync(cancellationToken);
        await using DbCommand kill = killer.CreateCommand();
        kill.CommandText = "KILL " + session.ToString(CultureInfo.InvariantCulture);

        await kill.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<IsolationLevel> ReadIsolationAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        var sqlTransaction = (SqlTransaction)transaction;
        await using var read = new SqlCommand(
            "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID",
            sqlTransaction.Connection,
            sqlTransaction);

        return Convert.ToInt32(await read.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) switch
        {
            1 => IsolationLevel.ReadUncommitted,
            2 => IsolationLevel.ReadCommitted,
            3 => IsolationLevel.RepeatableRead,
            4 => IsolationLevel.Serializable,
            5 => IsolationLevel.Snapshot,
            _ => IsolationLevel.Unspecified,
        };
    }

    // Completes once count sessions of the server, other than the session of except, wait for a lock that the session
    // of one of blockers holds, also one queued behind another session that waits for it, at most Deadline after its
    // call: a case of this project that orders several sessions waits for each of them so.
    public async Task WaitUntilBlockedAsync(
        int count,
        IReadOnlyList<DbConnection> blockers,
        DbConnection? except,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = StartDeadline(cancellationToken);

        await WaitForBlockedRequestsAsync(count, blockers, except, deadline.Token);
    }

    protected override Task WaitUntilBlockedCoreAsync(int count, DbConnection blocker, CancellationToken cancellationToken)
    {
        return WaitForBlockedRequestsAsync(count, [blocker], except: null, cancellationToken);
    }

    // Asks at once, again and again, how many sessions of the server wait for a lock of one of the blockers' sessions,
    // also through a chain of waiters, leaving out except's session, until count do: blocking_session_id names the
    // session that a request waits for, which is the session queued ahead of it where it waits behind another waiter.
    // The loop follows the chain one link per statement and adds each session once, so a cycle ends it. The batch reads
    // at READ COMMITTED, whatever the pooled connection last ran at.
    private async Task WaitForBlockedRequestsAsync(
        int count,
        IReadOnlyList<DbConnection> blockers,
        DbConnection? except,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var blocked = new SqlCommand(
            $"""
            SET NOCOUNT ON;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

            DECLARE @waiting TABLE (session_id int PRIMARY KEY);

            INSERT INTO @waiting (session_id)
            SELECT DISTINCT session_id
            FROM sys.dm_exec_requests
            WHERE blocking_session_id IN ({string.Join(", ", blockers.Select((_, index) => $"@blocker{index}"))})
                AND session_id <> @except;

            WHILE @@ROWCOUNT > 0
                INSERT INTO @waiting (session_id)
                SELECT DISTINCT request.session_id
                FROM sys.dm_exec_requests AS request
                JOIN @waiting AS waiting ON waiting.session_id = request.blocking_session_id
                WHERE request.session_id <> @except
                    AND NOT EXISTS (SELECT 1 FROM @waiting AS known WHERE known.session_id = request.session_id);

            SELECT COUNT(*) FROM @waiting;
            """,
            (SqlConnection)connection);

        for (int index = 0; index < blockers.Count; index++)
        {
            blocked.Parameters.Add(new SqlParameter($"@blocker{index}", SqlDbType.Int) { Value = ((SqlConnection)blockers[index]).ServerProcessId });
        }

        blocked.Parameters.Add(new SqlParameter("@except", SqlDbType.Int) { Value = (except as SqlConnection)?.ServerProcessId ?? 0 });

        while ((int)(await blocked.ExecuteScalarAsync(cancellationToken))! < count)
        {
        }
    }

    // The one batch of this project that moves the database's clock: every time of the queue's items, NULL staying
    // NULL, and the due time of each of its pending reports are shifted back. DATEADD takes an int, which holds the
    // microseconds of about 35 minutes only, so the shift is given as whole seconds and the microseconds left over. The
    // items and the reports of the queue are found on the statement's snapshot and updated through the primary key: no
    // index of the items begins with the queue alone, and an update that scanned a table would lock, and wait for, the
    // rows of the other cases' queues, which their open transactions keep locked. The batch runs at READ COMMITTED,
    // whatever the pooled connection last ran at, for a snapshot to read.
    public override async Task MoveClockAsync(WorkQueue queue, TimeSpan by, CancellationToken cancellationToken)
    {
        await using DbCommand command = DataSource.CreateCommand(
            """
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

            DECLARE @moved TABLE (id bigint PRIMARY KEY);

            INSERT INTO @moved (id)
            SELECT id FROM moltaro_work_item WHERE queue = @queue;

            UPDATE item
            SET due_at = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, due_at)),
                again_due_at = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, again_due_at)),
                lease_until = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, lease_until)),
                enqueued_at = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, enqueued_at)),
                claimed_at = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, claimed_at)),
                finished_at = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, finished_at))
            FROM @moved AS moved
            JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = moved.id;

            DECLARE @reports TABLE (item_id bigint PRIMARY KEY);

            INSERT INTO @reports (item_id)
            SELECT item_id FROM moltaro_work_report WHERE queue = @queue;

            UPDATE report
            SET due_at = DATEADD(microsecond, -@microseconds, DATEADD(second, -@seconds, due_at))
            FROM @reports AS moved
            JOIN moltaro_work_report AS report WITH (FORCESEEK) ON report.item_id = moved.item_id;
            """);
        command.Parameters.Add(new SqlParameter("@seconds", SqlDbType.Int) { Value = checked((int)(by.Ticks / TimeSpan.TicksPerSecond)) });
        command.Parameters.Add(new SqlParameter("@microseconds", SqlDbType.Int) { Value = (int)(by.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond) });
        command.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // The rows are numbered from a cross join of a catalog view with itself, which has far more rows than a case needs.
    public override async Task InsertDeadAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        await using DbCommand command = DataSource.CreateCommand(
            """
            INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at, reason)
            SELECT @queue, 4, N'{}', SYSUTCDATETIME(), SYSUTCDATETIME(), 1, SYSUTCDATETIME(), DATEADD(millisecond, -g, SYSUTCDATETIME()),
                N'The file is gone.'
            FROM (
                SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
            ) AS numbers
            """);
        command.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
        command.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
        command.CommandTimeout = 300;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DateTime> ReadNowAsync(CancellationToken cancellationToken)
    {
        await using DbCommand command = DataSource.CreateCommand("SELECT SYSUTCDATETIME()");

        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public override async Task<HashSet<long>> ReadKeyHoldersAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbCommand command = DataSource.CreateCommand(
            "SELECT id FROM moltaro_work_item WHERE queue = @queue AND active_key IS NOT NULL");
        command.Parameters.Add(new SqlParameter("@queue", SqlDbType.VarChar, 100) { Value = queue.Name });
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new HashSet<long>();

        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    // Adds one to the count of the store whose connection sent the command, and to none for a command of another
    // connection. Called on the thread that sends the command, by every connection of the process.
    private void Count(SqlConnection connection, bool commit)
    {
        string applicationName = new SqlConnectionStringBuilder(connection.ConnectionString).ApplicationName;
        StatementCount? statements;

        lock (_storeLock)
        {
            _statements.TryGetValue(applicationName, out statements);
        }

        if (commit)
        {
            // Each committed SqlTransaction required a separate begin request too.
            statements?.AddTransactionRequests(2);
        }
        else
        {
            statements?.Add();
        }
    }

    // Creates the database empty, with READ_COMMITTED_SNAPSHOT as given and without the schema, and the data source over
    // it.
    private async Task CreateAsync(bool readCommittedSnapshot, CancellationToken cancellationToken)
    {
        string? serverConnectionString = Environment.GetEnvironmentVariable(VariableName);

        if (string.IsNullOrEmpty(serverConnectionString))
        {
            throw new InvalidOperationException(
                $"Set {VariableName} to the connection string of a SQL Server 2019 or later on which the tests may create a database.");
        }

        await using (var server = new SqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new SqlCommand(
                $"CREATE DATABASE [{_name}]; ALTER DATABASE [{_name}] SET READ_COMMITTED_SNAPSHOT {(readCommittedSnapshot ? "ON" : "OFF")};",
                server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        _serverConnectionString = serverConnectionString;

        var builder = new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = _name };
        _connectionString = builder.ConnectionString;
        _dataSource = SqlClientFactory.Instance.CreateDataSource(builder.ConnectionString);
    }
}
