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
/// Its tables are those of the scripts of <see cref="GetSchemaScript"/>, up to version <see cref="SchemaVersion"/>, in
/// the connection's default schema. <see cref="ApplySchemaAsync"/> applies the scripts of the versions that are
/// missing, in one transaction, all or nothing; an application with a migration tool of its own applies the scripts
/// with that tool instead. Either is done before a worker of this version runs.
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
/// Every member may be called from any thread at any time. Every member is implemented, for items of every shape, with
/// a scope or without one.
/// </para>
/// </remarks>
public sealed class PostgreSqlWorkStore : IWorkStore
{
    /// <summary>
    /// The version of the schema that this store needs. The one row of the table <c>moltaro_work_schema</c> holds the
    /// version of a database's schema, and <see cref="GetSchemaScript"/> gives the script of each version up to this
    /// one.
    /// </summary>
    public const int SchemaVersion = 2;

    // The script of each version, at the index of the version less one, read once from the assembly's resources.
    private static readonly string[] SchemaScripts = [.. Enumerable.Range(1, SchemaVersion).Select(ReadSchemaScript)];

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
    /// The schema script of one version: the script of version 1 creates the store's tables in the connection's default
    /// schema, as released in 0.1, and the script of each later version brings a schema of the version before it up to
    /// that version.
    /// </summary>
    /// <param name="version">The version whose script is returned, 1 to <see cref="SchemaVersion"/>.</param>
    /// <returns>
    /// The text of the script. The assembly carries it as an embedded resource, made from the provider's source file
    /// of the version, such as <c>Schema/version-1.sql</c>.
    /// </returns>
    /// <remarks>
    /// <see cref="ApplySchemaAsync"/> applies the scripts that a database lacks. An application with a migration tool
    /// of its own applies them with that tool instead, each once and in the order of their versions, before a worker of
    /// this version runs: every script on a database without the schema, and on an earlier version the scripts after
    /// it.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="version"/> is below 1 or above <see cref="SchemaVersion"/>.
    /// </exception>
    public static string GetSchemaScript(int version)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(version, SchemaVersion);

        return SchemaScripts[version - 1];
    }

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
    public async Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        string encoding = connection.PostgresParameters["server_encoding"];

        if (encoding != "UTF8")
        {
            throw new InvalidOperationException(
                $"The database's encoding is {encoding}, and the PostgreSQL store needs UTF8.");
        }

        const string sql = ReadCommitted + "SELECT version FROM moltaro_work_schema";

        try
        {
            await using var read = new NpgsqlCommand(sql, connection);
            CheckSchemaVersion((int?)await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            CheckSchemaVersion(null);
        }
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

        TimeSpan due = delay ?? TimeSpan.Zero;

        // The core passes a key for every coalescing item, and a payload for every log or run item; a scope only in a
        // scoped queue.
        if (queue.Shape == WorkShapeEnum.Coalescing)
        {
            return EnqueueCoalescingAsync(connection, npgsqlTransaction, queue, key!, scope, due, cancellationToken);
        }

        return EnqueueWithPayloadAsync(connection, npgsqlTransaction, queue, key, scope, payload!, due, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        // Checked by the call, as EnqueueAsync checks it.
        if (transaction is not NpgsqlTransaction npgsqlTransaction || transaction.Connection is not NpgsqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of Npgsql: the PostgreSQL store enqueues only on PostgreSQL.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<WorkEnqueueResult>>(cancellationToken);
        }

        return EnqueueBatchAsync(connection, npgsqlTransaction, requests, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                await using var claim = new NpgsqlCommand(queue.Scoped ? ReadCommitted + ClaimScopedSql : ReadCommitted + ClaimSql, connection);
                claim.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                claim.Parameters.Add(new NpgsqlParameter<int>("count", count));
                claim.Parameters.Add(new NpgsqlParameter<long>("lease", ToMicroseconds(lease)));

                await using NpgsqlDataReader reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (queue.Scoped)
                {
                    // Skip the result of set_config, which disables JIT before PostgreSQL plans the scoped claim.
                    await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                }

                var claims = new List<WorkClaim>(count);
                bool moreClaimable = false;
                TimeSpan? untilDue = null;
                TimeSpan? untilReport = null;

                // Every row carries the next due time and the due report; a claim that took nothing returns one row
                // with no item.
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    untilDue = DurationOf(reader, 7);
                    untilReport = DurationOf(reader, 8);

                    if (reader.IsDBNull(0))
                    {
                        continue;
                    }

                    var item = new WorkItem(
                        queue,
                        id: reader.GetInt64(0),
                        key: reader.IsDBNull(1) ? null : reader.GetString(1),
                        scope: reader.IsDBNull(2) ? null : reader.GetString(2),
                        payload: reader.IsDBNull(3) ? null : reader.GetString(3),
                        attempt: reader.GetInt32(4));

                    claims.Add(new WorkClaim(item, fence: reader.GetInt64(5)));
                    moreClaimable = reader.GetBoolean(6);
                }

                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

                return new WorkClaimResult(claims, moreClaimable, untilDue, untilReport);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        // A heartbeat of no claims sends no statement.
        if (claims.Count == 0)
        {
            return cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<WorkHeartbeatResult>(cancellationToken)
                : Task.FromResult(new WorkHeartbeatResult([], []));
        }

        return OnConnectionAsync(
            async connection =>
            {
                long[] ids = claims.Select(claim => claim.Item.Id).ToArray();
                long[] fences = claims.Select(claim => claim.Fence).ToArray();

                await using var heartbeat = new NpgsqlCommand(ReadCommitted + HeartbeatSql, connection);
                heartbeat.Parameters.Add(new NpgsqlParameter<long[]>("ids", ids));
                heartbeat.Parameters.Add(new NpgsqlParameter<long[]>("fences", fences));
                heartbeat.Parameters.Add(new NpgsqlParameter<long>("lease", ToMicroseconds(lease)));

                await using NpgsqlDataReader reader = await heartbeat.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var renewed = new List<WorkClaim>();
                var refused = new List<WorkClaim>();

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    // WITH ORDINALITY counts from 1.
                    WorkClaim claim = claims[(int)reader.GetInt64(0) - 1];

                    if (reader.GetBoolean(1))
                    {
                        renewed.Add(claim);
                    }
                    else
                    {
                        refused.Add(claim);
                    }
                }

                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

                return new WorkHeartbeatResult(renewed, refused);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Npgsql sends its BEGIN, with the isolation, ahead of the transaction's first command.
            return await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken)
    {
        return claim.Item.Queue.Shape switch
        {
            WorkShapeEnum.Coalescing => WriteHeldAsync(transaction, CompleteCoalescingSql, claim, [], cancellationToken),
            WorkShapeEnum.Log => WriteHeldAsync(transaction, DeleteLogSql, claim, [], cancellationToken),
            _ => WriteHeldAsync(transaction, FinishRunSql, claim, [], cancellationToken),
        };
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        NpgsqlParameter[] parameters =
        [
            new NpgsqlParameter<long>("delay", ToMicroseconds(delay)),
            new NpgsqlParameter<string>("reason", reason),
        ];

        return WriteHeldAsync(transaction, RetrySql, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        NpgsqlParameter[] parameters =
        [
            new NpgsqlParameter<string>("reason", reason),
            new NpgsqlParameter<bool>("coalescing", claim.Item.Queue.Shape == WorkShapeEnum.Coalescing),
        ];

        return WriteHeldAsync(transaction, GiveUpSql, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        NpgsqlParameter[] parameters = [new NpgsqlParameter<long>("delay", ToMicroseconds(delay))];

        return WriteHeldAsync(transaction, ReleaseSql, claim, parameters, cancellationToken);
    }

    private static void AddFenceParameters(NpgsqlCommand write, WorkClaim claim)
    {
        write.Parameters.Add(new NpgsqlParameter<long>("id", claim.Item.Id));
        write.Parameters.Add(new NpgsqlParameter<long>("fence", claim.Fence));
    }

    /// <inheritdoc/>
    public Task<WorkOutcomeResult> WriteOutcomesAsync(IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                WorkClaim claim = outcomes[0].Claim;
                WorkQueue queue = claim.Item.Queue;
                bool completingOne = outcomes.Count == 1 && outcomes[0].Kind == WorkOutcomeKindEnum.Complete;
                await using var write = new NpgsqlCommand { Connection = connection };

                // Reuse the single fenced write, including its lock order, without encoding a batch.
                if (completingOne)
                {
                    write.CommandText = queue.Shape switch
                    {
                        WorkShapeEnum.Coalescing => CompleteCoalescingWithDeadlineSql,
                        WorkShapeEnum.Log => DeleteLogWithDeadlineSql,
                        _ => FinishRunWithDeadlineSql,
                    };
                    AddFenceParameters(write, claim);
                }
                else
                {
                    write.CommandText = ReadCommitted + WriteOutcomesSql;
                    WorkShapeEnum shape = queue.Shape;
                    long[] ids = [.. outcomes.Select(outcome => outcome.Claim.Item.Id)];
                    long[] fences = [.. outcomes.Select(outcome => outcome.Claim.Fence)];
                    int[] kinds = [.. outcomes.Select(outcome => (int)outcome.Kind)];
                    long[] delays = [.. outcomes.Select(outcome => ToMicroseconds(outcome.Delay))];
                    string?[] reasons = [.. outcomes.Select(outcome => outcome.Reason)];

                    write.Parameters.Add(new NpgsqlParameter<long[]>("ids", ids));
                    write.Parameters.Add(new NpgsqlParameter<long[]>("fences", fences));
                    write.Parameters.Add(new NpgsqlParameter<int[]>("kinds", kinds));
                    write.Parameters.Add(new NpgsqlParameter<long[]>("delays", delays));
                    write.Parameters.Add(new NpgsqlParameter<string?[]>("reasons", reasons));
                    write.Parameters.Add(new NpgsqlParameter<bool>("coalescing", shape == WorkShapeEnum.Coalescing));
                    write.Parameters.Add(new NpgsqlParameter<bool>("run", shape == WorkShapeEnum.Run));
                }

                write.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                write.Parameters.Add(new NpgsqlParameter<bool>("scoped", queue.Scoped));

                await using NpgsqlDataReader reader = await write.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var written = new bool[outcomes.Count];

                if (completingOne)
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    written[0] = reader.GetBoolean(0);
                }
                else
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // WITH ORDINALITY counts from 1.
                        written[(int)reader.GetInt64(0) - 1] = true;
                    }
                }

                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                TimeSpan? untilDue = DurationOf(reader, 0);
                bool reportDue = reader.GetBoolean(1);

                // Consume the commit response before reporting success.
                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

                return new WorkOutcomeResult(written, untilDue, reportDue);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        // The transaction commits without the token, so that a requeue that committed completes with its status and the
        // caller sets the queue's signal. The unique violation reaches this method only after the dispose of the
        // transaction rolled it back, and is reported as the status it means, never as the database's error.
        try
        {
            return await OnConnectionAsync(
                async connection =>
                {
                    await using var transaction = await connection
                        .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                    await using var requeue = new NpgsqlCommand(RequeueSql, connection, transaction);
                    requeue.Parameters.Add(new NpgsqlParameter<long>("id", itemId));
                    requeue.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));

                    int requeued = await requeue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return requeued == 1 ? WorkRequeueStatusEnum.Requeued : WorkRequeueStatusEnum.NotDead;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception)
            when (exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == ActiveKeyIndex)
        {
            return WorkRequeueStatusEnum.KeyActive;
        }
    }

    /// <inheritdoc/>
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                await using var read = new NpgsqlCommand(ReadCommitted + NextDueSql, connection);
                read.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                read.Parameters.Add(new NpgsqlParameter<bool>("scoped", queue.Scoped));
                read.Parameters.Add(new NpgsqlParameter<long>("finished_retention", ToMicroseconds(queue.FinishedRetention)));
                read.Parameters.Add(new NpgsqlParameter<long>("dead_retention", ToMicroseconds(queue.DeadRetention)));

                await using NpgsqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                return new WorkNextDue(
                    UntilClaimable: DurationOf(reader, 0),
                    UntilExpired: DurationOf(reader, 1),
                    UntilReport: DurationOf(reader, 4),
                    Depth: reader.GetInt64(2),
                    OldestDueAge: DurationOf(reader, 3),
                    DeadItems: reader.GetInt64(5));
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                await using var delete = new NpgsqlCommand(ReadCommitted + DeleteExpiredSql, connection);
                delete.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                delete.Parameters.Add(new NpgsqlParameter<int>("count", count));
                delete.Parameters.Add(new NpgsqlParameter<long>("finished_retention", ToMicroseconds(queue.FinishedRetention)));
                delete.Parameters.Add(new NpgsqlParameter<long>("dead_retention", ToMicroseconds(queue.DeadRetention)));

                return await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return OnConnectionAsync<IReadOnlyList<WorkDeadReport>>(
            async connection =>
            {
                await using var take = new NpgsqlCommand(ReadCommitted + TakeReportsSql, connection);
                take.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                take.Parameters.Add(new NpgsqlParameter<int>("count", count));
                take.Parameters.Add(new NpgsqlParameter<long>("lease", ToMicroseconds(lease)));

                await using NpgsqlDataReader reader = await take.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                // The first statement's one row is the setting it made; the second statement's rows are the reports.
                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                var reports = new List<WorkDeadReport>(count);

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var item = new WorkItem(
                        queue,
                        id: reader.GetInt64(0),
                        key: reader.IsDBNull(1) ? null : reader.GetString(1),
                        scope: reader.IsDBNull(2) ? null : reader.GetString(2),
                        payload: reader.IsDBNull(3) ? null : reader.GetString(3),
                        attempt: reader.GetInt32(4));

                    reports.Add(new WorkDeadReport(item, reason: reader.GetString(5), fence: reader.GetInt64(6)));
                }

                return reports;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                await using var complete = new NpgsqlCommand(ReadCommitted + CompleteReportSql, connection);
                complete.Parameters.Add(new NpgsqlParameter<long>("item_id", report.Item.Id));
                complete.Parameters.Add(new NpgsqlParameter<long>("fence", report.Fence));

                return await complete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            },
            cancellationToken);
    }

    // Adds a waiting item of the key, or coalesces into the item of the key while it waits or is held: one row per key
    // in every state, which the unique index on queue and active_key keeps. While the item waits, its due time becomes
    // the earlier of the two, unless it waits for a retry (attempts above zero); while it is held, its mark to run
    // again takes the earlier of the mark and the new due time. The item keeps the scope of the enqueue that added
    // it. A dead item is locked, as every conflicting row of ON CONFLICT DO UPDATE is, but not updated, so no row
    // comes back. The id of the new row is drawn first, so that the row that comes back was added exactly when it has
    // that id. statement_timestamp() is the database's now of this enqueue; now() would be the start of the caller's
    // transaction.
    private const string UpsertCoalescingSql =
        """
        WITH candidate AS (
            SELECT nextval(pg_get_serial_sequence('moltaro_work_item', 'id')) AS id
        )
        INSERT INTO moltaro_work_item AS item (id, queue, state, item_key, active_key, scope, due_at, enqueued_at)
        OVERRIDING SYSTEM VALUE
        SELECT
            candidate.id,
            @queue,
            1,
            @key,
            @key,
            @scope,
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
        RETURNING item.id, item.id = (SELECT id FROM candidate) AS added,
            CASE WHEN @delay > 0 AND item.state = 1 THEN
                (extract(epoch FROM (item.due_at - clock_timestamp())) * 1000000)::bigint END
        """;

    // Revives the dead item of the key, which the upsert locked: a coalescing item that is neither waiting nor held is
    // dead, because it is deleted instead of finished. It is waiting again at now plus the delay, with its attempts at
    // zero, its reason and the scope of the enqueue that added it kept.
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
    // revives it. Both run in the caller's transaction, at its isolation: a database error that ends either reaches the
    // caller as Npgsql raises it, and neither statement nor the transaction is retried.
    private static async Task<WorkEnqueueResult> EnqueueCoalescingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkQueue queue,
        string key,
        string? scope,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        long delayMicroseconds = ToMicroseconds(delay);

        await using (var upsert = new NpgsqlCommand(UpsertCoalescingSql, connection, transaction))
        {
            upsert.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
            upsert.Parameters.Add(new NpgsqlParameter<string>("key", key));
            upsert.Parameters.Add(new NpgsqlParameter<string?>("scope", scope));
            upsert.Parameters.Add(new NpgsqlParameter<long>("delay", delayMicroseconds));

            await using NpgsqlDataReader reader = await upsert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                WorkEnqueueStatusEnum status = EnqueueStatus(queue.Shape, reader.GetBoolean(1));

                return new WorkEnqueueResult(status, id) { UntilDue = DurationOf(reader, 2) };
            }
        }

        await using var revive = new NpgsqlCommand(ReviveCoalescingSql, connection, transaction);
        revive.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
        revive.Parameters.Add(new NpgsqlParameter<string>("key", key));
        revive.Parameters.Add(new NpgsqlParameter<long>("delay", delayMicroseconds));

        long revivedId = (long)(await revive.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

        return new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, revivedId);
    }

    // Adds a waiting log or run item with its payload and its scope, or reports the active item of its key. Only an
    // active key is in the unique index on queue and active_key, so an item without a key never conflicts, and one whose
    // key a finished or dead item had is added. A conflict with the active item of the key sets its key to itself, which
    // changes no value but locks its row until the caller's transaction ends, as a coalescing enqueue does, and returns
    // its id in this one statement; an enqueue of a key that an uncommitted enqueue added waits for that transaction and
    // conflicts once it committed. The id of the new row is drawn first, so that the row that comes back was added
    // exactly when it has that id.
    private const string UpsertWithPayloadSql =
        """
        WITH candidate AS (
            SELECT nextval(pg_get_serial_sequence('moltaro_work_item', 'id')) AS id
        )
        INSERT INTO moltaro_work_item AS item (id, queue, state, item_key, active_key, scope, payload, due_at, enqueued_at)
        OVERRIDING SYSTEM VALUE
        SELECT
            candidate.id,
            @queue,
            1,
            @key,
            @key,
            @scope,
            @payload,
            statement_timestamp() + @delay * interval '1 microsecond',
            statement_timestamp()
        FROM candidate
        ON CONFLICT (queue, active_key) WHERE active_key IS NOT NULL
        DO UPDATE SET active_key = item.active_key
        RETURNING item.id, item.id = (SELECT id FROM candidate) AS added,
            CASE WHEN @delay > 0 AND item.state = 1 THEN
                (extract(epoch FROM (item.due_at - clock_timestamp())) * 1000000)::bigint END
        """;

    // The enqueue of a log or run item, in the caller's transaction, at its isolation, in one statement: a database error
    // that ends it reaches the caller as Npgsql raises it, and neither the statement nor the transaction is retried.
    private static async Task<WorkEnqueueResult> EnqueueWithPayloadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string payload,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await using var upsert = new NpgsqlCommand(UpsertWithPayloadSql, connection, transaction);
        upsert.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
        upsert.Parameters.Add(new NpgsqlParameter<string?>("key", key));
        upsert.Parameters.Add(new NpgsqlParameter<string?>("scope", scope));
        upsert.Parameters.Add(new NpgsqlParameter<string>("payload", payload));
        upsert.Parameters.Add(new NpgsqlParameter<long>("delay", ToMicroseconds(delay)));

        await using NpgsqlDataReader reader = await upsert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        long id = reader.GetInt64(0);
        WorkEnqueueStatusEnum status = EnqueueStatus(queue.Shape, reader.GetBoolean(1));

        return new WorkEnqueueResult(status, id) { UntilDue = DurationOf(reader, 2) };
    }

    // The requests of a batch enqueue, from the arrays of EnqueueBatchAsync, one element per request, which unnest ...
    // WITH ORDINALITY numbers from 1 as their position. The requests of one key fold into the write of the first, its
    // lead, as single enqueues in request order would leave the item: the lead decides whether an item is added, with
    // its scope and its payload, and a later request only enqueues into that item. For a coalescing key that is the
    // earliest due time, so the lead writes the shortest delay of its key; for a log or run key a later request
    // changes nothing. A request without a key is its own lead. A coalescing request carries no payload and a log or
    // run request always one, as the core passes them. Queues and keys take the collation "C" of their columns, so that
    // they are grouped, and sorted, as the index of the active keys holds them.
    private const string BatchRequests =
        """
        WITH listed AS (
            SELECT queue COLLATE "C" AS queue, item_key COLLATE "C" AS item_key, scope, payload, delay, position
            FROM unnest(@queues, @keys, @scopes, @payloads, @delays)
                WITH ORDINALITY AS listed (queue, item_key, scope, payload, delay, position)
        ),
        request AS (
            SELECT position, queue, item_key, scope, payload,
                CASE WHEN item_key IS NULL THEN position ELSE min(position) OVER key_requests END AS lead_position,
                CASE WHEN payload IS NULL THEN min(delay) OVER key_requests ELSE delay END AS delay
            FROM listed
            WINDOW key_requests AS (PARTITION BY queue, item_key)
        )
        """;

    // The first statement of a batch enqueue: the upsert of every lead in one INSERT, as the single enqueue of its
    // shape upserts it, UpsertCoalescingSql or UpsertWithPayloadSql. Its rows are inserted, and its conflicting rows
    // locked, in the order of the queue and the key, the order of the index of the active keys, which ORDER BY gives
    // the insert; the requests without a key come last in their queue and conflict with nothing. One INSERT affects each
    // row once, and the leads have one row per key, so the statement never meets a row twice. A coalescing lead changes
    // the item of its key while it waits or is held; a log or run lead sets nothing on the active item of its key but
    // locks it and returns it; a dead coalescing item is locked and not returned, for the second statement to revive.
    // Each lead's id is drawn first, so that the item it added is the one that comes back with that id.
    //
    // It returns a row per request, by its position: the id of the item that its lead added or found, null for a
    // request of a dead coalescing key, and whether the request added the item, which only a lead does.
    private const string EnqueueBatchSql =
        $"""
        {BatchRequests},
        candidate AS (
            SELECT nextval(pg_get_serial_sequence('moltaro_work_item', 'id')) AS id, position, queue, item_key, scope, payload, delay
            FROM request
            WHERE position = lead_position
        ),
        written AS (
            INSERT INTO moltaro_work_item AS item (id, queue, state, item_key, active_key, scope, payload, due_at, enqueued_at)
            OVERRIDING SYSTEM VALUE
            SELECT
                id,
                queue,
                1,
                item_key,
                item_key,
                scope,
                payload,
                statement_timestamp() + delay * interval '1 microsecond',
                statement_timestamp()
            FROM candidate
            ORDER BY queue, item_key
            ON CONFLICT (queue, active_key) WHERE active_key IS NOT NULL
            DO UPDATE SET
                due_at = CASE
                    WHEN excluded.payload IS NULL AND item.state = 1 AND item.attempts = 0 THEN least(item.due_at, excluded.due_at)
                    ELSE item.due_at
                END,
                again_due_at = CASE
                    WHEN excluded.payload IS NULL AND item.state = 2 THEN least(item.again_due_at, excluded.due_at)
                    ELSE item.again_due_at
                END
            WHERE item.state IN (1, 2)
            RETURNING item.id, item.queue, item.active_key, CASE WHEN item.state = 1 THEN item.due_at END AS due_at
        )
        SELECT request.position, coalesce(added.id, found.id), added.id IS NOT NULL AND request.position = request.lead_position,
            CASE WHEN request.delay > 0 THEN
                (extract(epoch FROM (coalesce(added.due_at, found.due_at) - clock_timestamp())) * 1000000)::bigint END
        FROM request
        JOIN candidate ON candidate.position = request.lead_position
        LEFT JOIN written AS added ON added.id = candidate.id
        LEFT JOIN written AS found ON found.queue = candidate.queue AND found.active_key = candidate.item_key;
        """;

    // The second statement of a batch enqueue, sent where a request is coalescing: it revives the dead items of the
    // coalescing keys, which the first statement locked, as ReviveCoalescingSql revives one, at the lead's delay. It
    // returns a row per request of each revived key: the item's id, and whether the request revived it, which only the
    // lead does. A coalescing item that is neither waiting nor held is dead, and an item that the first statement
    // added is waiting.
    private const string ReviveBatchSql =
        $"""
        {BatchRequests},
        revived AS (
            UPDATE moltaro_work_item AS item
            SET state = 1,
                due_at = statement_timestamp() + request.delay * interval '1 microsecond',
                attempts = 0,
                finished_at = NULL
            FROM request
            WHERE request.position = request.lead_position AND request.payload IS NULL
                AND item.queue = request.queue AND item.active_key = request.item_key AND item.state NOT IN (1, 2)
            RETURNING item.id, request.position
        )
        SELECT request.position, revived.id, request.position = revived.position, NULL::bigint
        FROM request
        JOIN revived ON revived.position = request.lead_position;
        """;

    // The batch enqueue, in one command of one or two statements in the caller's transaction, at its isolation, as
    // EnqueueBatchSql and ReviveBatchSql say. A database error that ends either reaches the caller as Npgsql raises it,
    // and neither the command nor the transaction is retried. Each row names its request by its position, so the
    // results never depend on the order in which the rows come back.
    private static async Task<IReadOnlyList<WorkEnqueueResult>> EnqueueBatchAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        bool anyCoalescing = requests.Any(request => request.Queue.Shape == WorkShapeEnum.Coalescing);
        string sql = anyCoalescing ? EnqueueBatchSql + ReviveBatchSql : EnqueueBatchSql;

        await using var enqueue = new NpgsqlCommand(sql, connection, transaction);
        enqueue.Parameters.Add(new NpgsqlParameter<string[]>("queues", [.. requests.Select(request => request.Queue.Name)]));
        enqueue.Parameters.Add(new NpgsqlParameter<string?[]>("keys", [.. requests.Select(request => request.Key)]));
        enqueue.Parameters.Add(new NpgsqlParameter<string?[]>("scopes", [.. requests.Select(request => request.Scope)]));
        enqueue.Parameters.Add(new NpgsqlParameter<string?[]>("payloads", [.. requests.Select(request => request.Payload)]));
        enqueue.Parameters.Add(new NpgsqlParameter<long[]>("delays", [.. requests.Select(request => ToMicroseconds(request.Delay ?? TimeSpan.Zero))]));

        await using NpgsqlDataReader reader = await enqueue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var results = new WorkEnqueueResult[requests.Count];

        do
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // A request of a dead coalescing key has no id from the first statement; the second reports it.
                if (reader.IsDBNull(1))
                {
                    continue;
                }

                // WITH ORDINALITY counts from 1.
                int position = (int)reader.GetInt64(0) - 1;
                results[position] = new WorkEnqueueResult(
                    EnqueueStatus(requests[position].Queue.Shape, reader.GetBoolean(2)),
                    reader.GetInt64(1))
                { UntilDue = DurationOf(reader, 3) };
            }
        }
        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

        return results;
    }

    // The status of an enqueue, single or a request of a batch: added where it added or revived the item, and otherwise
    // coalesced or dropped beside the active item of its key, by the shape of its queue.
    private static WorkEnqueueStatusEnum EnqueueStatus(WorkShapeEnum shape, bool added)
    {
        if (added)
        {
            return WorkEnqueueStatusEnum.Added;
        }

        return shape == WorkShapeEnum.Coalescing ? WorkEnqueueStatusEnum.Coalesced : WorkEnqueueStatusEnum.KeyActive;
    }

    // The claim of an unscoped queue, in one statement. Each source of claimable items is read in its own order through
    // its partial index, skipping locked rows: first the held items whose lease ended, so that an item whose holder died
    // is taken by the next claim, then the waiting items that are due, in the order of due_at and id. Together the
    // two read one item more than the count, so that the statement knows whether more is claimable; that item stays
    // locked until the claim's transaction ends, a moment later. The rows it locked cannot change before the UPDATE,
    // which gives each taken item a new fence, counts its attempt and leases it from statement_timestamp(), the
    // database's now.
    //
    // From the same now and the statement's snapshot, without a lock, next_due reads the time until the earliest
    // waiting item that is not due, an item with a scope too, as the claim takes it: microseconds rounded up, as the
    // look's, from the first entry of the waiting index after now, so that no statistics make it read every entry. A
    // due item that the claim did not take, beyond its count or locked by another transaction, is not counted. Beside
    // it, whether the earliest pending report of the queue, one entry of its index on queue and due_at, is due. Its one
    // row is joined to the claims, so a claim that takes nothing returns that row alone.
    private const string ClaimSql =
        """
        WITH lease_ended AS (
            SELECT id, 1 AS source, lease_until AS claimable_at
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 2 AND lease_until <= statement_timestamp()
            ORDER BY lease_until
            LIMIT @count + 1
            FOR UPDATE SKIP LOCKED
        ),
        waiting AS (
            SELECT id, 2 AS source, due_at AS claimable_at
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 1 AND due_at <= statement_timestamp()
            ORDER BY due_at, id
            LIMIT @count + 1 - (SELECT count(*) FROM lease_ended)
            FOR UPDATE SKIP LOCKED
        ),
        candidate AS (
            SELECT id, source, claimable_at FROM lease_ended
            UNION ALL
            SELECT id, source, claimable_at FROM waiting
        ),
        taken AS (
            SELECT id, source, claimable_at
            FROM candidate
            ORDER BY source, claimable_at, id
            LIMIT @count
        ),
        claimed AS (
            UPDATE moltaro_work_item AS item
            SET state = 2,
                fence = item.fence + 1,
                attempts = item.attempts + 1,
                lease_until = statement_timestamp() + @lease * interval '1 microsecond',
                claimed_at = statement_timestamp()
            FROM taken
            WHERE item.id = taken.id
            RETURNING item.id, item.item_key, item.scope, item.payload, item.attempts, item.fence, taken.source, taken.claimable_at
        ),
        next_due AS (
            SELECT
                ceil(extract(epoch FROM (
                    SELECT due_at
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 1 AND due_at > statement_timestamp()
                    ORDER BY due_at
                    LIMIT 1
                ) - statement_timestamp()) * 1000000)::bigint AS until_due,
                ceil(extract(epoch FROM (
                    SELECT due_at
                    FROM moltaro_work_report
                    WHERE queue = @queue
                    ORDER BY due_at
                    LIMIT 1
                ) - statement_timestamp()) * 1000000)::bigint AS until_report
        )
        SELECT
            claimed.id, claimed.item_key, claimed.scope, claimed.payload, claimed.attempts, claimed.fence,
            (SELECT count(*) FROM candidate) > @count AS more_claimable,
            next_due.until_due, next_due.until_report
        FROM next_due
        LEFT JOIN claimed ON true
        ORDER BY claimed.source, claimed.claimable_at, claimed.id
        """;

    // The claim of a scoped queue, in one command, as ClaimSql with the scope rows (rule 10, D9). A held item whose
    // lease ended is claimed again with the row that names it. It walks the due waiting items in the order of due_at
    // and id through the waiting index, as ClaimSql does, and passes over an item whose scope has a row and an item that
    // an earlier waiting item of its scope precedes, which one seek of the scoped index finds; an item without a scope
    // is not serialized. So the waiting items of a held scope, and the later ones of a free scope, are left out before
    // it counts: they never fill its count, and the one item more that it reads is one that a larger count would have
    // taken.
    //
    // FOR UPDATE SKIP LOCKED locks only the rows that pass the filters, one at a time in the walk's order, so the claim
    // locks the items it takes and one more, and never an item that it leaves out, save a row that another transaction
    // changed and committed after the claim's snapshot, which it locks, checks again, refuses and keeps locked, harmless
    // as in ClaimSql. The filters judge each item on the statement's snapshot, so a due item that another transaction
    // locks is skipped and keeps the later items of its scope out of this claim until that transaction ends. The
    // walk reads each due item it passes over, of a held scope or behind an earlier item of its scope: where many items
    // of one scope fall due before those of other scopes, a claim reads each of them.
    //
    // JIT is off in the claim's transaction. The planner prices the walk as a part of the whole waiting range, a price
    // that grows with the backlog and passes the thresholds of JIT where the backlog is large, while the walk reads a
    // few entries; compiling it would take longer than running it. The same holds for the read of next_due.
    //
    // The claim inserts the rows of the scopes it takes in the order of the scope, so that two claims never wait for
    // each other's rows in a cycle. A row that another claim inserted after this snapshot conflicts, once that claim
    // committed if it had not: DO NOTHING inserts no row, never a unique violation, and the item of that scope is not
    // taken. Only an item whose row was inserted, or that needs none, is claimed, so a claim that lost such a race took
    // fewer than it asked for and reports no more claimable work.
    //
    // next_due reads as ClaimSql's does, with the look's filter of the scopes: it leaves out a waiting item whose scope
    // has a row, and one of a scope of taken, whose rows this statement's snapshot does not see; a held item claimed
    // again has its row already, and an item whose row another claim inserted first belongs to a scope held by that
    // claim. It counts an item that waits behind an earlier item of its scope, and reads each waiting item of a held
    // scope that falls due before the first that passes. A scope row that a concurrent claim inserted after the
    // snapshot is not seen, so its items may be counted, which costs one hand-on for nothing.
    private const string ClaimScopedSql =
        """
        SELECT set_config('jit', 'off', true);
        WITH lease_ended AS (
            SELECT id, 1 AS source, lease_until AS claimable_at, scope
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 2 AND lease_until <= statement_timestamp()
            ORDER BY lease_until
            LIMIT @count + 1
            FOR UPDATE SKIP LOCKED
        ),
        waiting AS (
            SELECT id, 2 AS source, due_at AS claimable_at, scope
            FROM moltaro_work_item AS item
            WHERE queue = @queue AND state = 1 AND due_at <= statement_timestamp()
                AND (
                    scope IS NULL
                    OR NOT EXISTS (
                        SELECT FROM moltaro_work_scope AS hold
                        WHERE hold.queue = @queue AND hold.scope = item.scope)
                    AND NOT EXISTS (
                        SELECT FROM moltaro_work_item AS earlier
                        WHERE earlier.queue = @queue AND earlier.state < 2 AND earlier.scope = item.scope
                            AND (earlier.due_at, earlier.id) < (item.due_at, item.id)))
            ORDER BY due_at, id
            LIMIT @count + 1 - (SELECT count(*) FROM lease_ended)
            FOR UPDATE SKIP LOCKED
        ),
        candidate AS (
            SELECT id, source, claimable_at, scope FROM lease_ended
            UNION ALL
            SELECT id, source, claimable_at, scope FROM waiting
        ),
        taken AS (
            SELECT id, source, claimable_at, scope
            FROM candidate
            ORDER BY source, claimable_at, id
            LIMIT @count
        ),
        held_scope AS (
            INSERT INTO moltaro_work_scope (queue, scope, item_id)
            SELECT @queue, scope, id
            FROM taken
            WHERE source = 2 AND scope IS NOT NULL
            ORDER BY scope
            ON CONFLICT (queue, scope) DO NOTHING
            RETURNING item_id
        ),
        claimed AS (
            UPDATE moltaro_work_item AS item
            SET state = 2,
                fence = item.fence + 1,
                attempts = item.attempts + 1,
                lease_until = statement_timestamp() + @lease * interval '1 microsecond',
                claimed_at = statement_timestamp()
            FROM taken
            WHERE item.id = taken.id
                AND (taken.source = 1 OR taken.scope IS NULL OR taken.id IN (SELECT item_id FROM held_scope))
            RETURNING item.id, item.item_key, item.scope, item.payload, item.attempts, item.fence, taken.source, taken.claimable_at
        ),
        next_due AS (
            SELECT
                ceil(extract(epoch FROM (
                    SELECT due_at
                    FROM moltaro_work_item AS item
                    WHERE queue = @queue AND state = 1 AND due_at > statement_timestamp()
                        AND (
                            scope IS NULL
                            OR NOT EXISTS (
                                SELECT FROM moltaro_work_scope AS hold
                                WHERE hold.queue = @queue AND hold.scope = item.scope)
                            AND NOT EXISTS (
                                SELECT FROM taken
                                WHERE taken.scope = item.scope))
                    ORDER BY due_at
                    LIMIT 1
                ) - statement_timestamp()) * 1000000)::bigint AS until_due,
                ceil(extract(epoch FROM (
                    SELECT due_at
                    FROM moltaro_work_report
                    WHERE queue = @queue
                    ORDER BY due_at
                    LIMIT 1
                ) - statement_timestamp()) * 1000000)::bigint AS until_report
        )
        SELECT
            claimed.id, claimed.item_key, claimed.scope, claimed.payload, claimed.attempts, claimed.fence,
            (SELECT count(*) FROM candidate) > @count AND (SELECT count(*) FROM claimed) = @count AS more_claimable,
            next_due.until_due, next_due.until_report
        FROM next_due
        LEFT JOIN claimed ON true
        ORDER BY claimed.source, claimed.claimable_at, claimed.id
        """;

    // The heartbeat of a batch, in one statement. It locks the rows of the claims it can, skipping those another
    // transaction locks, so that it waits for no enqueue of a key and delays no other claim, and judges each locked row
    // by the claim's fence. A claim comes back renewed when its row is held with its fence, refused when its row is
    // locked and not held with its fence or is gone, and not at all when another transaction locks its row. The position
    // of a claim in the batch names it, so that the result holds the objects the caller passed.
    private const string HeartbeatSql =
        """
        WITH claim AS (
            SELECT id, fence, position
            FROM unnest(@ids, @fences) WITH ORDINALITY AS claim (id, fence, position)
        ),
        locked AS (
            SELECT id, state, fence
            FROM moltaro_work_item
            WHERE id = ANY (@ids)
            FOR UPDATE SKIP LOCKED
        ),
        renewed AS (
            UPDATE moltaro_work_item AS item
            SET lease_until = statement_timestamp() + @lease * interval '1 microsecond'
            FROM claim
            JOIN locked ON locked.id = claim.id
            WHERE item.id = claim.id AND locked.state = 2 AND locked.fence = claim.fence
            RETURNING claim.position
        )
        SELECT claim.position, renewed.position IS NOT NULL AS renewed
        FROM claim
        LEFT JOIN renewed ON renewed.position = claim.position
        WHERE claim.id IN (SELECT id FROM locked)
            OR NOT EXISTS (SELECT FROM moltaro_work_item AS item WHERE item.id = claim.id)
        """;

    // The completion of a held coalescing item, in one statement. It waits for a transaction that locks the row, such
    // as a caller's enqueue of the key, and decides by the row as that transaction left it: SELECT FOR UPDATE returns
    // the row's latest version, while the DELETE and the UPDATE scan the version of the statement's start. So the choice
    // between them is taken from the locked row: deleted without a mark, and with one waiting again at the mark's due
    // time with its attempts at zero. A choice by the scanned version would miss a mark committed during the wait
    // and refuse the current holder. Either ends the hold: the scope row that names the item is deleted after the row of
    // the item was locked, because the delete reads the locked row.
    private const string CompleteCoalescingSql =
        """
        WITH held AS (
            SELECT id, queue, scope, again_due_at
            FROM moltaro_work_item
            WHERE id = @id AND state = 2 AND fence = @fence
            FOR UPDATE
        ),
        deleted AS (
            DELETE FROM moltaro_work_item AS item
            USING held
            WHERE item.id = held.id AND held.again_due_at IS NULL
            RETURNING item.id
        ),
        waiting AS (
            UPDATE moltaro_work_item AS item
            SET state = 1,
                due_at = held.again_due_at,
                again_due_at = NULL,
                lease_until = NULL,
                attempts = 0
            FROM held
            WHERE item.id = held.id AND held.again_due_at IS NOT NULL
            RETURNING item.id
        ),
        freed AS (
            DELETE FROM moltaro_work_scope AS hold
            USING held
            WHERE hold.queue = held.queue AND hold.scope = held.scope AND hold.item_id = held.id
        )
        SELECT (SELECT count(*) FROM deleted) + (SELECT count(*) FROM waiting) = 1
        """;

    // The fenced writes below are one statement each, on the row of the item held with the claim's fence. Each waits for
    // a transaction that locks the row, such as a caller's enqueue of the key, and decides by the row as that
    // transaction left it: at READ COMMITTED an UPDATE or a DELETE that waited checks its condition again on the row's
    // latest version and writes that version, so the current fence is never refused for the lock, and a mark that a
    // committed enqueue set is the one the write keeps or applies. Each ends the hold of the item's scope in that same
    // statement, as EndingHold makes it.

    // A completed log item is deleted.
    private static readonly string DeleteLogSql = EndingHold(
        """
        DELETE FROM moltaro_work_item
        WHERE id = @id AND state = 2 AND fence = @fence
        """);

    // A completed run is finished, kept with its attempts, times and last reason, and gives up its key.
    private static readonly string FinishRunSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 3,
            active_key = NULL,
            lease_until = NULL,
            finished_at = statement_timestamp()
        WHERE id = @id AND state = 2 AND fence = @fence
        """);

    // A retried item is waiting after the delay, the backoff of its attempt, with its attempts and the reason; a mark to
    // run again stays for the next attempt.
    private static readonly string RetrySql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = statement_timestamp() + @delay * interval '1 microsecond',
            lease_until = NULL,
            reason = @reason
        WHERE id = @id AND state = 2 AND fence = @fence
        """);

    // A given-up item is dead with the reason; a dead log or run item gives up its key, while a coalescing item keeps its
    // key in every state. A coalescing item with a mark is revived at once instead, as an enqueue of a dead item would
    // revive it: waiting at the mark's due time, with its attempts at zero and the reason kept. A log or run item
    // never has a mark. Every expression reads the row as it was before this update.
    // An item that became dead gets its pending report in the same statement, due at the database's now, with the
    // claim's fence, which the update keeps; it replaces the stale report of an earlier death, and a revived item gets
    // none. The insert reads the row that the update returns, so it locks the report after the item, the lock order of
    // docs/storage.md. A take that has locked the stale report deletes it, because it reads the item as held; the
    // insert waits for that take and then inserts, and the conflict of a stale report that no take holds updates it.
    private static readonly string GiveUpSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = CASE WHEN again_due_at IS NULL THEN 4 ELSE 1 END,
            active_key = CASE WHEN @coalescing THEN active_key END,
            due_at = coalesce(again_due_at, due_at),
            again_due_at = NULL,
            lease_until = NULL,
            attempts = CASE WHEN again_due_at IS NULL THEN attempts ELSE 0 END,
            finished_at = CASE WHEN again_due_at IS NULL THEN statement_timestamp() END,
            reason = @reason
        WHERE id = @id AND state = 2 AND fence = @fence
        """,
        """
        reported AS (
            INSERT INTO moltaro_work_report (item_id, queue, fence, due_at)
            SELECT id, queue, fence, statement_timestamp()
            FROM written
            WHERE state = 4
            ON CONFLICT (item_id) DO UPDATE
            SET fence = excluded.fence,
                due_at = excluded.due_at
        ),
        """);

    // A released item is waiting after the delay, zero for a stop and the handler's for a defer, with the attempt of
    // this claim given back, because the stop or the defer, not the item, ended it; a mark stays, as with a retry, and
    // so does the reason.
    private static readonly string ReleaseSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = statement_timestamp() + @delay * interval '1 microsecond',
            lease_until = NULL,
            attempts = attempts - 1
        WHERE id = @id AND state = 2 AND fence = @fence
        """);

    // The outcomes of a batch, in one statement. The arrays carry one outcome per position: the claim's id and fence, its
    // kind, 1 complete, 2 retry, 3 give-up or 4 release as WorkOutcomeKindEnum numbers them, its delay in microseconds
    // and its reason, each read only where the single write of its kind takes it. The claims are of one queue, whose
    // shape @coalescing and @run give.
    //
    // locked locks every item of the batch: those with a key in key order, the binary order of item_key, then those
    // without one in id order. ORDER BY with FOR UPDATE locks the rows one at a time in the order of its sort, while a
    // set UPDATE or DELETE would lock them in the order of its join. It waits for a transaction that locks a row, such as
    // a caller's enqueue of the key, and returns the row as that transaction left it, so the fence and the mark are
    // judged on the latest version, as the single writes judge them; a row deleted meanwhile is left out, and its
    // outcome refused. Its rows are materialized, and the writes below touch only rows that it locked. The final SELECT
    // reads deleted first, which reads all of held and so all of locked: every item is locked before an update, a report
    // or a scope row is written, and only the deletes of rows already locked come between the locks.
    //
    // held keeps the outcomes whose item is held with the claim's fence; the others are refused and write nothing.
    // deleted deletes a completed log item and a completed coalescing item without a mark; updated writes every other
    // outcome, each column as the single write of its kind sets it, every expression reading the row as it was before
    // the update: a completed run is finished, a completed coalescing item with a mark waits at the mark's due time, a
    // retry and a release wait after their delay, and a give-up is dead, or revives a coalescing item with a mark, as
    // GiveUpSql writes it. reported adds the pending report of each item that became dead, in id order, and freed
    // deletes the scope rows that name the written items, as EndingHold does. The main query reads neither, so
    // PostgreSQL runs them after it in an order it chooses, today freed before reported, as in GiveUpSql. Either order
    // is safe: every report and scope row of an item is written only under that item's row lock, which this statement
    // takes first, while a take locks reports alone and a claim locks no report. The statement returns the position of
    // each outcome it wrote, which names the outcome as in HeartbeatSql.
    private const string WriteOutcomesSql =
        """
        WITH outcome AS (
            SELECT id, fence, kind, delay, reason, position
            FROM unnest(@ids, @fences, @kinds, @delays, @reasons) WITH ORDINALITY AS outcome (id, fence, kind, delay, reason, position)
        ),
        locked AS MATERIALIZED (
            SELECT id, state, fence, again_due_at
            FROM moltaro_work_item
            WHERE id = ANY (@ids)
            ORDER BY item_key, id
            FOR UPDATE
        ),
        held AS (
            SELECT locked.id, locked.again_due_at, outcome.kind, outcome.delay, outcome.reason, outcome.position
            FROM outcome
            JOIN locked ON locked.id = outcome.id
            WHERE locked.state = 2 AND locked.fence = outcome.fence
        ),
        deleted AS (
            DELETE FROM moltaro_work_item AS item
            USING held
            WHERE item.id = held.id
                AND held.kind = 1 AND NOT @run AND (NOT @coalescing OR held.again_due_at IS NULL)
            RETURNING held.position, item.id, item.queue, item.scope
        ),
        updated AS (
            UPDATE moltaro_work_item AS item
            SET state = CASE
                    WHEN held.kind = 1 AND @run THEN 3
                    WHEN held.kind = 3 AND item.again_due_at IS NULL THEN 4
                    ELSE 1
                END,
                active_key = CASE
                    WHEN held.kind = 1 AND @run THEN NULL
                    WHEN held.kind = 3 AND NOT @coalescing THEN NULL
                    ELSE item.active_key
                END,
                due_at = CASE
                    WHEN held.kind IN (2, 4) THEN statement_timestamp() + held.delay * interval '1 microsecond'
                    ELSE coalesce(item.again_due_at, item.due_at)
                END,
                again_due_at = CASE WHEN held.kind IN (1, 3) THEN NULL ELSE item.again_due_at END,
                lease_until = NULL,
                attempts = CASE
                    WHEN held.kind = 4 THEN item.attempts - 1
                    WHEN held.kind IN (1, 3) AND item.again_due_at IS NOT NULL THEN 0
                    ELSE item.attempts
                END,
                finished_at = CASE
                    WHEN held.kind = 1 AND @run THEN statement_timestamp()
                    WHEN held.kind = 3 AND item.again_due_at IS NULL THEN statement_timestamp()
                    ELSE item.finished_at
                END,
                reason = CASE WHEN held.kind IN (2, 3) THEN held.reason ELSE item.reason END
            FROM held
            WHERE item.id = held.id
                AND NOT (held.kind = 1 AND NOT @run AND (NOT @coalescing OR held.again_due_at IS NULL))
            RETURNING held.position, item.id, item.queue, item.scope, item.state, item.fence
        ),
        reported AS (
            INSERT INTO moltaro_work_report (item_id, queue, fence, due_at)
            SELECT id, queue, fence, statement_timestamp()
            FROM updated
            WHERE state = 4
            ORDER BY id
            ON CONFLICT (item_id) DO UPDATE
            SET fence = excluded.fence,
                due_at = excluded.due_at
        ),
        freed AS (
            DELETE FROM moltaro_work_scope AS hold
            USING (
                SELECT id, queue, scope FROM deleted
                UNION ALL
                SELECT id, queue, scope FROM updated
            ) AS ended
            WHERE hold.queue = ended.queue AND hold.scope = ended.scope AND hold.item_id = ended.id
        )
        SELECT position FROM deleted
        UNION ALL
        SELECT position FROM updated;
        """ + OutcomeDeadlineSql;

    // Read after the write so a released scope or a mark is visible in the same request.
    private const string OutcomeDeadlineSql =
        """
        SELECT ceil(extract(epoch FROM (
            SELECT due_at FROM moltaro_work_item AS item
            WHERE queue = @queue AND state = 1
                AND (@scoped = false OR scope IS NULL OR NOT EXISTS (
                    SELECT 1 FROM moltaro_work_scope AS hold WHERE hold.queue = @queue AND hold.scope = item.scope))
            ORDER BY due_at LIMIT 1
        ) - statement_timestamp()) * 1000000)::bigint,
            EXISTS (SELECT 1 FROM moltaro_work_report WHERE queue = @queue AND due_at <= statement_timestamp());
        """;

    private static readonly string CompleteCoalescingWithDeadlineSql =
        ReadCommitted + CompleteCoalescingSql + "; " + OutcomeDeadlineSql;

    private static readonly string DeleteLogWithDeadlineSql =
        ReadCommitted + DeleteLogSql + "; " + OutcomeDeadlineSql;

    private static readonly string FinishRunWithDeadlineSql =
        ReadCommitted + FinishRunSql + "; " + OutcomeDeadlineSql;

    // A requeued item is waiting at once, with its attempts at zero and its reason kept. A log or run item takes its
    // key back: where an active item of the queue has that key, the unique index on queue and active_key refuses the
    // statement, also once an enqueue of the key that the statement waited for has committed, and the store reports
    // KeyActive. A coalescing item kept its key while dead, so it never conflicts.
    private const string RequeueSql =
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = statement_timestamp(),
            active_key = item_key,
            attempts = 0,
            finished_at = NULL
        WHERE id = @id AND queue = @queue AND state = 4
        """;

    // The index whose unique violation a requeue reports as KeyActive.
    private const string ActiveKeyIndex = "moltaro_work_item_active_key";

    // The delete of expired items, in one statement (rule 11). Each state is read in the order of finished_at through the
    // index on queue, state and finished_at, from its own range, under its own retention, at most the count of each,
    // skipping the rows that another transaction locks, such as a requeue or an enqueue that revives a dead item, so that
    // the delete waits for no transaction and deletes nothing that one may change. A row that a transaction changed and
    // committed after the statement's snapshot is locked in its latest version and judged by its state and finished_at
    // there, and left when it no longer passes. The oldest of both states together are deleted, at most the count; the
    // other rows it locked stay locked until its transaction ends, a moment later.
    private const string DeleteExpiredSql =
        """
        WITH finished AS (
            SELECT id, finished_at
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 3
                AND finished_at <= statement_timestamp() - @finished_retention * interval '1 microsecond'
            ORDER BY finished_at
            LIMIT @count
            FOR UPDATE SKIP LOCKED
        ),
        dead AS (
            SELECT id, finished_at
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 4
                AND finished_at <= statement_timestamp() - @dead_retention * interval '1 microsecond'
            ORDER BY finished_at
            LIMIT @count
            FOR UPDATE SKIP LOCKED
        ),
        expired AS (
            SELECT id
            FROM (
                SELECT id, finished_at FROM finished
                UNION ALL
                SELECT id, finished_at FROM dead
            ) AS candidate
            ORDER BY finished_at
            LIMIT @count
        )
        DELETE FROM moltaro_work_item AS item
        USING expired
        WHERE item.id = expired.id
        """;

    // The take of a queue's due reports (rule 13), two statements in one round trip, by the lock order of docs/storage.md.
    // The first locks up to the count of due reports, the earliest first, through the index on queue and due_at, and
    // skips those another transaction locks: a give-up that replaces one, another take, or a completion. It locks no
    // item, and keeps the ids it locked in a setting of the transaction. A report that a transaction changed and
    // committed after the statement's snapshot is locked in its latest version and judged by its due_at there. The
    // second statement reads anew: each locked report with its item as the latest commit left it, so that no item is
    // older than the report locked. A report whose item is dead with its fence is live: its due time moves to the
    // database's now plus the lease, and it comes back as the item was last claimed, with the item's reason. Every
    // other locked report is stale, its item requeued, revived, claimed again or deleted, and is deleted.
    private const string TakeReportsSql =
        """
        SELECT set_config('moltaro_work.taken', coalesce(array_agg(item_id)::text, '{}'), true)
        FROM (
            SELECT item_id
            FROM moltaro_work_report
            WHERE queue = @queue AND due_at <= statement_timestamp()
            ORDER BY due_at
            LIMIT @count
            FOR UPDATE SKIP LOCKED
        ) AS due;

        WITH locked AS (
            SELECT item_id, fence, due_at
            FROM moltaro_work_report
            WHERE item_id = ANY (current_setting('moltaro_work.taken')::bigint[])
        ),
        live AS (
            SELECT locked.item_id, locked.fence, locked.due_at,
                item.item_key, item.scope, item.payload, item.attempts, item.reason
            FROM locked
            JOIN moltaro_work_item AS item ON item.id = locked.item_id AND item.state = 4 AND item.fence = locked.fence
        ),
        stale AS (
            DELETE FROM moltaro_work_report AS report
            USING locked
            WHERE report.item_id = locked.item_id
                AND NOT EXISTS (SELECT FROM live WHERE live.item_id = locked.item_id)
        ),
        leased AS (
            UPDATE moltaro_work_report AS report
            SET due_at = statement_timestamp() + @lease * interval '1 microsecond'
            FROM live
            WHERE report.item_id = live.item_id
        )
        SELECT item_id, item_key, scope, payload, attempts, reason, fence
        FROM live
        ORDER BY due_at, item_id
        """;

    // The completion of a report: the row is deleted while it has the report's fence, in one statement that locks the
    // report alone.
    private const string CompleteReportSql =
        """
        DELETE FROM moltaro_work_report
        WHERE item_id = @item_id AND fence = @fence
        """;

    // The next due times of a queue, in one statement, as durations in microseconds from statement_timestamp(), the
    // database's now; negative once the time has passed, and NULL where there is none. An item is claimable at once
    // while a held item's lease has ended, and otherwise when the earliest waiting item without a scope, or of a scope
    // that has no row, is due: a lease that has not ended is never a due time, and a waiting item of a held scope
    // is claimable only once that hold ended. The earliest waiting item of a free scope is the first of its scope,
    // so the look needs no check of earlier items. It walks the waiting index in the order of due_at from its first
    // entry and stops at the first item that passes, so that no statistics make it read every entry; it reads each
    // waiting item of a held scope that falls due before that item. A queue that is not scoped leaves the scope rows
    // out (@scoped) and takes the first waiting item, one with a scope as well, which a process that declared the queue
    // scoped may have left and which ClaimSql claims.
    // The next expiry is the earlier of the ends of the retentions of the earliest finished item and of the earliest dead
    // one, each by the retention of its state, each read in the order of finished_at from the first entry of its range of
    // the ended index, as the earliest waiting item is, so that no statistics taken before a backlog make it read the
    // whole range: the look after every batch of a delete pass reads it while the range is largest. For the gauges, the
    // statement counts the queue's waiting items through the waiting index, whose time grows with them, and reads the
    // earliest due one from its first entry; the age is NULL when no waiting item is due. It counts the queue's dead
    // items through their range of the ended index, and stops at WorkNextDue.MaxDeadItems of them, so that its time grows
    // with them only up to that bound. The next report is the earliest due_at of the queue's pending reports, read from
    // the first entry of its range of the index on queue and due_at, a stale report included: zero once one is due.
    private static readonly string NextDueSql =
        $"""
        SELECT
            CASE
                WHEN EXISTS (
                    SELECT FROM moltaro_work_item
                    WHERE queue = @queue AND state = 2 AND lease_until <= statement_timestamp()
                ) THEN 0
                ELSE ceil(extract(epoch FROM (
                    SELECT due_at
                    FROM moltaro_work_item AS item
                    WHERE queue = @queue AND state = 1
                        AND (
                            NOT @scoped
                            OR scope IS NULL
                            OR NOT EXISTS (
                                SELECT FROM moltaro_work_scope AS hold
                                WHERE hold.queue = @queue AND hold.scope = item.scope))
                    ORDER BY due_at
                    LIMIT 1
                ) - statement_timestamp()) * 1000000)::bigint
            END AS until_claimable,
            ceil(extract(epoch FROM least(
                (
                    SELECT finished_at
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 3
                    ORDER BY finished_at
                    LIMIT 1
                ) + @finished_retention * interval '1 microsecond',
                (
                    SELECT finished_at
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 4
                    ORDER BY finished_at
                    LIMIT 1
                ) + @dead_retention * interval '1 microsecond'
            ) - statement_timestamp()) * 1000000)::bigint AS until_expired,
            (SELECT count(*) FROM moltaro_work_item WHERE queue = @queue AND state = 1) AS depth,
            (
                SELECT floor(extract(epoch FROM statement_timestamp() - due_at) * 1000000)::bigint
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 1 AND due_at <= statement_timestamp()
                ORDER BY due_at
                LIMIT 1
            ) AS oldest_due_age,
            ceil(extract(epoch FROM (
                SELECT due_at
                FROM moltaro_work_report
                WHERE queue = @queue
                ORDER BY due_at
                LIMIT 1
            ) - statement_timestamp()) * 1000000)::bigint AS until_report,
            (
                SELECT count(*)
                FROM (
                    SELECT 1
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 4
                    LIMIT {WorkNextDue.MaxDeadItems}
                ) AS dead
            ) AS dead_items
        """;

    // A fenced write of one statement, as EndingHold or CompleteCoalescingSql makes it, in the given transaction, which
    // it leaves uncommitted, or in a transaction of the store's own: true when the statement changed the row of the item
    // held with the claim's fence, false when there is none and nothing was written. A given transaction is checked by
    // the call, outside an async body, as EnqueueAsync checks its own. The command takes the transaction itself, so that
    // Npgsql refuses it, sending nothing, once the transaction has ended, instead of running it outside it.
    private Task<bool> WriteHeldAsync(
        DbTransaction? transaction,
        string sql,
        WorkClaim claim,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        if (transaction is null)
        {
            return OnConnectionAsync(
                connection => ExecuteHeldAsync(connection, null, ReadCommitted + sql, claim, parameters, cancellationToken),
                cancellationToken);
        }

        if (transaction is not NpgsqlTransaction npgsqlTransaction || transaction.Connection is not NpgsqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of Npgsql: the PostgreSQL store writes only on PostgreSQL.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        return ExecuteHeldAsync(connection, npgsqlTransaction, sql, claim, parameters, cancellationToken);
    }

    // The one command of a fenced write, on connection in transaction.
    private static async Task<bool> ExecuteHeldAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        WorkClaim claim,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        await using var write = new NpgsqlCommand(sql, connection, transaction);
        AddFenceParameters(write, claim);
        write.Parameters.AddRange(parameters);

        return (bool)(await write.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // PostgreSQL resets transaction_isolation from the session default at each transaction start.
    // Set it before the first query. SET LOCAL would warn in the implicit transaction up to Sync.
    private const string ReadCommitted = "SET transaction_isolation = 'read committed'; ";

    private async Task<T> OnConnectionAsync<T>(
        Func<NpgsqlConnection, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        return await operation(connection).ConfigureAwait(false);
    }

    // A duration of NextDueSql or of a claim, in microseconds: null where there is none, and zero where it is negative,
    // a time that has passed.
    private static TimeSpan? DurationOf(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        long microseconds = reader.GetInt64(ordinal);

        return microseconds <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(microseconds * TimeSpan.TicksPerMicrosecond);
    }

    // Reads the schema's version and applies the steps after it up to SchemaVersion in one transaction, all or nothing:
    // every step where the schema is missing, none where SchemaVersion is in place. Two calls at once may both find a
    // step missing: the CREATE TABLE of the later one waits for the earlier one's transaction and, once that committed,
    // fails as a duplicate. The later call then reads the version again and applies the steps still missing in a new
    // transaction, so a call that loses to a call of 0.1 on an empty database applies step 2. A call loses only to a
    // step that another call committed, so it loses at most once per step; a duplicate after which the version did not
    // move was of something else, and is the database's error. No advisory lock is needed.
    private async Task ApplySchemaWhereMissingAsync(CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        int? version;

        while (true)
        {
            // The version that the attempt found, before its steps.
            int? found = null;

            try
            {
                await using DbTransaction transaction = await connection
                    .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                    .ConfigureAwait(false);

                found = await ReadSchemaVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                version = found;

                foreach (int step in MissingSteps(found))
                {
                    await using DbCommand apply = connection.CreateCommand();
                    apply.Transaction = transaction;
                    apply.CommandText = GetSchemaScript(step);

                    await apply.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    version = step;
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                break;
            }
            // The duplicate is a unique violation of the catalog, or a table that exists; or a type that exists, where the
            // other call committed between CREATE TABLE's check of the table's name and its check of the name of the
            // table's row type.
            catch (PostgresException exception)
                when (exception.SqlState is PostgresErrorCodes.UniqueViolation
                    or PostgresErrorCodes.DuplicateTable
                    or PostgresErrorCodes.DuplicateObject)
            {
                // The other call's steps, once it committed.
                int? reached;

                await using (DbTransaction transaction = await connection
                    .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                    .ConfigureAwait(false))
                {
                    reached = await ReadSchemaVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (reached is null || reached <= (found ?? 0))
                {
                    throw;
                }
            }
        }

        CheckSchemaVersion(version);
    }

    // The versions whose scripts bring a schema of version found up to SchemaVersion, in order: every version where
    // there is no schema, the versions after found where it is earlier, and none where found is SchemaVersion or a
    // version that this store cannot bring up, which CheckSchemaVersion refuses.
    private static IEnumerable<int> MissingSteps(int? found)
    {
        if (found is null)
        {
            return Enumerable.Range(1, SchemaVersion);
        }

        if (found is >= 1 and < SchemaVersion)
        {
            return Enumerable.Range(found.Value + 1, SchemaVersion - found.Value);
        }

        return [];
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

    // Refuses a schema that is missing or of another version than the one this store needs, naming both, and says how
    // to bring a missing or an earlier one up. Version 1, the one earlier version, takes the script of SchemaVersion.
    private static void CheckSchemaVersion(int? found)
    {
        if (found is null)
        {
            throw new InvalidOperationException(
                $"The database has no schema of Moltaro.Work, and the PostgreSQL store needs version {SchemaVersion}: "
                + "apply it with ApplySchemaAsync, or apply the scripts of GetSchemaScript, in the order of their versions, with the "
                + "application's migration tool.");
        }

        if (found is >= 1 and < SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the PostgreSQL store needs version {SchemaVersion}: "
                + $"ApplySchemaAsync brings the database up, or the application's migration tool does with the script of version {SchemaVersion}, "
                + $"which GetSchemaScript({SchemaVersion}) returns.");
        }

        if (found != SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the PostgreSQL store needs version {SchemaVersion}. "
                + "A later version of the schema needs a later version of Moltaro.Work.");
        }
    }

    // A duration goes to the database as whole microseconds, truncated, which the statements add as microseconds:
    // Npgsql sends a TimeSpan of a day or more as an interval of days, which PostgreSQL adds as calendar days in the
    // session's time zone, so that a delay or a lease across a change of daylight saving time would be an hour off.
    private static long ToMicroseconds(TimeSpan duration)
    {
        return duration.Ticks / TimeSpan.TicksPerMicrosecond;
    }

    // Makes a fenced write that ends a hold, an UPDATE or a DELETE of the row of the item held with the claim's fence,
    // the one statement that also ends the hold of the item's scope: it deletes the scope row that names the item after
    // the write locked and changed the item's row, because the delete reads the row the write returns. An item without a
    // scope has no row, and a write that the fence refused returns none, so it deletes nothing. also is a further
    // statement of the WITH that reads the written row, ending with a comma; the give-up's report. The statement returns
    // whether the write changed the item's row.
    private static string EndingHold(string write, string also = "")
    {
        return $"""
            WITH written AS (
                {write}
                RETURNING id, queue, scope, state, fence
            ),
            {also}
            freed AS (
                DELETE FROM moltaro_work_scope AS hold
                USING written
                WHERE hold.queue = written.queue AND hold.scope = written.scope AND hold.item_id = written.id
            )
            SELECT count(*) = 1 FROM written
            """;
    }

    private static string ReadSchemaScript(int version)
    {
        using Stream stream = typeof(PostgreSqlWorkStore).Assembly
            .GetManifestResourceStream($"Moltaro.Work.PostgreSql.Schema.version-{version}.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
