using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Database;

// The database of one test class: created empty on the server that MOLTARO_WORK_MYSQL names, given the schema scripts,
// shared by the cases of the class and dropped after them. Without the variable every test fails, because a provider is
// never tested without its database. A case of the area Schema gets an empty database of its own. The cases of a class
// run one after another, so no case of another class writes to its tables: at REPEATABLE READ InnoDB may copy the
// record locks of a caller's transaction that a case holds open as gap locks when a page splits, and another case's
// enqueues, splitting pages next to them, could then wait for that transaction.
//
// The data source resets each pooled connection, ConnectionReset, so that a statement of a case outside a transaction
// runs at the server's default, REPEATABLE READ, as on a new connection: MySqlConnector sets the level of each
// transaction it begins, REPEATABLE READ where none is named, for the whole session.
public sealed class MySqlDatabase : ConformanceDatabase, IAsyncLifetime
{
    private const string VariableName = "MOLTARO_WORK_MYSQL";

    private readonly string _name = "moltaro_work_test_" + Guid.NewGuid().ToString("N");

    // The connection string of the server, to create and drop the database; null until the database is created.
    private string? _serverConnectionString;

    // The connection string of the database, password included, which the data source no longer shows; null until the
    // database is created.
    private string? _connectionString;

    private MySqlDataSource? _dataSource;

    // Guards _storeDataSources, _statements and _listener, which several threads reach at once: the listener hears the
    // commands of every connection of the process.
    private readonly Lock _storeLock = new();

    // The data sources of the stores and the connections made for one case, which count their statements or reach no
    // server, disposed with the database.
    private readonly List<MySqlDataSource> _storeDataSources = [];

    // The count of each counting store, by the server's id of each connection that its data source opened: the
    // activities of MySqlConnector name the connection, not the data source.
    private readonly Dictionary<long, StatementCount> _statements = [];

    // Listens to MySqlConnector's ActivitySource, which traces each command, without creating an activity; made with the
    // first counting store and disposed with the database.
    private ActivityListener? _listener;

    private MySqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("The database has not been created.");

    // The connection string of the database, for a test that needs a data source of its own.
    public string ConnectionString =>
        _connectionString ?? throw new InvalidOperationException("The database has not been created.");

    public async ValueTask InitializeAsync()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await CreateAsync(cancellationToken);
        await ApplySchemaScriptAsync(1, cancellationToken);
        await ApplySchemaScriptAsync(2, cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        _listener?.Dispose();

        foreach (MySqlDataSource storeDataSource in _storeDataSources)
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

    public override string GetSchemaScript(int version)
    {
        return MySqlWorkStore.GetSchemaScript(version);
    }

    // MySQL commits every CREATE TABLE at once, so a transaction would not keep a failure from leaving half of the script
    // behind; the database is dropped after the cases of its class either way.
    public override async Task ApplySchemaScriptAsync(int version, CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var apply = new MySqlCommand(GetSchemaScript(version), connection);
        await apply.ExecuteNonQueryAsync(cancellationToken);
    }

    public override IWorkStore CreateStore()
    {
        return new MySqlWorkStore(DataSource);
    }

    public override IWorkStore CreateStore(StatementCount statements)
    {
        return new MySqlWorkStore(CreateCountingDataSource(statements));
    }

    public override async Task<DbConnection> OpenConnectionAsync(StatementCount statements, CancellationToken cancellationToken)
    {
        return await CreateCountingDataSource(statements).OpenConnectionAsync(cancellationToken);
    }

    // The database's server, but on port 1 of the loopback address, where no server listens: every connection is refused.
    public override IWorkStore CreateUnreachableStore()
    {
        var builder = new MySqlConnectionStringBuilder(ConnectionString) { Server = "127.0.0.1", Port = 1 };
        var dataSource = new MySqlDataSource(builder.ConnectionString);

        lock (_storeLock)
        {
            _storeDataSources.Add(dataSource);
        }

        return new MySqlWorkStore(dataSource);
    }

    public override async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        return await DataSource.OpenConnectionAsync(cancellationToken);
    }

    // The data source tells this project the server's id of each connection it opens, new or taken from its pool.
    // MySqlConnector traces each command as an activity "Execute" that carries that id, and the COMMIT of a transaction
    // as "Commit"; its BEGIN it does not trace. The listener counts each "Execute" of a connection of a counting data
    // source when it is asked whether to sample it, and samples nothing, so no activity is created.
    private MySqlDataSource CreateCountingDataSource(StatementCount statements)
    {
        var builder = new MySqlDataSourceBuilder(ConnectionString);
        builder.UseLoggerFactory(new TransactionLog(statements, separateBegin: true));
        builder.UseConnectionOpenedCallback((context, _) =>
        {
            lock (_storeLock)
            {
                _statements[context.Connection.ServerThread] = statements;
            }

            return ValueTask.CompletedTask;
        });
        MySqlDataSource dataSource = builder.Build();

        lock (_storeLock)
        {
            _storeDataSources.Add(dataSource);
            _listener ??= ListenToMySqlConnector();
        }

        return dataSource;
    }

    // KILL takes the connection's id as a literal, and only marks the connection to be killed; the case waits until its
    // thread is gone, asking at once, again and again, so that the server has rolled its transaction back.
    public override async Task EndSessionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        // At most Deadline, so that a session that the server never ends fails the case instead of holding the run.
        using CancellationTokenSource deadline = StartDeadline(cancellationToken);
        long thread = ((MySqlConnection)connection).ServerThread;
        await using MySqlConnection killer = await DataSource.OpenConnectionAsync(deadline.Token);
        await using var kill = new MySqlCommand("KILL " + thread.ToString(CultureInfo.InvariantCulture), killer);
        await kill.ExecuteNonQueryAsync(deadline.Token);

        await using var alive = new MySqlCommand(
            "SELECT COUNT(*) FROM performance_schema.threads WHERE PROCESSLIST_ID = @thread",
            killer);
        alive.Parameters.Add(new MySqlParameter("@thread", MySqlDbType.Int64) { Value = thread });

        while (Convert.ToInt64(await alive.ExecuteScalarAsync(deadline.Token), CultureInfo.InvariantCulture) > 0)
        {
        }
    }

    public override async Task<IsolationLevel> ReadIsolationAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        var mySqlTransaction = (MySqlTransaction)transaction;
        await using var read = new MySqlCommand("SELECT @@transaction_isolation", mySqlTransaction.Connection, mySqlTransaction);

        return (string?)await read.ExecuteScalarAsync(cancellationToken) switch
        {
            "READ-UNCOMMITTED" => IsolationLevel.ReadUncommitted,
            "READ-COMMITTED" => IsolationLevel.ReadCommitted,
            "REPEATABLE-READ" => IsolationLevel.RepeatableRead,
            "SERIALIZABLE" => IsolationLevel.Serializable,
            _ => IsolationLevel.Unspecified,
        };
    }

    // Asks at once, again and again, how many transactions of the server wait for a lock of the blocker's transaction,
    // or for one that a transaction ahead of them in the lock's queue asks for, until count do. data_lock_waits names the
    // transaction that blocks a wait and the one that waits. The blocker's thread comes from the lock that its
    // transaction holds on the table: a transaction takes it itself, while a lock on a row that InnoDB converts from an
    // implicit one, as that of an uncommitted insert, carries the thread of the transaction that converted it, the
    // waiting one. information_schema.innodb_trx would name each transaction's session as well, but InnoDB refreshes it
    // only once it was not read for 100 ms, so a query that asks again at once would read it stale for ever. The views
    // of performance_schema take no lock.
    protected override async Task WaitUntilBlockedCoreAsync(int count, DbConnection blocker, CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var blocked = new MySqlCommand(
            """
            SELECT COUNT(DISTINCT wait.REQUESTING_ENGINE_TRANSACTION_ID)
            FROM performance_schema.data_lock_waits AS wait
            JOIN performance_schema.data_locks AS blocking
                ON blocking.ENGINE_TRANSACTION_ID = wait.BLOCKING_ENGINE_TRANSACTION_ID AND blocking.LOCK_TYPE = 'TABLE'
            JOIN performance_schema.threads AS blocking_thread ON blocking_thread.THREAD_ID = blocking.THREAD_ID
            WHERE blocking_thread.PROCESSLIST_ID = @blocker
            """,
            connection);
        blocked.Parameters.Add(new MySqlParameter("@blocker", MySqlDbType.Int64) { Value = ((MySqlConnection)blocker).ServerThread });

        while ((long)(await blocked.ExecuteScalarAsync(cancellationToken))! < count)
        {
        }
    }

    // The one operation of this project that moves the database's clock: every time of the queue's items, NULL staying
    // NULL, and the due time of each of its pending reports are shifted back, by whole microseconds, as the store adds
    // its durations. It runs at READ COMMITTED, whatever the server's default, so that it locks the queue's rows alone
    // and no gap. The queue's items and reports are read first by a consistent read, which locks nothing, and then
    // updated through the primary key, which locks each row before its entries of the indexes, as the store's writes
    // do: so the update waits for no row of another case's queue, and never deadlocks with a heartbeat or a write of the
    // queue's own items, which a locking read of an index that begins with the queue, taking its entries before the
    // rows, did.
    public override async Task MoveClockAsync(WorkQueue queue, TimeSpan by, CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using MySqlTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var ids = new List<long>();

        await using (var read = new MySqlCommand("SELECT id FROM moltaro_work_item WHERE queue = @queue", connection, transaction))
        {
            read.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
            await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        if (ids.Count > 0)
        {
            await using var command = new MySqlCommand(
                $"""
                UPDATE moltaro_work_item
                SET due_at = due_at - INTERVAL @microseconds MICROSECOND,
                    again_due_at = again_due_at - INTERVAL @microseconds MICROSECOND,
                    lease_until = lease_until - INTERVAL @microseconds MICROSECOND,
                    enqueued_at = enqueued_at - INTERVAL @microseconds MICROSECOND,
                    claimed_at = claimed_at - INTERVAL @microseconds MICROSECOND,
                    finished_at = finished_at - INTERVAL @microseconds MICROSECOND
                WHERE id IN ({string.Join(", ", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                """,
                connection,
                transaction);
            command.Parameters.Add(new MySqlParameter("@microseconds", MySqlDbType.Int64) { Value = by.Ticks / TimeSpan.TicksPerMicrosecond });

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var reports = new List<long>();

        await using (var read = new MySqlCommand("SELECT item_id FROM moltaro_work_report WHERE queue = @queue", connection, transaction))
        {
            read.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
            await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                reports.Add(reader.GetInt64(0));
            }
        }

        if (reports.Count > 0)
        {
            await using var command = new MySqlCommand(
                $"""
                UPDATE moltaro_work_report
                SET due_at = due_at - INTERVAL @microseconds MICROSECOND
                WHERE item_id IN ({string.Join(", ", reports.Select(id => id.ToString(CultureInfo.InvariantCulture)))})
                """,
                connection,
                transaction);
            command.Parameters.Add(new MySqlParameter("@microseconds", MySqlDbType.Int64) { Value = by.Ticks / TimeSpan.TicksPerMicrosecond });

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // The recursion that numbers the rows is as deep as count, beyond the server's default of 1,000.
    public override async Task InsertDeadAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new MySqlCommand(
            """
            SET SESSION cte_max_recursion_depth = @count;
            INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at, reason)
            WITH RECURSIVE numbers (g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM numbers WHERE g < @count)
            SELECT @queue, 4, '{}', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 1, UTC_TIMESTAMP(6),
                UTC_TIMESTAMP(6) - INTERVAL g * 1000 MICROSECOND, 'The file is gone.'
            FROM numbers
            """,
            connection);
        command.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
        command.Parameters.Add(new MySqlParameter("@count", MySqlDbType.Int32) { Value = count });
        command.CommandTimeout = 300;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DateTime> ReadNowAsync(CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new MySqlCommand("SELECT UTC_TIMESTAMP(6)", connection);

        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // An item holds its key while the key's row exists and the row that names the item has that key.
    public override async Task<HashSet<long>> ReadKeyHoldersAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await DataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new MySqlCommand(
            """
            SELECT held_item.item_id
            FROM moltaro_work_key_item AS held_item
            JOIN moltaro_work_active_key AS held_key ON held_key.queue = held_item.queue AND held_key.item_key = held_item.item_key
            WHERE held_item.queue = @queue
            """,
            connection);
        command.Parameters.Add(new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name });
        await using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new HashSet<long>();

        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    // Adds one to the count of the store whose connection executes the command, and to none for a command of another
    // connection or for anything else MySqlConnector traces. Called on the thread that sends the command, by every
    // connection of the process.
    private void Count(ref ActivityCreationOptions<ActivityContext> options)
    {
        if (options.Name != "Execute" || options.Tags is null)
        {
            return;
        }

        foreach (KeyValuePair<string, object?> tag in options.Tags)
        {
            if (tag.Key == "db.connection_id" && tag.Value is not null)
            {
                long connectionId = Convert.ToInt64(tag.Value, CultureInfo.InvariantCulture);
                StatementCount? statements;

                lock (_storeLock)
                {
                    _statements.TryGetValue(connectionId, out statements);
                }

                statements?.Add();

                return;
            }
        }
    }

    private ActivityListener ListenToMySqlConnector()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "MySqlConnector",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                Count(ref options);

                return ActivitySamplingResult.None;
            },
        };
        ActivitySource.AddActivityListener(listener);

        return listener;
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

        var builder = new MySqlConnectionStringBuilder(serverConnectionString) { Database = _name, ConnectionReset = true };
        _connectionString = builder.ConnectionString;
        _dataSource = new MySqlDataSource(builder.ConnectionString);
    }
}
