using System.Data;
using System.Data.Common;
using Npgsql;

namespace Moltaro.Work.PostgreSql;

/// <summary>
/// The store of Moltaro.Work on PostgreSQL: the provider of an application whose database is PostgreSQL.
/// </summary>
/// <remarks>
/// <para>
/// It works with PostgreSQL 15 or later, the oldest release supported on 26 November 2026, and with a database whose
/// encoding is UTF8. <see cref="CheckDatabaseAsync"/> checks the encoding together with the schema version.
/// </para>
/// <para>
/// Its tables are those of <see cref="SchemaScript"/>, of version <see cref="SchemaVersion"/>, in the connection's
/// default schema. <see cref="ApplySchemaAsync"/> applies the script where it is missing, in one transaction, all or
/// nothing; an application with a migration tool of its own applies the script with that tool instead. Either is done
/// before a worker runs.
/// </para>
/// <para>
/// The transactions of its own operations run at READ COMMITTED, which it sets on each. The caller's transaction of
/// <see cref="EnqueueAsync"/> may run at any isolation. At REPEATABLE READ or SERIALIZABLE an enqueue that meets a
/// concurrent change of its key fails with <c>serialization_failure</c> (40001), and at any isolation an enqueue may
/// fail with <c>deadlock_detected</c> (40P01), both as a <see cref="PostgresException"/>: the caller rolls its
/// transaction back and retries it, as for any write.
/// </para>
/// <para>
/// The role of an enqueue needs, besides its rights on the tables, USAGE on the sequence of <c>id</c> of
/// <c>moltaro_work_item</c>, because the enqueue draws the new item's id itself; without it the enqueue fails with
/// <c>insufficient_privilege</c> (42501).
/// </para>
/// <para>
/// Every member may be called from any thread at any time. Implemented so far: <see cref="ApplySchemaAsync"/>,
/// <see cref="CheckDatabaseAsync"/>, and <see cref="EnqueueAsync"/> of a coalescing item without a scope. Not
/// implemented yet: an enqueue of a log or run item or of an item with a scope, and every other operation of
/// <see cref="IWorkStore"/>; each throws <see cref="NotSupportedException"/> after its checks, and a token that is
/// already cancelled gives a cancelled task before that.
/// </para>
/// </remarks>
public sealed class PostgreSqlWorkStore : IWorkStore
{
    /// <summary>
    /// The version of the schema that this store needs and that <see cref="SchemaScript"/> creates. The one row of the
    /// table <c>moltaro_work_schema</c> holds it; a later version comes with a script that changes the tables and that
    /// row.
    /// </summary>
    public const int SchemaVersion = 1;

    // The application's data source, from which every operation but an enqueue opens its connection. The application
    // owns it and disposes it.
    private readonly DbDataSource _dataSource;

    /// <summary>
    /// Creates a store over the data source of the application's PostgreSQL database.
    /// </summary>
    /// <param name="dataSource">
    /// The data source of the database, usually an <see cref="NpgsqlDataSource"/>, whose connections are
    /// <see cref="NpgsqlConnection"/>. The store keeps it and opens its own connections from it; the application owns
    /// it and disposes it after the store's last use.
    /// </param>
    /// <remarks>
    /// To see the type of the data source's connections it creates one connection, opens nothing and disposes it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The connections of <paramref name="dataSource"/> are not <see cref="NpgsqlConnection"/>.
    /// </exception>
    public PostgreSqlWorkStore(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        using (DbConnection connection = dataSource.CreateConnection())
        {
            if (connection is not NpgsqlConnection)
            {
                throw new ArgumentException(
                    "The data source creates connections of another database: the PostgreSQL store needs connections of Npgsql.",
                    nameof(dataSource));
            }
        }

        _dataSource = dataSource;
    }

    /// <summary>
    /// The schema script of version <see cref="SchemaVersion"/>: the text that creates the store's tables in the
    /// connection's default schema.
    /// </summary>
    /// <remarks>
    /// <see cref="ApplySchemaAsync"/> applies it where it is missing; an application with a migration tool of its own
    /// applies it once with that tool instead, before a worker runs. The assembly carries it as an embedded resource,
    /// made from the source file <c>Schema/version-1.sql</c> of the provider.
    /// </remarks>
    public static string SchemaScript { get; } = ReadSchemaScript();

    /// <inheritdoc/>
    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return ApplySchemaWhereMissingAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return CheckEncodingAndVersionAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkEnqueueResult> EnqueueAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        // Checked by the call, outside an async body, so that the refusal writes nothing and leaves the caller's
        // transaction open. The commands take the transaction itself, so that Npgsql refuses them once it has ended
        // instead of running them outside it.
        if (transaction is not NpgsqlTransaction npgsqlTransaction || transaction.Connection is not NpgsqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of Npgsql: the PostgreSQL store enqueues only on PostgreSQL.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkEnqueueResult>(cancellationToken);
        }

        if (queue.Shape != WorkShapeEnum.Coalescing)
        {
            throw new NotSupportedException("Enqueueing a log or run item on PostgreSQL is not implemented yet.");
        }

        if (scope is not null)
        {
            throw new NotSupportedException("Enqueueing an item with a scope on PostgreSQL is not implemented yet.");
        }

        // The core passes a key for every coalescing item.
        return EnqueueCoalescingAsync(connection, npgsqlTransaction, queue.Name, key!, delay ?? TimeSpan.Zero, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkClaimResult>(cancellationToken);
        }

        if (queue.Scoped)
        {
            throw new NotSupportedException("Claiming in a scoped queue on PostgreSQL is not implemented yet.");
        }

        return NotImplementedYet<WorkClaimResult>("Claiming", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkHeartbeatResult>("Renewing a lease", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CompleteAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        if (claim.Item.Queue.Shape != WorkShapeEnum.Coalescing)
        {
            throw new NotSupportedException("Completing a log or run item on PostgreSQL is not implemented yet.");
        }

        if (claim.Item.Scope is not null)
        {
            throw new NotSupportedException("Completing an item with a scope on PostgreSQL is not implemented yet.");
        }

        return NotImplementedYet<bool>("Completing an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(WorkClaim claim, TimeSpan delay, string reason, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Retrying an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Giving up an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Releasing an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkRequeueStatusEnum>("Requeueing an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkNextDue>("Reading the next due times", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return NotImplementedYet<int>("Deleting expired items", cancellationToken);
    }

    // Adds a waiting item of the key, or coalesces into the item of the key while it waits or is held: one row per key
    // in every state, which the unique index on queue and active_key keeps. While the item waits, its due time becomes
    // the earlier of the two, unless it waits for a retry (attempts above zero, PQ8); while it is held, its mark to run
    // again takes the earlier of the mark and the new due time (W3). A dead item is locked, as every conflicting row of
    // ON CONFLICT DO UPDATE is, but not updated, so no row comes back. The id of the new row is drawn first, so that the
    // row that comes back was added exactly when it has that id. statement_timestamp() is the database's now of this
    // enqueue; now() would be the start of the caller's transaction.
    private const string UpsertCoalescingSql =
        """
        WITH candidate AS (
            SELECT nextval(pg_get_serial_sequence('moltaro_work_item', 'id')) AS id
        )
        INSERT INTO moltaro_work_item AS item (id, queue, state, item_key, active_key, due_at, enqueued_at)
        OVERRIDING SYSTEM VALUE
        SELECT
            candidate.id,
            @queue,
            1,
            @key,
            @key,
            statement_timestamp() + @delay * interval '1 microsecond',
            statement_timestamp()
        FROM candidate
        ON CONFLICT (queue, active_key) WHERE active_key IS NOT NULL
        DO UPDATE SET
            due_at = CASE
                WHEN item.state = 1 AND item.attempts = 0 THEN least(item.due_at, excluded.due_at)
                ELSE item.due_at
            END,
            again_due_at = CASE
                WHEN item.state = 2 THEN least(item.again_due_at, excluded.due_at)
                ELSE item.again_due_at
            END
        WHERE item.state IN (1, 2)
        RETURNING item.id, item.id = (SELECT id FROM candidate) AS added
        """;

    // Revives the dead item of the key, which the upsert locked: a coalescing item that is neither waiting nor held is
    // dead, because it is deleted instead of finished. It is waiting again at now plus the delay, with its attempts at
    // zero and its reason kept (PQ1).
    private const string ReviveCoalescingSql =
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = statement_timestamp() + @delay * interval '1 microsecond',
            attempts = 0,
            finished_at = NULL
        WHERE queue = @queue AND active_key = @key
        RETURNING id
        """;

    // The enqueue of a coalescing item, as docs/storage.md says per state of the item of its key: one statement adds the
    // item, or coalesces into it while it waits or is held; a second statement follows only when the item is dead, and
    // revives it. Both run in the caller's transaction, at its isolation, and neither catches a database error (W10).
    private static async Task<WorkEnqueueResult> EnqueueCoalescingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string queue,
        string key,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        // The delay goes as whole microseconds, truncated, and the statements add it as microseconds: Npgsql sends a
        // TimeSpan of a day or more as an interval of days, which PostgreSQL adds as calendar days in the session's time
        // zone, so that a delay across a change of daylight saving time would be an hour off.
        long delayMicroseconds = delay.Ticks / TimeSpan.TicksPerMicrosecond;

        await using (var upsert = new NpgsqlCommand(UpsertCoalescingSql, connection, transaction))
        {
            upsert.Parameters.Add(new NpgsqlParameter<string>("queue", queue));
            upsert.Parameters.Add(new NpgsqlParameter<string>("key", key));
            upsert.Parameters.Add(new NpgsqlParameter<long>("delay", delayMicroseconds));

            await using NpgsqlDataReader reader = await upsert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                WorkEnqueueStatusEnum status = reader.GetBoolean(1) ? WorkEnqueueStatusEnum.Added : WorkEnqueueStatusEnum.Coalesced;

                return new WorkEnqueueResult(status, id);
            }
        }

        await using var revive = new NpgsqlCommand(ReviveCoalescingSql, connection, transaction);
        revive.Parameters.Add(new NpgsqlParameter<string>("queue", queue));
        revive.Parameters.Add(new NpgsqlParameter<string>("key", key));
        revive.Parameters.Add(new NpgsqlParameter<long>("delay", delayMicroseconds));

        long revivedId = (long)(await revive.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

        return new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, revivedId);
    }

    // Reads the schema's version and applies the script where the schema is missing, in one transaction, all or
    // nothing. Two calls at once may both find it missing: the CREATE TABLE of the later one waits for the earlier
    // one's transaction and, once that committed, fails as a duplicate, and the later call reads what the earlier one
    // created. No advisory lock is needed.
    private async Task ApplySchemaWhereMissingAsync(CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        int? version;

        try
        {
            await using DbTransaction transaction = await connection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);

            version = await ReadSchemaVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            if (version is null)
            {
                await using DbCommand apply = connection.CreateCommand();
                apply.Transaction = transaction;
                apply.CommandText = SchemaScript;

                await apply.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                version = SchemaVersion;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception)
            when (exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DuplicateTable)
        {
            // The other call's tables, once it committed; without them the duplicate was of something else, and it is
            // the database's error.
            await using DbTransaction transaction = await connection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);

            version = await ReadSchemaVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            if (version is null)
            {
                throw;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        CheckSchemaVersion(version);
    }

    // The database's encoding first, which a store cannot change, then the schema's version.
    private async Task CheckEncodingAndVersionAsync(CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using DbTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        await using (DbCommand read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT current_setting('server_encoding')";

            string encoding = (string)(await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

            if (encoding != "UTF8")
            {
                throw new InvalidOperationException(
                    $"The database's encoding is {encoding}, and the PostgreSQL store needs UTF8.");
            }
        }

        CheckSchemaVersion(await ReadSchemaVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false));

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // The version of the schema, or null where the schema is missing: no table moltaro_work_schema along the
    // connection's search_path, where the store looks for its tables.
    private static async Task<int?> ReadSchemaVersionAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using (DbCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT to_regclass('moltaro_work_schema') IS NOT NULL";

            if (!(bool)(await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
            {
                return null;
            }
        }

        await using DbCommand read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT version FROM moltaro_work_schema";

        return (int?)await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    // Refuses a schema that is missing or of another version than the one this store needs, naming both.
    private static void CheckSchemaVersion(int? found)
    {
        if (found is null)
        {
            throw new InvalidOperationException(
                $"The database has no schema of Moltaro.Work, and the PostgreSQL store needs version {SchemaVersion}: "
                + "apply it with ApplySchemaAsync, or apply SchemaScript with the application's migration tool.");
        }

        if (found != SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the PostgreSQL store needs version {SchemaVersion}.");
        }
    }

    // The refusal of an operation until the sprint that implements it: a token that is already cancelled gives a
    // cancelled task first, as for every operation of the store.
    private static Task<T> NotImplementedYet<T>(string operation, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        throw new NotSupportedException($"{operation} on PostgreSQL is not implemented yet.");
    }

    private static string ReadSchemaScript()
    {
        using Stream stream = typeof(PostgreSqlWorkStore).Assembly
            .GetManifestResourceStream("Moltaro.Work.PostgreSql.Schema.version-1.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
