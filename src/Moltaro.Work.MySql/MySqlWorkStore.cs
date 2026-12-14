using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MySqlConnector;

namespace Moltaro.Work.MySql;

/// <summary>
/// The store of Moltaro.Work on MySQL: the provider of an application whose database is MySQL.
/// </summary>
/// <remarks>
/// <para>
/// It works with MySQL 8.4 or later, with InnoDB tables and row-based binary logging, because reads that skip locked
/// rows are unsafe for statement-based replication. MariaDB is not supported.
/// </para>
/// <para>
/// Its tables are those of the scripts of <see cref="GetSchemaScript"/>, up to version <see cref="SchemaVersion"/>, in
/// the connection's database. <see cref="ApplySchemaAsync"/> applies the scripts of the versions that are missing; an
/// application with a migration tool of its own applies the scripts with that tool instead. Either is done before a
/// worker of this version runs. MySQL commits every <c>CREATE TABLE</c> at once, so a call of
/// <see cref="ApplySchemaAsync"/> or a run of a script that fails halfway leaves tables behind. Each script creates each
/// table only where it is missing and writes its version last, so a version proves the tables of its step: where the
/// version is missing or earlier, <see cref="ApplySchemaAsync"/> runs the scripts after it as they are, which completes
/// what a call, a script or a migration tool that failed halfway left. The version write of version 2 inserts 2 and
/// deletes 1. A row 1 that a run of the script of version 1 inserts after that write, or that a step 2 stopped between
/// its insert and its delete leaves, leaves this store reading the highest version, and the next call of
/// <see cref="ApplySchemaAsync"/> deletes it. Until then a process of 0.1 that starts finds version 1 and runs on
/// version 2, and the items it gives up get no report of a dead item.
/// </para>
/// <para>
/// The transactions of its own operations run at READ COMMITTED, which it sets on each. The caller's transaction of
/// <see cref="EnqueueAsync"/> may run at any isolation, and at every one an enqueue may fail as a deadlock (1213), or
/// after waiting out <c>innodb_lock_wait_timeout</c> (1205) for a row that another transaction holds, both as a
/// <see cref="MySqlException"/>: the caller rolls its transaction back and retries it, as for any write. MySQL can still
/// commit a transaction after one of its statements failed, and one that commits after its enqueue failed may leave
/// an item that no write can end and a second active item of its key.
/// </para>
/// <para>
/// Once the token of any of its operations is cancelled, a failure of the driver ends the task cancelled, with the
/// driver's exception as its inner one. MySqlConnector reports the cancellation of a command it sent as an
/// <see cref="OperationCanceledException"/>, but sometimes as a <see cref="MySqlException"/>: of error 1317 (query
/// interrupted), of error 1105 when the cancellation interrupted an update of several tables, or of error -1 when the
/// cancellation itself timed out. That is the caller's cancellation, not a database error.
/// </para>
/// <para>
/// Its own operations pass ids from one statement to the next through a temporary table of the session, so the
/// database user of its data source needs the right CREATE TEMPORARY TABLES besides its rights on the tables; without
/// it they fail with error 1044. <see cref="EnqueueManyAsync"/> passes its requests the same way through a temporary
/// table of the caller's session, which stays in the session until the connection is reset or closed, so the database
/// user of the caller's connection needs that right too; a single enqueue does not.
/// </para>
/// <para>
/// When a claim that inserted the row of a scope rolls back while two other claims of the queue wait for that row,
/// InnoDB keeps their locks on it as gap locks, and one of the two fails as a deadlock victim (1213), as a
/// <see cref="MySqlException"/>: its worker reports it through <see cref="WorkWorker.Failed"/> and claims again after
/// its <see cref="WorkWorkerOptions.FailureDelay"/>.
/// </para>
/// <para>
/// Every member may be called from any thread at any time. Every member is implemented, for items of every shape, with
/// a scope or without one.
/// </para>
/// </remarks>
public sealed class MySqlWorkStore : IWorkStore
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
    /// Creates a store over the data source of the application's MySQL database.
    /// </summary>
    /// <param name="dataSource">
    /// The data source of the database, usually a <see cref="MySqlDataSource"/>, whose connections are
    /// <see cref="MySqlConnection"/> of MySqlConnector. The store keeps it and opens its own connections from it; the
    /// application owns it and disposes it after the store's last use.
    /// </param>
    /// <remarks>
    /// To see the type of the data source's connections it creates one connection, opens nothing and disposes it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The connections of <paramref name="dataSource"/> are not <see cref="MySqlConnection"/> of MySqlConnector.
    /// </exception>
    public MySqlWorkStore(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        using (DbConnection connection = dataSource.CreateConnection())
        {
            if (connection is not MySqlConnection)
            {
                throw new ArgumentException(
                    "The data source creates connections of another database: the MySQL store needs connections of MySqlConnector.",
                    nameof(dataSource));
            }
        }

        _dataSource = dataSource;
    }

    /// <summary>
    /// The schema script of one version: the script of version 1 creates the store's tables in the connection's
    /// database, as released in 0.1, and the script of each later version brings a schema of the version before it up
    /// to that version.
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
    /// it. MySQL commits every <c>CREATE TABLE</c> at once, also inside a transaction, so a script that fails halfway
    /// leaves the tables it created behind. Each script creates each table only where it is missing and writes its
    /// version last, after its last table, so the version proves the tables, and the script applied again completes
    /// what a run that failed halfway left.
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
        (int? version, _, bool logBin, string binlogFormat) = await OnConnectionAsync(
            connection => ReadVersionAsync(connection, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        // The setting of the session first, which the store cannot change, then the schema's version.
        if (logBin && !string.Equals(binlogFormat, "ROW", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Binary logging is on and the session's binlog_format is {binlogFormat}, and the MySQL store needs ROW: "
                + "a read that skips locked rows is unsafe for statement-based replication.");
        }

        CheckSchemaVersion(version);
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
        // transaction open. MySqlConnector sets the connection of a transaction that has ended to null, so the call
        // refuses such a transaction as well.
        if (transaction is not MySqlTransaction mySqlTransaction || transaction.Connection is not MySqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of MySqlConnector: the MySQL store enqueues only on MySQL.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkEnqueueResult>(cancellationToken);
        }

        // The core passes a key for every coalescing item, and a payload for every log or run item; a scope only in a
        // scoped queue.
        MySqlParameter[] parameters =
        [
            QueueParameter(queue),
            new MySqlParameter("@key", MySqlDbType.VarChar) { Value = (object?)key ?? DBNull.Value },
            new MySqlParameter("@scope", MySqlDbType.VarChar) { Value = (object?)scope ?? DBNull.Value },
            new MySqlParameter("@payload", MySqlDbType.LongText) { Value = (object?)payload ?? DBNull.Value },
            new MySqlParameter("@delay", MySqlDbType.Int64) { Value = ToMicroseconds(delay ?? TimeSpan.Zero) },
        ];

        return EnqueueInTransactionAsync(connection, mySqlTransaction, queue.Shape, key is not null, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        // Checked by the call, as EnqueueAsync checks it.
        if (transaction is not MySqlTransaction mySqlTransaction || transaction.Connection is not MySqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of MySqlConnector: the MySQL store enqueues only on MySQL.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<WorkEnqueueResult>>(cancellationToken);
        }

        return EnqueueBatchAsync(connection, mySqlTransaction, requests, cancellationToken);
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
                await using var claim = new MySqlCommand(queue.Scoped ? ClaimScopedSql : ClaimSql, connection);
                claim.Parameters.Add(QueueParameter(queue));
                claim.Parameters.Add(new MySqlParameter("@count", MySqlDbType.Int32) { Value = count });
                claim.Parameters.Add(new MySqlParameter("@found", MySqlDbType.Int32) { Value = count + 1 });
                claim.Parameters.Add(new MySqlParameter("@lease", MySqlDbType.Int64) { Value = ToMicroseconds(lease) });

                await using MySqlDataReader reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var claims = new List<WorkClaim>(count);

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var item = new WorkItem(
                        queue,
                        id: reader.GetInt64(0),
                        key: reader.IsDBNull(1) ? null : reader.GetString(1),
                        scope: reader.IsDBNull(2) ? null : reader.GetString(2),
                        payload: reader.IsDBNull(3) ? null : reader.GetString(3),
                        attempt: reader.GetInt32(4));

                    claims.Add(new WorkClaim(item, fence: reader.GetInt64(5)));
                }

                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                long found = reader.GetInt64(0);
                TimeSpan? untilDue = DurationOf(reader, 1);
                TimeSpan? untilReport = DurationOf(reader, 2);

                // More is claimable when the claim locked an item beyond its count and took its count, so a scoped
                // claim that lost a race for a scope reports none.
                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

                return new WorkClaimResult(claims, found > count && claims.Count == count, untilDue, untilReport);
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
                await using var heartbeat = new MySqlCommand(Atomic(HeartbeatSql(claims.Count)), connection);

                for (int position = 1; position <= claims.Count; position++)
                {
                    heartbeat.Parameters.Add(new MySqlParameter($"@id{position}", MySqlDbType.Int64) { Value = claims[position - 1].Item.Id });
                    heartbeat.Parameters.Add(new MySqlParameter($"@fence{position}", MySqlDbType.Int64) { Value = claims[position - 1].Fence });
                }

                heartbeat.Parameters.Add(new MySqlParameter("@lease", MySqlDbType.Int64) { Value = ToMicroseconds(lease) });

                await using MySqlDataReader reader = await heartbeat.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var renewed = new List<WorkClaim>();
                var refused = new List<WorkClaim>();

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    WorkClaim claim = claims[(int)reader.GetInt64(0) - 1];

                    if (reader.GetInt64(1) == 1)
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

        var connection = (MySqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // MySqlConnector sets the isolation for the session, and then starts the transaction.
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
        string write = claim.Item.Queue.Shape switch
        {
            WorkShapeEnum.Coalescing => CompleteCoalescing,
            WorkShapeEnum.Log => DeleteLog,
            _ => FinishRun,
        };

        return WriteHeldAsync(transaction, write, claim, [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        MySqlParameter[] parameters =
        [
            new MySqlParameter("@delay", MySqlDbType.Int64) { Value = ToMicroseconds(delay) },
            new MySqlParameter("@reason", MySqlDbType.Text) { Value = reason },
        ];

        return WriteHeldAsync(transaction, Retry, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        MySqlParameter[] parameters =
        [
            new MySqlParameter("@reason", MySqlDbType.Text) { Value = reason },
            new MySqlParameter("@coalescing", MySqlDbType.Bool) { Value = claim.Item.Queue.Shape == WorkShapeEnum.Coalescing },
        ];

        return WriteHeldAsync(transaction, GiveUp, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        MySqlParameter[] parameters = [new MySqlParameter("@delay", MySqlDbType.Int64) { Value = ToMicroseconds(delay) }];

        return WriteHeldAsync(transaction, Release, claim, parameters, cancellationToken);
    }

    private static void AddFenceParameters(MySqlCommand command, WorkClaim claim)
    {
        command.Parameters.Add(new MySqlParameter("@key", MySqlDbType.VarChar) { Value = (object?)claim.Item.Key ?? DBNull.Value });
        command.Parameters.Add(new MySqlParameter("@id", MySqlDbType.Int64) { Value = claim.Item.Id });
        command.Parameters.Add(new MySqlParameter("@fence", MySqlDbType.Int64) { Value = claim.Fence });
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
                await using var write = new MySqlCommand { Connection = connection };

                // Reuse the single fenced write, including its lock order, without encoding a batch.
                if (completingOne)
                {
                    write.CommandText = queue.Shape switch
                    {
                        WorkShapeEnum.Coalescing => CompleteCoalescingWithDeadlineSql,
                        WorkShapeEnum.Log => claim.Item.Key is null ? DeleteLogWithoutKeySql : DeleteLogWithKeySql,
                        _ => claim.Item.Key is null ? FinishRunWithoutKeySql : FinishRunWithKeySql,
                    };
                    AddFenceParameters(write, claim);
                }
                else
                {
                    write.CommandText = WriteOutcomesSql;
                    write.Parameters.Add(new MySqlParameter("@outcomes", MySqlDbType.JSON) { Value = OutcomesJson(outcomes) });
                    write.Parameters.Add(new MySqlParameter("@coalescing", MySqlDbType.Bool) { Value = queue.Shape == WorkShapeEnum.Coalescing });
                    write.Parameters.Add(new MySqlParameter("@run", MySqlDbType.Bool) { Value = queue.Shape == WorkShapeEnum.Run });
                }

                write.Parameters.Add(QueueParameter(queue));
                write.Parameters.Add(new MySqlParameter("@scoped", MySqlDbType.Bool) { Value = queue.Scoped });

                await using MySqlDataReader reader = await write.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var written = new bool[outcomes.Count];

                if (completingOne)
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    written[0] = reader.GetInt64(0) == 1;
                }
                else
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // FOR ORDINALITY counts from 1.
                        written[(int)reader.GetInt64(0) - 1] = true;
                    }
                }

                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                TimeSpan? untilDue = DurationOf(reader, 0);
                bool reportDue = reader.GetInt64(1) == 1;

                // Consume the commit response before reporting success.
                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

                return new WorkOutcomeResult(written, untilDue, reportDue);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        // The transaction commits without the token, so that a requeue that committed completes with its status and the
        // caller sets the queue's signal.
        return OnConnectionAsync(
            async connection =>
            {
                string sql = queue.Shape == WorkShapeEnum.Coalescing ? RequeueCoalescingSql : RequeueWithPayloadSql;
                await using var transaction = await connection
                    .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                await using var requeue = new MySqlCommand(sql, connection, transaction);
                requeue.Parameters.Add(new MySqlParameter("@id", MySqlDbType.Int64) { Value = itemId });
                requeue.Parameters.Add(QueueParameter(queue));

                await using MySqlDataReader reader = await requeue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                bool dead = reader.GetInt64(0) != 0;
                bool requeued = dead && reader.GetInt64(1) == 1;
                await reader.CloseAsync().ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                if (!dead)
                {
                    return WorkRequeueStatusEnum.NotDead;
                }

                return requeued ? WorkRequeueStatusEnum.Requeued : WorkRequeueStatusEnum.KeyActive;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                await using var read = new MySqlCommand("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; " + NextDueSql, connection);
                read.Parameters.Add(QueueParameter(queue));
                read.Parameters.Add(new MySqlParameter("@scoped", MySqlDbType.Bool) { Value = queue.Scoped });
                read.Parameters.Add(new MySqlParameter("@finished_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.FinishedRetention) });
                read.Parameters.Add(new MySqlParameter("@dead_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.DeadRetention) });

                await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                // A held item whose lease ended is claimable at once; otherwise the earliest claimable waiting item is next.
                TimeSpan? untilClaimable = reader.GetInt64(0) == 1 ? TimeSpan.Zero : DurationOf(reader, 1);

                return new WorkNextDue(
                    UntilClaimable: untilClaimable,
                    UntilExpired: Earlier(DurationOf(reader, 2), DurationOf(reader, 3)),
                    UntilReport: DurationOf(reader, 6),
                    Depth: reader.GetInt64(4),
                    OldestDueAge: DurationOf(reader, 5),
                    DeadItems: reader.GetInt64(7));
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return OnConnectionAsync(
            async connection =>
            {
                string sql = queue.Shape == WorkShapeEnum.Coalescing ? DeleteExpiredCoalescingSql : DeleteExpiredWithPayloadSql;
                await using var delete = new MySqlCommand(Atomic(sql), connection);
                delete.Parameters.Add(QueueParameter(queue));
                delete.Parameters.Add(new MySqlParameter("@count", MySqlDbType.Int32) { Value = count });
                delete.Parameters.Add(new MySqlParameter("@finished_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.FinishedRetention) });
                delete.Parameters.Add(new MySqlParameter("@dead_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.DeadRetention) });

                await using MySqlDataReader reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                int deleted = (int)reader.GetInt64(0);
                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

                return deleted;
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
                await using var take = new MySqlCommand(TakeReportsSql, connection);
                take.Parameters.Add(QueueParameter(queue));
                take.Parameters.Add(new MySqlParameter("@count", MySqlDbType.Int32) { Value = count });
                take.Parameters.Add(new MySqlParameter("@lease", MySqlDbType.Int64) { Value = ToMicroseconds(lease) });

                await using MySqlDataReader reader = await take.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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

                await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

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
                await using var complete = new MySqlCommand("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; " + CompleteReportSql, connection);
                complete.Parameters.Add(new MySqlParameter("@item_id", MySqlDbType.Int64) { Value = report.Item.Id });
                complete.Parameters.Add(new MySqlParameter("@fence", MySqlDbType.Int64) { Value = report.Fence });

                return await complete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            },
            cancellationToken);
    }

    // The error of an insert of a primary key that another row holds: of the row of version 1 that another call of
    // ApplySchemaAsync, or a migration tool, inserted.
    private const int DuplicateEntry = 1062;

    // The temporary table of the session through which the statements of one operation of the store pass the items it
    // works on to each other: the claim's candidates, the heartbeat's claims, the item a fenced write holds, the dead item
    // a requeue puts back, the expired items of a delete, the reports a take locked. A statement may read it once only
    // (1137). MySQL creates it without committing the transaction, and a pooled connection whose application turned
    // ConnectionReset off keeps it, so each command creates it where it is missing and empties it first. position orders
    // its rows, in the order of their insert; flag marks a row as the operation decides it, as each statement says; kind,
    // delay and reason carry the outcomes of a batch.
    //
    // Every UPDATE and DELETE that joins it to another table, the item table, the scope table or a table of the active
    // keys, names it first and reads the other table through its primary key, moltaro_work_step STRAIGHT_JOIN <table>
    // FORCE INDEX (PRIMARY), so that it reads, and locks, only the rows that the temporary table names. The optimizer's
    // own plan follows its estimates, which a connection that the pool did not reset keeps stale: the temporary table's
    // stays near the most rows it held. With a large estimate of it and a small one of the other table, it read the scope
    // rows or the key rows of the whole queue first, or scanned the whole item table, and waited for any row that another
    // transaction locked. The deletes of FreeKey name their key's rows by the whole primary key, which MySQL may read as
    // constant rows before the temporary table: only the rows of the item's own key, which the write locked first.
    private const string Step =
        """
        CREATE TEMPORARY TABLE IF NOT EXISTS moltaro_work_step (
            position bigint      NOT NULL AUTO_INCREMENT,
            id       bigint      NOT NULL,
            source   tinyint     NULL,
            fence    bigint      NULL,
            at       datetime(6) NULL,
            scope    varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            item_key varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            flag     tinyint     NULL,
            kind     tinyint     NULL,
            delay    bigint      NULL,
            reason   text        CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            PRIMARY KEY (position)
        );
        DELETE FROM moltaro_work_step;
        """;

    // The due time of an enqueue: the database's now plus its delay. UTC_TIMESTAMP(6), unlike NOW(), does not follow the
    // session's time zone; it is one instant within a statement.
    private const string Due = "UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND";

    // The changes of an enqueue to the coalescing item of its key, as docs/storage.md says per state: while the item
    // waits, its due time becomes the earlier of the two, unless it waits for a retry (attempts above zero); while
    // it is held, its mark to run again takes the earlier of the mark and the new due time; while it is dead, it is
    // revived, waiting at the new due time with its attempts at zero and its reason kept. The item keeps the scope
    // of the enqueue that added it. MySQL applies the assignments of one table from left to right, each seeing the
    // values assigned before it, so state is assigned last, and every other one reads the state as it was.
    private const string Coalesce =
        $"""
        due_at = CASE
                WHEN state = 4 THEN {Due}
                WHEN state = 1 AND attempts = 0 AND {Due} < due_at THEN {Due}
                ELSE due_at
            END,
            again_due_at = CASE
                WHEN state = 2 AND (again_due_at IS NULL OR {Due} < again_due_at) THEN {Due}
                ELSE again_due_at
            END,
            attempts = CASE WHEN state = 4 THEN 0 ELSE attempts END,
            finished_at = CASE WHEN state = 4 THEN NULL ELSE finished_at END,
            state = CASE WHEN state = 4 THEN 1 ELSE state END
        """;

    // The value of LAST_INSERT_ID() that an enqueue sets when it finds the row of its key: one that no item's id has,
    // since an id is a signed bigint.
    private const string KeyFound = "18446744073709551615";

    // The enqueue of a key, in one command in the caller's transaction, at its isolation. It locks the row of its key
    // first, as the store's lock order asks (see WriteHeldAsync), the row that names the key's item next and the item's
    // row last, and no other record. LAST_INSERT_ID() carries what it found from one statement to the next; MySQL reads
    // it once for a statement, so a condition on it that fails leaves the statement without a read or a lock:
    // - The key's row is inserted, or, where it exists, locked by ON DUPLICATE KEY UPDATE, which locks that record of the
    //   primary key alone, also where a deleted row of the key is not purged yet, and sets LAST_INSERT_ID() to KeyFound;
    //   it is 0 before, and an insert into a table without AUTO_INCREMENT leaves it so. The second of two enqueues of a
    //   new key waits for the first one's row, and once that committed it finds the first one's item.
    // - Where the key's row exists, the row that names the key's item is locked, and LAST_INSERT_ID() becomes the
    //   item's id; then the item's row is locked by an update, which sets LAST_INSERT_ID() to ten times the id plus the
    //   state that the item had, and changes a coalescing item as Coalesce says. That product overflows above the id
    //   922,337,203,685,477,580, which only an AUTO_INCREMENT set that high by hand reaches: every enqueue that meets
    //   its key then fails with 1690, while new keys and items without a key are still added.
    // - Otherwise the new item is added, which sets LAST_INSERT_ID() to its id, and then the row that names it. A key's
    //   row without the row that names its item, which a caller leaves that commits after its enqueue failed, is taken
    //   as a new key, so that the key then has two active items, as the remarks of the class say.
    // So an enqueue of a new key only inserts, and updates no row it inserted: an update makes the lock of a row that the
    // caller inserted explicit, and at REPEATABLE READ InnoDB copies an explicit lock as a gap lock when a page splits.
    // Its one result set comes last, after every statement that can wait for a lock: MySqlConnector cannot end a
    // command cancelled while a statement waits after a result set. It is ROW_COUNT() of the insert of the row that
    // names a new item, 1 for a new item and 0 for one found, with LAST_INSERT_ID(). Only a delayed enqueue
    // of an existing waiting key reads its deadline under the lock it already holds. Guard the primary key
    // itself: MySQL can lock the row of a constant subquery even inside an unselected CASE arm.
    private static string EnqueueKeyedSql(string write, string insert)
    {
        return $"""
            DO LAST_INSERT_ID(0);
            INSERT INTO moltaro_work_active_key (queue, item_key)
            VALUES (@queue, @key)
            ON DUPLICATE KEY UPDATE queue = IF(LAST_INSERT_ID({KeyFound}) > 0, queue, '');

            UPDATE moltaro_work_key_item
            SET item_id = LAST_INSERT_ID(item_id)
            WHERE LAST_INSERT_ID() = {KeyFound} AND queue = @queue AND item_key = @key;

            UPDATE moltaro_work_item
            SET fence = IF(LAST_INSERT_ID(id * 10 + state) > 0, fence, 0){write}
            WHERE LAST_INSERT_ID() NOT IN (0, {KeyFound}) AND id = LAST_INSERT_ID();

            {insert}
            FROM DUAL
            WHERE LAST_INSERT_ID() IN (0, {KeyFound});

            INSERT INTO moltaro_work_key_item (queue, item_key, item_id)
            SELECT @queue, @key, LAST_INSERT_ID()
            FROM DUAL
            WHERE ROW_COUNT() = 1;

            SELECT ROW_COUNT(), CAST(LAST_INSERT_ID() AS SIGNED),
                (SELECT TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), due_at)
                 FROM moltaro_work_item
                 WHERE id = CASE WHEN @delay > 0 AND ROW_COUNT() = 0 AND LAST_INSERT_ID() % 10 IN (1, 4)
                                 THEN LAST_INSERT_ID() DIV 10 END
                 FOR UPDATE);
            """;
    }

    // The new waiting item of a coalescing enqueue, as the SELECT of an insert.
    private const string NewCoalescingItem =
        $"""
        INSERT INTO moltaro_work_item (queue, state, item_key, scope, due_at, enqueued_at)
        SELECT @queue, 1, @key, @scope, {Due}, UTC_TIMESTAMP(6)
        """;

    // The new waiting item of a log or run enqueue, with its payload, as the SELECT of an insert.
    private const string NewItemWithPayload =
        $"""
        INSERT INTO moltaro_work_item (queue, state, item_key, scope, payload, due_at, enqueued_at)
        SELECT @queue, 1, @key, @scope, @payload, {Due}, UTC_TIMESTAMP(6)
        """;

    // The enqueue of a coalescing item: an item of the key that waits, is held or is dead takes the enqueue, as Coalesce
    // says, after the assignment that reads its state.
    private static readonly string EnqueueCoalescingSql = EnqueueKeyedSql(
        $"""
        ,
            {Coalesce}
        """,
        NewCoalescingItem);

    // The enqueue of a log or run item with a key: the active item of the key is reported, its row locked until the
    // caller's transaction ends and unchanged, and the payload dropped.
    private static readonly string EnqueueKeyedWithPayloadSql = EnqueueKeyedSql("", NewItemWithPayload);

    // The enqueue of a log or run item without a key: a new item, which no other item's key meets. It returns what
    // EnqueueKeyedSql returns for a new item.
    private const string EnqueueWithoutKeySql =
        $"""
        {NewItemWithPayload};
        SELECT ROW_COUNT(), CAST(LAST_INSERT_ID() AS SIGNED);
        """;

    // The temporary table of the session through which a batch enqueue passes its requests, and their results, from one
    // statement to the next, as Step passes the items of the store's own operations; it is created on the caller's
    // connection, so the caller's database user needs the right CREATE TEMPORARY TABLES. lock_order numbers the requests
    // in the order in which the batch writes them; position is a request's place in the call, from 1; lead_position is
    // the position of the first request of its key, which writes for every request of its key, or its own without a key;
    // delay is the delay that the lead writes; id and state record what the lead's enqueue added or found. The DELETE
    // names every row by a range of lock_order because the caller's session may have sql_safe_updates on, which refuses
    // an UPDATE or a DELETE whose WHERE uses no key (1175).
    private const string BatchRequestsTable =
        """
        CREATE TEMPORARY TABLE IF NOT EXISTS moltaro_work_request (
            lock_order    bigint       NOT NULL,
            position      bigint       NOT NULL,
            lead_position bigint       NOT NULL,
            queue         varchar(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
            item_key      varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            scope         varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            payload       longtext     CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            delay         bigint       NOT NULL,
            id            bigint       NULL,
            state         tinyint      NULL,
            inserted_at   datetime(6)  NULL,
            PRIMARY KEY (lock_order)
        );
        DELETE FROM moltaro_work_request WHERE lock_order > 0;
        """;

    // The due time of a request of the temporary table: the database's now plus its delay.
    private const string RequestDue = "UTC_TIMESTAMP(6) + INTERVAL request.delay MICROSECOND";

    // A batch enqueue, in one command in the caller's transaction, at its isolation. The JSON of RequestsJson carries
    // one request per element, which JSON_TABLE numbers from 1 as its position: its queue's name, and its key, scope
    // and payload, each null where it has none, and its delay in microseconds; a value that does not fit its column
    // fails the command instead of becoming NULL.
    //
    // The insert records the requests in the temporary table, numbered in the lock order: the order of the queue and the
    // key under the binary collations of the primary key of moltaro_work_active_key, the requests of one key in request
    // order and the requests without a key first in their queue. The requests of one key fold into the write of the
    // first, its lead, as single enqueues in request order would leave the item: the lead decides whether an item is
    // added, with its scope and its payload, and a later request only enqueues into that item. For a coalescing key that
    // is the earliest due time, so the lead writes the shortest delay of its key; for a log or run key a later request
    // changes nothing. A request without a key is its own lead. A coalescing request carries no payload and a log or run
    // request always one, as the core passes them.
    //
    // Then each request in the lock order takes the statements of LeadSql, which enqueue a lead as EnqueueKeyedSql
    // enqueues one key, and a request without a key as EnqueueWithoutKeySql adds its item: the key's row, the row that
    // names its item and the item's row, locked in that order, or the new item and the row that names it, and no other
    // record. So the rows of the batch are locked in key order, no statement touches a row twice, and every new item
    // gets its id from an insert of its own, which LAST_INSERT_ID() then names; no consecutive ids are assumed. A
    // request that is not a lead changes nothing.
    //
    // The update then changes each coalescing item that a lead found, which its lead locked, as Coalesce says, by the
    // state recorded before the write: MySQL assigns the columns of an update of several tables in no promised order, so
    // every assignment reads the item's state from the temporary table, and none reads a column that another changes
    // for that state. The one result set comes last, as in EnqueueKeyedSql: a row per request, by its position, with the
    // id of the item that its lead added or found, and whether the request added it, which only a lead does, by a new
    // item or by reviving a dead coalescing one. A new lead records the time just after its insert so that
    // waits for later keys count toward its delay without locking the newly inserted row again.
    private static string EnqueueBatchSql(int count)
    {
        var leads = new StringBuilder();

        for (int lockOrder = 1; lockOrder <= count; lockOrder++)
        {
            leads.Append(LeadSql(lockOrder));
        }

        return $"""
            {BatchRequestsTable}
            INSERT INTO moltaro_work_request (lock_order, position, lead_position, queue, item_key, scope, payload, delay)
            SELECT
                ROW_NUMBER() OVER (ORDER BY request.queue, request.item_key, request.position),
                request.position,
                CASE WHEN request.item_key IS NULL THEN request.position ELSE MIN(request.position) OVER key_requests END,
                request.queue,
                request.item_key,
                request.scope,
                request.payload,
                CASE WHEN request.payload IS NULL THEN MIN(request.delay) OVER key_requests ELSE request.delay END
            FROM JSON_TABLE(
                @requests,
                '$[*]' COLUMNS (
                    position FOR ORDINALITY,
                    queue varchar(100) CHARACTER SET ascii COLLATE ascii_bin PATH '$[0]' ERROR ON EMPTY ERROR ON ERROR,
                    item_key varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin PATH '$[1]' ERROR ON EMPTY ERROR ON ERROR,
                    scope varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin PATH '$[2]' ERROR ON EMPTY ERROR ON ERROR,
                    payload longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin PATH '$[3]' ERROR ON EMPTY ERROR ON ERROR,
                    delay bigint PATH '$[4]' ERROR ON EMPTY ERROR ON ERROR)
            ) AS request
            WINDOW key_requests AS (PARTITION BY request.queue, request.item_key);
            {leads}
            UPDATE moltaro_work_request AS request
            STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = request.id
            SET item.due_at = CASE
                    WHEN request.state = 4 THEN {RequestDue}
                    WHEN request.state = 1 AND item.attempts = 0 AND {RequestDue} < item.due_at THEN {RequestDue}
                    ELSE item.due_at
                END,
                item.again_due_at = CASE
                    WHEN request.state = 2 AND (item.again_due_at IS NULL OR {RequestDue} < item.again_due_at) THEN {RequestDue}
                    ELSE item.again_due_at
                END,
                item.attempts = CASE WHEN request.state = 4 THEN 0 ELSE item.attempts END,
                item.finished_at = CASE WHEN request.state = 4 THEN NULL ELSE item.finished_at END,
                item.state = CASE WHEN request.state = 4 THEN 1 ELSE item.state END
            WHERE request.payload IS NULL AND request.state IS NOT NULL;

            SELECT
                position,
                CASE WHEN item_key IS NULL THEN id ELSE FIRST_VALUE(id) OVER key_requests END,
                position = lead_position AND (state IS NULL OR state = 4),
                CASE WHEN item_key IS NULL THEN until_due ELSE FIRST_VALUE(until_due) OVER key_requests END
            FROM (
                SELECT position, lead_position, queue, item_key, id, state,
                    CASE
                        WHEN request.id IS NULL OR delay = 0 THEN NULL
                        WHEN state IS NULL THEN delay - TIMESTAMPDIFF(MICROSECOND, inserted_at, UTC_TIMESTAMP(6))
                        WHEN state IN (1, 4) THEN (
                            SELECT TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), item.due_at)
                            FROM moltaro_work_item AS item WHERE item.id = request.id FOR UPDATE
                        )
                    END AS until_due
                FROM moltaro_work_request AS request
            ) AS results
            WINDOW key_requests AS (PARTITION BY queue, item_key ORDER BY position);
            """;
    }

    // The statements of the request at lockOrder in the temporary table, each of which changes nothing unless the
    // request is a lead. They are those of EnqueueKeyedSql, with the queue and the key of the lead, and LAST_INSERT_ID()
    // carries what each found to the next, as it says; a lead without a key skips the key's rows and adds its item. The
    // last records in the temporary table what the lead added or found: the id of the item, and the state that a found
    // item had, NULL for a new item. ROW_COUNT() is that of the insert of the row that names a new item, 1 for a new item
    // of a key, and LAST_INSERT_ID() is the new item's id, or ten times the found item's id plus its state.
    private static string LeadSql(int lockOrder)
    {
        return $"""
            DO LAST_INSERT_ID(0);
            INSERT INTO moltaro_work_active_key (queue, item_key)
            SELECT queue, item_key
            FROM moltaro_work_request
            WHERE lock_order = {lockOrder} AND position = lead_position AND item_key IS NOT NULL
            ON DUPLICATE KEY UPDATE queue = IF(LAST_INSERT_ID({KeyFound}) > 0, moltaro_work_active_key.queue, '');

            UPDATE moltaro_work_request AS request
            STRAIGHT_JOIN moltaro_work_key_item AS key_item FORCE INDEX (PRIMARY)
                ON key_item.queue = request.queue AND key_item.item_key = request.item_key
            SET key_item.item_id = LAST_INSERT_ID(key_item.item_id)
            WHERE LAST_INSERT_ID() = {KeyFound} AND request.lock_order = {lockOrder};

            UPDATE moltaro_work_item
            SET fence = IF(LAST_INSERT_ID(id * 10 + state) > 0, fence, 0)
            WHERE LAST_INSERT_ID() NOT IN (0, {KeyFound}) AND id = LAST_INSERT_ID();

            INSERT INTO moltaro_work_item (queue, state, item_key, scope, payload, due_at, enqueued_at)
            SELECT request.queue, 1, request.item_key, request.scope, request.payload, {RequestDue}, UTC_TIMESTAMP(6)
            FROM moltaro_work_request AS request
            WHERE LAST_INSERT_ID() IN (0, {KeyFound}) AND request.lock_order = {lockOrder} AND request.position = request.lead_position;

            INSERT INTO moltaro_work_key_item (queue, item_key, item_id)
            SELECT queue, item_key, LAST_INSERT_ID()
            FROM moltaro_work_request
            WHERE ROW_COUNT() = 1 AND lock_order = {lockOrder} AND item_key IS NOT NULL;

            UPDATE moltaro_work_request
            SET id = IF(item_key IS NULL OR ROW_COUNT() = 1, LAST_INSERT_ID(), LAST_INSERT_ID() DIV 10),
                state = IF(item_key IS NULL OR ROW_COUNT() = 1, NULL, LAST_INSERT_ID() % 10),
                inserted_at = UTC_TIMESTAMP(6)
            WHERE lock_order = {lockOrder} AND position = lead_position;

            """;
    }

    // The candidates of an unscoped claim, locked in one statement: first the held items whose lease ended, by
    // lease_until, so that an item whose holder died is taken by the next claim, then the waiting items that are due,
    // by due_at and id. Each source is read in that order through its index by a consistent read, which locks no record
    // of the index, and each row it finds is locked through the primary key, skipping a row that another transaction
    // locks, and judged by its latest committed version. A locking read of the index range would lock the record after
    // the range, of another queue too, before it saw that the range had ended. The LIMIT of each source and the outer
    // one count the rows locked, so the reading, and the locking, stops at the count and one more, whichever source
    // they come from; MySQL reads the two parts of a UNION ALL one after the other and inserts the rows in that order.
    // Every candidate is marked locked. Each locking EXISTS of the store is kept a dependent subquery, NO_SEMIJOIN, so
    // that it runs for one row at a time in the order of the read: as a semijoin MySQL may plan a hash join that reads,
    // and locks, the rows of the item table outside the range, of other queues too. Each candidate records the
    // statement's now in at, one instant for the whole statement, from which the claim's end reads the next due time.
    private const string LockClaimableSql =
        """
        INSERT INTO moltaro_work_step (id, source, at, flag)
        (
            SELECT ended.id, 1, UTC_TIMESTAMP(6), 1
            FROM moltaro_work_item AS ended FORCE INDEX (moltaro_work_item_held)
            WHERE ended.queue = @queue AND ended.state = 2 AND ended.lease_until <= UTC_TIMESTAMP(6)
                AND EXISTS (
                    SELECT /*+ NO_SEMIJOIN() */ 1
                    FROM moltaro_work_item AS item
                    WHERE item.id = ended.id AND item.state = 2 AND item.lease_until <= UTC_TIMESTAMP(6)
                    FOR UPDATE SKIP LOCKED)
            ORDER BY ended.lease_until, ended.id
            LIMIT @found
        )
        UNION ALL
        (
            SELECT due.id, 2, UTC_TIMESTAMP(6), 1
            FROM moltaro_work_item AS due FORCE INDEX (moltaro_work_item_waiting)
            WHERE due.queue = @queue AND due.state = 1 AND due.due_at <= UTC_TIMESTAMP(6)
                AND EXISTS (
                    SELECT /*+ NO_SEMIJOIN() */ 1
                    FROM moltaro_work_item AS item
                    WHERE item.id = due.id AND item.state = 1 AND item.due_at <= UTC_TIMESTAMP(6)
                    FOR UPDATE SKIP LOCKED)
            ORDER BY due.due_at, due.id
            LIMIT @found
        )
        UNION ALL SELECT 0, 0, UTC_TIMESTAMP(6), NULL
        LIMIT @found;
        """;

    // Takes the first count of the locked candidates, by their position; the one beyond them stays locked until the
    // claim's transaction ends, a moment later.
    private const string TakeSql = "UPDATE moltaro_work_step SET flag = 2 WHERE flag = 1 ORDER BY position LIMIT @count;";

    // The end of a claim. The rows it locked cannot change before the update, which gives each taken candidate that
    // passes "taken" a new fence, counts its attempt and leases it from the database's now. Then the claims, in the
    // order of their position: a taken candidate that the update left out is still waiting. Then, as a result set of
    // its own, the number of the candidates it locked, from which the store tells whether more is claimable, the time
    // until the queue's next waiting item falls due, and whether a report is due.
    //
    // The final UNION arm records the lock statement's clock even for an empty claim. When LIMIT
    // excludes it, the candidates already carry the same time. Only real candidates have a flag.
    // MySQL reads a derived table of one aggregated row as a
    // constant table, so the scalar subquery's outer reference is a constant: it reads the forced waiting index as a
    // range from that now, in the index's order, and stops at its first entry that passes waiting, also where no
    // statistics know of the items due later. A due item that the claim did not take, beyond its count or locked by
    // another transaction, is not counted. Beside it, whether the earliest pending report of the queue, one entry of
    // its index on queue and due_at, is due at that now. These are consistent reads, which lock nothing, after the
    // update and the scope rows of a scoped claim, so that they see the scopes this claim took.
    private static string Claimed(string taken, string waiting)
    {
        return $"""
            UPDATE moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
            SET item.state = 2,
                item.fence = item.fence + 1,
                item.attempts = item.attempts + 1,
                item.lease_until = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND,
                item.claimed_at = UTC_TIMESTAMP(6)
            WHERE {taken};

            SELECT item.id, item.item_key, item.scope, item.payload, item.attempts, item.fence
            FROM moltaro_work_step AS step
            JOIN moltaro_work_item AS item ON item.id = step.id
            WHERE step.flag = 2 AND item.state = 2
            ORDER BY step.position;

            SELECT
                claim.found,
                TIMESTAMPDIFF(MICROSECOND, claim.now, (
                    SELECT item.due_at
                    FROM moltaro_work_item AS item FORCE INDEX (moltaro_work_item_waiting)
                    WHERE item.queue = @queue AND item.state = 1 AND item.due_at > claim.now
                        {waiting}
                    ORDER BY item.due_at
                    LIMIT 1
                )) AS until_due,
                TIMESTAMPDIFF(MICROSECOND, claim.now, (
                    SELECT report.due_at
                    FROM moltaro_work_report AS report
                    WHERE report.queue = @queue
                    ORDER BY report.due_at
                    LIMIT 1
                )) AS until_report
            FROM (
                SELECT COUNT(flag) AS found, MAX(at) AS now
                FROM moltaro_work_step
            ) AS claim;
            """;
    }

    // The claim of a queue that is not scoped, in one command: its candidates, the count it takes of them, and its end.
    private static readonly string ClaimSql =
        Atomic($"""
        {Step}
        {LockClaimableSql}
        {TakeSql}
        {Claimed("step.flag = 2", string.Empty)}
        """);

    // The candidates of a scoped claim, locked in one statement, as in LockClaimableSql, each with its scope (rule 10,
    // D9): first the held items whose lease ended, which are claimed again with the rows that name them, then the due
    // waiting items, walked in the order of due_at and id through the waiting index. The walk passes over an item whose
    // scope has a row and an item that an earlier waiting item of its scope precedes, which one seek of the scoped index
    // finds; an item without a scope is not serialized. So the waiting items of a held scope, and the later ones of a
    // free scope, are left out before it counts: they never fill its count, and the one item more that it locks is one
    // that a larger count would have taken.
    //
    // The checks are consistent reads, which lock nothing, and judge each item on the statement's snapshot, so a due
    // item that another transaction locks is skipped and keeps the later items of its scope out of this claim until
    // that transaction ends. Each is a dependent subquery, run for one row at a time as a lookup of the scope's
    // primary key, NO_SEMIJOIN, or of the scope's first entry in the scoped index, so that no plan joins the scope rows
    // or the scoped index of the whole queue. The locking EXISTS comes after them, and MySQL evaluates the conditions of
    // a row in their order, so it locks a row only once the row passed them: the claim locks the items it takes and one
    // more, never an item that it leaves out. The check of an earlier item compares the item with the first waiting item
    // of its scope, and reads one entry, the scope's first, because its order is the whole prefix of the forced index;
    // ordered by due_at and id alone, MySQL sorts per row. The walk reads each due item it passes over, of a held scope
    // or behind an earlier item of its scope: where many items of one scope fall due before those of other scopes, a
    // claim reads each of them. Each candidate records the statement's now in at, as in LockClaimableSql.
    private const string LockScopedClaimableSql =
        """
        INSERT INTO moltaro_work_step (id, source, scope, at, flag)
        (
            SELECT ended.id, 1, ended.scope, UTC_TIMESTAMP(6), 1
            FROM moltaro_work_item AS ended FORCE INDEX (moltaro_work_item_held)
            WHERE ended.queue = @queue AND ended.state = 2 AND ended.lease_until <= UTC_TIMESTAMP(6)
                AND EXISTS (
                    SELECT /*+ NO_SEMIJOIN() */ 1
                    FROM moltaro_work_item AS item
                    WHERE item.id = ended.id AND item.state = 2 AND item.lease_until <= UTC_TIMESTAMP(6)
                    FOR UPDATE SKIP LOCKED)
            ORDER BY ended.lease_until, ended.id
            LIMIT @found
        )
        UNION ALL
        (
            SELECT due.id, 2, due.scope, UTC_TIMESTAMP(6), 1
            FROM moltaro_work_item AS due FORCE INDEX (moltaro_work_item_waiting)
            WHERE due.queue = @queue AND due.state = 1 AND due.due_at <= UTC_TIMESTAMP(6)
                AND (
                    due.scope IS NULL
                    OR NOT EXISTS (
                        SELECT /*+ NO_SEMIJOIN() */ 1
                        FROM moltaro_work_scope AS hold
                        WHERE hold.queue = @queue AND hold.scope = due.scope)
                    AND due.id = (
                        SELECT first.id
                        FROM moltaro_work_item AS first FORCE INDEX (moltaro_work_item_scoped)
                        WHERE first.queue = @queue AND first.state = 1 AND first.scope = due.scope
                        ORDER BY first.queue, first.state, first.scope, first.due_at, first.id
                        LIMIT 1))
                AND EXISTS (
                    SELECT /*+ NO_SEMIJOIN() */ 1
                    FROM moltaro_work_item AS item
                    WHERE item.id = due.id AND item.state = 1 AND item.due_at <= UTC_TIMESTAMP(6)
                    FOR UPDATE SKIP LOCKED)
            ORDER BY due.due_at, due.id
            LIMIT @found
        )
        UNION ALL SELECT 0, 0, NULL, UTC_TIMESTAMP(6), NULL
        LIMIT @found;
        """;

    // The scope rows of the taken waiting items with a scope, inserted one after another in the order of the scope, so
    // that two claims never wait for each other's rows in a cycle. A row that another transaction inserted after the
    // walk's snapshot waits for that transaction; once it committed the duplicate changes nothing, never a unique violation, and
    // once it rolled back the row is inserted.
    private const string HoldScopesSql =
        """
        INSERT INTO moltaro_work_scope (queue, scope, item_id)
        SELECT @queue, scope, id
        FROM moltaro_work_step
        WHERE flag = 2 AND source = 2 AND scope IS NOT NULL
        ORDER BY scope
        ON DUPLICATE KEY UPDATE item_id = item_id;
        """;

    // The candidates that a scoped claim takes: a held item whose lease ended, which its scope row names, an item without
    // a scope, and an item whose scope row names it. A count of rows cannot tell the claim's own insert from a duplicate
    // that changed nothing, but a committed scope row names an item that its claim holds and locked, so a row that names
    // this claim's candidate, which this claim holds locked, is the one it inserted. A claim that lost such a race took
    // fewer than it asked for and reports no more claimable work.
    private const string ScopedTaken =
        """
        step.flag = 2
            AND (
                step.source = 1
                OR step.scope IS NULL
                OR EXISTS (
                    SELECT 1
                    FROM moltaro_work_scope AS hold
                    WHERE hold.queue = @queue AND hold.scope = step.scope AND hold.item_id = step.id))
        """;

    // The waiting items whose due time a scoped claim counts, with the look's filter of the scopes: an item without a
    // scope, and one whose scope has no row, the rows that this claim inserted included, a dependent subquery,
    // NO_SEMIJOIN, so that no plan joins the scope rows of the whole queue. An item that waits behind an earlier item
    // of its scope is counted, and the read passes each waiting item of a held scope that falls due before the first
    // that passes.
    private const string ScopedWaiting =
        """
        AND (
            item.scope IS NULL
            OR NOT EXISTS (
                SELECT /*+ NO_SEMIJOIN() */ 1
                FROM moltaro_work_scope AS hold
                WHERE hold.queue = @queue AND hold.scope = item.scope))
        """;

    // The claim of a scoped queue, in one command, as ClaimSql with the scope rows: its candidates, the count it takes
    // of them, the scope rows of those it takes, and its end.
    private static readonly string ClaimScopedSql =
        Atomic($"""
        {Step}
        {LockScopedClaimableSql}
        {TakeSql}
        {HoldScopesSql}
        {Claimed(ScopedTaken, ScopedWaiting)}
        """);

    // The heartbeat of a batch, in one command. Each claim is a row of the temporary table, at its position in the
    // batch, from 1. The locking read of each row through the primary key skips a row that another transaction locks,
    // so that it waits for no enqueue of a key and delays no other claim, and judges the row by its latest committed
    // version and the claim's fence, claim by claim: flag 2 where the item is held with the claim's fence, 1 where it is
    // not, and NULL where another transaction locks the row or it is gone. Two claims of one item, the one whose lease
    // ended and the one that took the item again, are judged each by its own fence. The result names a claim by its
    // position: renewed, refused, or not at all where another transaction locks the row, which a consistent read still
    // finds.
    private static string HeartbeatSql(int count)
    {
        var claims = new StringBuilder();

        for (int position = 1; position <= count; position++)
        {
            if (position > 1)
            {
                claims.Append(", ");
            }

            claims.Append(CultureInfo.InvariantCulture, $"({position}, @id{position}, @fence{position})");
        }

        return $"""
            {Step}
            INSERT INTO moltaro_work_step (position, id, fence)
            VALUES {claims};

            UPDATE moltaro_work_step AS step
            SET step.flag = (
                SELECT CASE WHEN item.state = 2 AND item.fence = step.fence THEN 2 ELSE 1 END
                FROM moltaro_work_item AS item
                WHERE item.id = step.id
                FOR UPDATE SKIP LOCKED);

            UPDATE moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
            SET item.lease_until = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND
            WHERE step.flag = 2;

            SELECT step.position, CASE WHEN step.flag = 2 THEN 1 ELSE 0 END
            FROM moltaro_work_step AS step
            WHERE step.flag IS NOT NULL
                OR NOT EXISTS (SELECT 1 FROM moltaro_work_item AS item WHERE item.id = step.id);
            """;
    }

    // Deletes the row of the key of the item that a fenced write recorded, and then the row that names the item, where
    // condition holds, so that the key is free again. The write locked both rows first; an item without a key has none,
    // and a write that the fence refused recorded no item, so it deletes nothing.
    private static string FreeKey(string condition)
    {
        return $"""
            DELETE held_key
            FROM moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_active_key AS held_key FORCE INDEX (PRIMARY)
                ON held_key.queue = @queue AND held_key.item_key = @key
            {condition};

            DELETE held_item
            FROM moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_key_item AS held_item FORCE INDEX (PRIMARY)
                ON held_item.queue = @queue AND held_item.item_key = @key AND held_item.item_id = step.id
            {condition};
            """;
    }

    // The fenced writes below each end a hold, in one command that EndingHold makes, on the item that the command locked
    // and recorded in the temporary table where it is held with the claim's fence. A completion of a coalescing item: one
    // without a mark is deleted, one with a mark is waiting again at the mark's due time with its attempts at zero.
    // The choice reads the mark of the locked row, as the recorded again_due_at, so a mark that an enqueue committed
    // while the completion waited for it is applied, and the current holder is never refused for the lock. A deleted
    // item's key is free again.
    private static readonly string CompleteCoalescing =
        $"""
        DELETE item
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        WHERE step.at IS NULL;

        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET item.state = 1,
            item.due_at = step.at,
            item.again_due_at = NULL,
            item.lease_until = NULL,
            item.attempts = 0
        WHERE step.at IS NOT NULL;

        {FreeKey("WHERE step.at IS NULL")}
        """;

    // A completed log item is deleted, and its key is free again.
    private static readonly string DeleteLog =
        $"""
        DELETE item
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id;

        {FreeKey("")}
        """;

    // A completed run is finished, kept with its attempts, times and last reason, and gives up its key.
    private static readonly string FinishRun =
        $"""
        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET item.state = 3,
            item.lease_until = NULL,
            item.finished_at = UTC_TIMESTAMP(6);

        {FreeKey("")}
        """;

    // A retried item is waiting after the delay, the backoff of its attempt, with its attempts and the reason; a mark to
    // run again stays for the next attempt.
    private const string Retry =
        """
        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET item.state = 1,
            item.due_at = UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND,
            item.lease_until = NULL,
            item.reason = @reason;
        """;

    // A given-up item is dead with the reason; a dead log or run item gives up its key, while a coalescing item keeps its
    // key in every state. A coalescing item with a mark, the recorded again_due_at, is revived at once instead, as an
    // enqueue of a dead item would revive it: waiting at the mark's due time, with its attempts at zero and the
    // reason kept. A log or run item never has a mark. MySQL assigns the columns of an update of several tables in no
    // promised order, so every assignment reads the record or its own column as it was.
    //
    // An item that became dead, one without a mark, gets its pending report in the same command, due at the database's
    // now, with the claim's fence, which the update keeps; ON DUPLICATE KEY UPDATE replaces the stale report of an
    // earlier death, and a revived item gets none. The insert comes after the item's row was locked, the lock order of
    // docs/storage.md. It waits for a take that has locked the stale report, which reads the item as held and deletes the
    // report; the insert then adds the report. No other transaction adds a report of the item, because a give-up of the
    // item holds its row.
    private static readonly string GiveUp =
        $"""
        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET item.state = CASE WHEN step.at IS NULL THEN 4 ELSE 1 END,
            item.due_at = COALESCE(step.at, item.due_at),
            item.again_due_at = NULL,
            item.lease_until = NULL,
            item.attempts = CASE WHEN step.at IS NULL THEN item.attempts ELSE 0 END,
            item.finished_at = CASE WHEN step.at IS NULL THEN UTC_TIMESTAMP(6) END,
            item.reason = @reason;

        INSERT INTO moltaro_work_report (item_id, queue, fence, due_at)
        SELECT id, @queue, @fence, UTC_TIMESTAMP(6)
        FROM moltaro_work_step
        WHERE at IS NULL
        ON DUPLICATE KEY UPDATE fence = @fence, due_at = UTC_TIMESTAMP(6);

        {FreeKey("WHERE NOT @coalescing")}
        """;

    // A released item is waiting after the delay, zero for a stop and the handler's for a defer, with the attempt of
    // this claim given back, because the stop or the defer, not the item, ended it; a mark stays, as with a retry, and
    // so does the reason.
    private const string Release =
        """
        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET item.state = 1,
            item.due_at = UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND,
            item.lease_until = NULL,
            item.attempts = item.attempts - 1;
        """;

    // The outcomes of a batch, in one command. The JSON of OutcomesJson carries one outcome per element, which
    // JSON_TABLE numbers from 1 as its position: the claim's id and fence, its kind, 1 complete, 2 retry, 3 give-up or 4
    // release as WorkOutcomeKindEnum numbers them, its delay in microseconds and its reason, each read only where the
    // single write of its kind takes it; a value that is missing or does not fit its column fails the command instead of
    // becoming NULL. The claims are of one queue, whose shape @coalescing and @run give.
    //
    // The insert records each outcome with its item's key and scope, from a consistent read: at READ COMMITTED, where
    // the store's transactions run, an INSERT ... SELECT reads its source without a lock, and a held item's key and
    // scope do not change while it is held. An item that is gone has no row to record, and its outcome is refused.
    //
    // The two updates of flag then lock the recorded items one at a time, as the single writes lock them, in the order
    // of their ORDER BY, which a single-table UPDATE follows row by row, its subquery's locking read included: the items
    // with a key in key order, the order of the primary keys of the key's tables under utf8mb4_0900_bin, each through
    // the key's row, the row that names the item and the item's row, as LockHeldThroughKeySql locks them; then the items
    // without a key in id order, through the item's row. Each locking read waits for a transaction that locks one of its
    // rows, such as a caller's enqueue of the key, and judges the rows by their latest committed version: flag 2 where
    // the item is still held with the claim's fence, 1 where it is not, and NULL where a row is gone. Every item is
    // locked before an item, a report, a key's row or a scope row is written, and the locks are kept until the commit.
    //
    // The next update records the mark of each held item in at, read after the locks, so as the latest commit left it:
    // MySQL assigns the columns of an update of several tables in no promised order, so the write cannot read the mark
    // from the row that it changes. The delete removes a completed log item and a completed coalescing item without a
    // mark; the update writes every other held outcome, each column as the single write of its kind sets it: a completed
    // run is finished, a completed coalescing item with a mark waits at the mark's due time, a retry and a release wait
    // after their delay, and a give-up is dead, or revives a coalescing item with a mark, as GiveUp writes it. Each item
    // that became dead gets its pending report as GiveUp gives it one, in id order; the key's rows of each item that
    // gives its key up are deleted, as FreeKey deletes them, and the scope rows of the written items, as EndingHold
    // deletes them. The first result lists the written positions. The second reads the queue after the writes.
    private static readonly string WriteOutcomesSql =
        Atomic($"""
        {Step}
        INSERT INTO moltaro_work_step (position, id, fence, kind, delay, reason, item_key, scope)
        SELECT outcome.position, outcome.id, outcome.fence, outcome.kind, outcome.delay, outcome.reason, item.item_key, item.scope
        FROM JSON_TABLE(
            @outcomes,
            '$[*]' COLUMNS (
                position FOR ORDINALITY,
                id bigint PATH '$[0]' ERROR ON EMPTY ERROR ON ERROR,
                fence bigint PATH '$[1]' ERROR ON EMPTY ERROR ON ERROR,
                kind tinyint PATH '$[2]' ERROR ON EMPTY ERROR ON ERROR,
                delay bigint PATH '$[3]' ERROR ON EMPTY ERROR ON ERROR,
                reason text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin PATH '$[4]' ERROR ON EMPTY ERROR ON ERROR)
        ) AS outcome
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = outcome.id;

        UPDATE moltaro_work_step AS step
        SET step.flag = (
            SELECT IF(item.state = 2 AND item.fence = step.fence, 2, 1)
            FROM moltaro_work_active_key AS held_key
            STRAIGHT_JOIN moltaro_work_key_item AS held_item ON held_item.queue = held_key.queue AND held_item.item_key = held_key.item_key
            STRAIGHT_JOIN moltaro_work_item AS item ON item.id = held_item.item_id
            WHERE held_key.queue = @queue AND held_key.item_key = step.item_key AND held_item.item_id = step.id
            FOR UPDATE)
        WHERE step.item_key IS NOT NULL
        ORDER BY step.item_key, step.id;

        UPDATE moltaro_work_step AS step
        SET step.flag = (
            SELECT IF(item.state = 2 AND item.fence = step.fence, 2, 1)
            FROM moltaro_work_item AS item
            WHERE item.id = step.id
            FOR UPDATE)
        WHERE step.item_key IS NULL
        ORDER BY step.id;

        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET step.at = item.again_due_at
        WHERE step.flag = 2;

        DELETE item
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        WHERE step.flag = 2 AND step.kind = 1 AND NOT @run AND (NOT @coalescing OR step.at IS NULL);

        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
        SET item.state = CASE
                WHEN step.kind = 1 AND @run THEN 3
                WHEN step.kind = 3 AND step.at IS NULL THEN 4
                ELSE 1
            END,
            item.due_at = CASE
                WHEN step.kind IN (2, 4) THEN UTC_TIMESTAMP(6) + INTERVAL step.delay MICROSECOND
                ELSE COALESCE(step.at, item.due_at)
            END,
            item.again_due_at = CASE WHEN step.kind IN (1, 3) THEN NULL ELSE item.again_due_at END,
            item.lease_until = NULL,
            item.attempts = CASE
                WHEN step.kind = 4 THEN item.attempts - 1
                WHEN step.kind IN (1, 3) AND step.at IS NOT NULL THEN 0
                ELSE item.attempts
            END,
            item.finished_at = CASE
                WHEN step.kind = 1 AND @run THEN UTC_TIMESTAMP(6)
                WHEN step.kind = 3 AND step.at IS NULL THEN UTC_TIMESTAMP(6)
                ELSE item.finished_at
            END,
            item.reason = CASE WHEN step.kind IN (2, 3) THEN step.reason ELSE item.reason END
        WHERE step.flag = 2 AND NOT (step.kind = 1 AND NOT @run AND (NOT @coalescing OR step.at IS NULL));

        INSERT INTO moltaro_work_report (item_id, queue, fence, due_at)
        SELECT step.id, @queue, step.fence, UTC_TIMESTAMP(6)
        FROM moltaro_work_step AS step
        WHERE step.flag = 2 AND step.kind = 3 AND step.at IS NULL
        ORDER BY step.id
        ON DUPLICATE KEY UPDATE fence = step.fence, due_at = UTC_TIMESTAMP(6);

        DELETE held_key
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_active_key AS held_key FORCE INDEX (PRIMARY)
            ON held_key.queue = @queue AND held_key.item_key = step.item_key
        WHERE step.flag = 2 AND (step.kind = 1 AND (NOT @coalescing OR step.at IS NULL) OR step.kind = 3 AND NOT @coalescing);

        DELETE held_item
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_key_item AS held_item FORCE INDEX (PRIMARY)
            ON held_item.queue = @queue AND held_item.item_key = step.item_key AND held_item.item_id = step.id
        WHERE step.flag = 2 AND (step.kind = 1 AND (NOT @coalescing OR step.at IS NULL) OR step.kind = 3 AND NOT @coalescing);

        DELETE hold
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_scope AS hold FORCE INDEX (PRIMARY)
            ON hold.queue = @queue AND hold.scope = step.scope AND hold.item_id = step.id
        WHERE step.flag = 2;

        SELECT position FROM moltaro_work_step WHERE flag = 2;
        """ + OutcomeDeadlineSql);

    // Read after the write so a released scope or a mark is visible in the same request.
    private const string OutcomeDeadlineSql =
        """
        SELECT TIMESTAMPDIFF(microsecond, UTC_TIMESTAMP(6), (
            SELECT due_at FROM moltaro_work_item AS item FORCE INDEX (moltaro_work_item_waiting)
            WHERE queue = @queue AND state = 1
                AND (@scoped = 0 OR scope IS NULL OR NOT EXISTS (
                    SELECT 1 FROM moltaro_work_scope AS hold WHERE hold.queue = @queue AND hold.scope = item.scope))
            ORDER BY due_at LIMIT 1
        )),
            EXISTS (SELECT 1 FROM moltaro_work_report WHERE queue = @queue AND due_at <= UTC_TIMESTAMP(6));
        """;

    // Build the two lock paths once. A coalescing item always has a key.
    private static readonly string CompleteCoalescingWithDeadlineSql = CompleteWithDeadline(LockHeldThroughKeySql, CompleteCoalescing);

    private static readonly string DeleteLogWithKeySql = CompleteWithDeadline(LockHeldThroughKeySql, DeleteLog);

    private static readonly string DeleteLogWithoutKeySql = CompleteWithDeadline(LockHeldSql, DeleteLog);

    private static readonly string FinishRunWithKeySql = CompleteWithDeadline(LockHeldThroughKeySql, FinishRun);

    private static readonly string FinishRunWithoutKeySql = CompleteWithDeadline(LockHeldSql, FinishRun);

    private static string CompleteWithDeadline(string lockHeld, string write)
    {
        return Atomic(EndingHold(lockHeld, write) + OutcomeDeadlineSql);
    }

    // A requeued item is waiting at once, with its attempts at zero and its reason kept, in one command. The dead
    // item's row is locked through the primary key and recorded first, so that a delete skips the item while the requeue
    // waits for its key. A log or run item with a key then takes its key back where no other item holds it: the key's
    // row is inserted, or, where it exists, locked by ON DUPLICATE KEY UPDATE as an enqueue locks it, and left as it is.
    // Either waits as an enqueue of the key would: for an enqueue of the key that has not ended, and, as an insert, for a
    // gap lock on the key's place, such as the one that the second of two enqueues racing for a new key keeps once the
    // first rolled back (docs/storage.md). Only where the requeue inserted the key's row is the row that names the item
    // inserted and the item requeued. A coalescing item kept both rows while dead. A requeue is so the one
    // operation that locks an item's row before its key's row, and it cannot deadlock for that: a transaction that holds
    // a key's row never waits for a dead item's row, because no key's row belongs to a dead log or run item and a
    // coalescing requeue locks no key's row. The last statement returns whether the item was dead, and whether it was
    // requeued.
    private static string RequeueSql(string takeKey)
    {
        return $"""
            {Step}
            INSERT INTO moltaro_work_step (id, item_key)
            SELECT id, item_key
            FROM moltaro_work_item
            WHERE id = @id AND queue = @queue AND state = 4
            FOR UPDATE;
            {takeKey}

            UPDATE moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
            SET item.state = 1,
                item.due_at = UTC_TIMESTAMP(6),
                item.attempts = 0,
                item.finished_at = NULL
            WHERE step.flag = 2;

            SELECT COUNT(*), COUNT(flag) FROM moltaro_work_step;
            """;
    }

    // The requeue of a coalescing item, which kept its key's row.
    private static readonly string RequeueCoalescingSql = RequeueSql(
        """

        UPDATE moltaro_work_step SET flag = 2;
        """);

    // The requeue of a log or run item, which takes its key back where it has one and no other item holds it.
    private static readonly string RequeueWithPayloadSql = RequeueSql(
        $"""

        DO LAST_INSERT_ID(0);
        INSERT INTO moltaro_work_active_key (queue, item_key)
        SELECT @queue, item_key
        FROM moltaro_work_step
        WHERE item_key IS NOT NULL
        ON DUPLICATE KEY UPDATE queue = IF(LAST_INSERT_ID({KeyFound}) > 0, moltaro_work_active_key.queue, '');

        UPDATE moltaro_work_step SET flag = 2 WHERE LAST_INSERT_ID() = 0;

        INSERT INTO moltaro_work_key_item (queue, item_key, item_id)
        SELECT @queue, item_key, id
        FROM moltaro_work_step
        WHERE flag = 2 AND item_key IS NOT NULL;
        """);

    // The expired items of one state, under its own retention, at most the count, in the order of finished_at. They are
    // read in that order through the index on queue, state and finished_at by a consistent read, which locks no record of
    // the index, and each row found is locked through the primary key, skipping a row that another transaction locks,
    // such as a requeue or an enqueue that revives a dead item, and judged by its state and finished_at as they are then;
    // so the delete waits for no transaction and deletes nothing that one may change, and LIMIT counts the rows locked. A
    // dead coalescing item keeps the row of its key and the row that names it, which the delete removes too: the key's
    // row is locked first, through its primary key, skipping the item where another transaction locks it, as an enqueue
    // that revives the item does before it locks the item's row. The key is recorded with the item. Each EXISTS is a
    // dependent subquery, as in LockClaimableSql, and MySQL runs the two of a dead item in their order.
    private static string Expired(string state, string retention, string keyLocked)
    {
        return $"""
            (
                SELECT ended.id, ended.finished_at, ended.item_key
                FROM moltaro_work_item AS ended FORCE INDEX (moltaro_work_item_ended)
                WHERE ended.queue = @queue AND ended.state = {state}
                    AND ended.finished_at <= UTC_TIMESTAMP(6) - INTERVAL {retention} MICROSECOND{keyLocked}
                    AND EXISTS (
                        SELECT /*+ NO_SEMIJOIN() */ 1
                        FROM moltaro_work_item AS item
                        WHERE item.id = ended.id AND item.state = {state}
                            AND item.finished_at <= UTC_TIMESTAMP(6) - INTERVAL {retention} MICROSECOND
                        FOR UPDATE SKIP LOCKED)
                ORDER BY ended.finished_at, ended.id
                LIMIT @count
            )
            """;
    }

    // The lock of the row of a dead coalescing item's key, which Expired takes first.
    private const string DeadKeyLocked =
        """

                    AND EXISTS (
                        SELECT /*+ NO_SEMIJOIN() */ 1
                        FROM moltaro_work_active_key AS dead_key
                        WHERE dead_key.queue = @queue AND dead_key.item_key = ended.item_key
                        FOR UPDATE SKIP LOCKED)
        """;

    // The delete of expired items, in one command (rule 11): the expired items of both states, each up to the count; the
    // oldest of them together, at most the count, marked and deleted, with the rows of their keys where freeKeys deletes
    // them, key's row first; the other rows it locked stay locked until its transaction ends, a moment later. It returns
    // the number of items deleted, which a delete counts the same whatever UseAffectedRows sets.
    private static string DeleteExpiredSql(string deadKeyLocked, string freeKeys)
    {
        return $"""
            {Step}
            INSERT INTO moltaro_work_step (id, at, item_key)
            {Expired("3", "@finished_retention", "")}
            UNION ALL
            {Expired("4", "@dead_retention", deadKeyLocked)};

            UPDATE moltaro_work_step SET flag = 2 ORDER BY at, position LIMIT @count;
            {freeKeys}

            DELETE item
            FROM moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_item AS item FORCE INDEX (PRIMARY) ON item.id = step.id
            WHERE step.flag = 2;

            SELECT ROW_COUNT();
            """;
    }

    // The delete of a coalescing queue: a dead item's key's row and the row that names it go with it. A finished state
    // exists only for runs.
    private static readonly string DeleteExpiredCoalescingSql = DeleteExpiredSql(
        DeadKeyLocked,
        """

        DELETE dead_key
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_active_key AS dead_key FORCE INDEX (PRIMARY)
            ON dead_key.queue = @queue AND dead_key.item_key = step.item_key
        WHERE step.flag = 2;

        DELETE dead_item
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_key_item AS dead_item FORCE INDEX (PRIMARY)
            ON dead_item.queue = @queue AND dead_item.item_key = step.item_key AND dead_item.item_id = step.id
        WHERE step.flag = 2;
        """);

    // The delete of a queue of logs or runs, whose ended items gave up their keys.
    private static readonly string DeleteExpiredWithPayloadSql = DeleteExpiredSql("", "");

    // The take of a queue's due reports (rule 13), in one command, by the lock order of docs/storage.md. The first
    // statement reads the due reports in the order of due_at and item_id through the index on queue and due_at by a
    // consistent read, and locks each through the primary key, skipping a report that another transaction locks, a
    // give-up that replaces it, another take or a completion, and judges it by its due_at as it is then; LIMIT counts the
    // reports locked, which it records, and it locks no item. Each statement after it reads anew, at READ COMMITTED, so
    // that no item is older than the report locked. The second marks a locked report live, flag 2, where its item is
    // dead with its fence; it is an UPDATE of the temporary table alone, whose subquery MySQL reads as a consistent read,
    // which locks no item, where a join of the item table in an update of several tables would lock the item's row and
    // could wait for a give-up that waits for the report. Every other locked report is stale, its item requeued,
    // revived, claimed again or deleted, and is deleted; a live report's due time moves to the database's now plus the
    // lease. The live reports come back in the order of the lock, as their items were last claimed, with the items'
    // reasons. The last read checks the item again: an item requeued or deleted after the mark leaves its report leased
    // and not returned, and the take after the lease deletes it.
    private static readonly string TakeReportsSql =
        Atomic($"""
        {Step}
        INSERT INTO moltaro_work_step (id)
        SELECT due.item_id
        FROM moltaro_work_report AS due FORCE INDEX (moltaro_work_report_due)
        WHERE due.queue = @queue AND due.due_at <= UTC_TIMESTAMP(6)
            AND EXISTS (
                SELECT /*+ NO_SEMIJOIN() */ 1
                FROM moltaro_work_report AS report
                WHERE report.item_id = due.item_id AND report.due_at <= UTC_TIMESTAMP(6)
                FOR UPDATE SKIP LOCKED)
        ORDER BY due.due_at, due.item_id
        LIMIT @count;

        UPDATE moltaro_work_step AS step
        SET step.flag = (
            SELECT 2
            FROM moltaro_work_report AS report
            JOIN moltaro_work_item AS item ON item.id = report.item_id
            WHERE report.item_id = step.id AND item.state = 4 AND item.fence = report.fence);

        DELETE report
        FROM moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_report AS report FORCE INDEX (PRIMARY) ON report.item_id = step.id
        WHERE step.flag IS NULL;

        UPDATE moltaro_work_step AS step
        STRAIGHT_JOIN moltaro_work_report AS report FORCE INDEX (PRIMARY) ON report.item_id = step.id
        SET report.due_at = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND
        WHERE step.flag = 2;

        SELECT item.id, item.item_key, item.scope, item.payload, item.attempts, item.reason, report.fence
        FROM moltaro_work_step AS step
        JOIN moltaro_work_report AS report ON report.item_id = step.id
        JOIN moltaro_work_item AS item ON item.id = step.id
        WHERE step.flag = 2 AND item.state = 4 AND item.fence = report.fence
        ORDER BY step.position;
        """);

    // The completion of a report: the row is deleted while it has the report's fence, in one statement that locks the
    // report alone.
    private const string CompleteReportSql =
        """
        DELETE FROM moltaro_work_report
        WHERE item_id = @item_id AND fence = @fence
        """;

    // The next due times of a queue, in one statement, as durations in microseconds from UTC_TIMESTAMP(6), one instant
    // within the statement; negative once the time has passed, and NULL where there is none. The store takes the earlier
    // of the pair of expiries. An item is claimable at once while a held item's lease has ended, and otherwise when the
    // earliest waiting item without a scope, or of a scope that has no row, is due: a lease that has not ended is never a
    // due time, and a waiting item of a held scope is claimable only once that hold ended. The earliest waiting
    // item of a free scope is the first of its scope, so the look needs no check of earlier items. It walks the waiting
    // index in the order of due_at from its first entry and stops at the first item that passes; the check of the scope
    // row is a dependent subquery, as in LockScopedClaimableSql, and it reads each waiting item of a held scope that
    // falls due before that item. A queue that is not scoped leaves the scope rows out (@scoped) and takes the first
    // waiting item, one with a scope as well, which a process that declared the queue scoped may have left and which
    // ClaimSql claims. The earliest finished and dead item are each read in order from the first entry of its range of
    // an index. For the gauges, the statement counts the queue's waiting items and its dead items, each through its
    // range of whichever of the four indexes that begin with queue and state the optimizer picks, so that its time
    // grows with them, the dead items only up to WorkNextDue.MaxDeadItems, where it stops counting them; it reads the
    // earliest due waiting item, and the age is NULL when no waiting item is due. The next report is the earliest due_at
    // of the queue's pending reports, read from the first entry of its range of the index on queue and due_at, a stale
    // report included.
    private static readonly string NextDueSql =
        $"""
        SELECT
            EXISTS (
                SELECT 1 FROM moltaro_work_item
                WHERE queue = @queue AND state = 2 AND lease_until <= UTC_TIMESTAMP(6)
            ) AS lease_ended,
            TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), (
                SELECT due_at
                FROM moltaro_work_item AS item FORCE INDEX (moltaro_work_item_waiting)
                WHERE queue = @queue AND state = 1
                    AND (
                        NOT @scoped
                        OR scope IS NULL
                        OR NOT EXISTS (
                            SELECT /*+ NO_SEMIJOIN() */ 1
                            FROM moltaro_work_scope AS hold
                            WHERE hold.queue = @queue AND hold.scope = item.scope))
                ORDER BY due_at
                LIMIT 1
            )) AS until_claimable,
            TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), (
                SELECT finished_at
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 3
                ORDER BY finished_at
                LIMIT 1
            ) + INTERVAL @finished_retention MICROSECOND) AS until_finished_expired,
            TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), (
                SELECT finished_at
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 4
                ORDER BY finished_at
                LIMIT 1
            ) + INTERVAL @dead_retention MICROSECOND) AS until_dead_expired,
            (SELECT COUNT(*) FROM moltaro_work_item WHERE queue = @queue AND state = 1) AS depth,
            (
                SELECT TIMESTAMPDIFF(MICROSECOND, due_at, UTC_TIMESTAMP(6))
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 1 AND due_at <= UTC_TIMESTAMP(6)
                ORDER BY due_at
                LIMIT 1
            ) AS oldest_due_age,
            TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), (
                SELECT due_at
                FROM moltaro_work_report
                WHERE queue = @queue
                ORDER BY due_at
                LIMIT 1
            )) AS until_report,
            (
                SELECT COUNT(*)
                FROM (
                    SELECT 1
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 4
                    LIMIT {WorkNextDue.MaxDeadItems}
                ) AS dead
            ) AS dead_items
        """;

    // The schema's version, the highest of its rows, and the lowest, with the settings of binary logging of the session in
    // the same statement.
    private const string ReadVersionSql =
        "SELECT MAX(version), MIN(version), @@log_bin, @@binlog_format FROM moltaro_work_schema";

    // Deletes the rows of the versions before @version: a row 1 that a run of the script of version 1 inserted after the
    // version write of version 2.
    private const string DeleteEarlierVersionsSql = "DELETE FROM moltaro_work_schema WHERE version < @version";

    // The enqueue, in one command in the caller's transaction, at its isolation, as EnqueueKeyedSql says for an item with
    // a key: one round trip, which locks the rows of its key and the item's row and no other record. A database error
    // that ends the command reaches the caller as MySqlConnector raises it, and neither the command nor the transaction
    // is retried. It keeps the cancellation rule as OnConnectionAsync does.
    private static async Task<WorkEnqueueResult> EnqueueInTransactionAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        WorkShapeEnum shape,
        bool keyed,
        MySqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        bool coalescing = shape == WorkShapeEnum.Coalescing;
        string sql = keyed ? (coalescing ? EnqueueCoalescingSql : EnqueueKeyedWithPayloadSql) : EnqueueWithoutKeySql;

        await using var enqueue = new MySqlCommand(sql, connection, transaction);
        enqueue.Parameters.AddRange(parameters);

        try
        {
            await using MySqlDataReader reader = await enqueue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            long value = reader.GetInt64(1);

            if (reader.GetInt64(0) == 1)
            {
                return new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, value);
            }

            // The item that the key's row named: ten times its id plus the state it had before the enqueue. A dead
            // coalescing item was revived, and so added.
            bool revived = coalescing && value % 10 == 4;

            return new WorkEnqueueResult(EnqueueStatus(shape, revived), value / 10) { UntilDue = DurationOf(reader, 2) };
        }
        catch (MySqlException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(exception, cancellationToken);
        }
    }

    // The batch enqueue, in one command in the caller's transaction, at its isolation, as EnqueueBatchSql says. A
    // database error that ends the command reaches the caller as MySqlConnector raises it, and neither the command nor
    // the transaction is retried. Each row names its request by its position, so the results never depend on the order
    // in which the rows come back. It keeps the cancellation rule as OnConnectionAsync does.
    private static async Task<IReadOnlyList<WorkEnqueueResult>> EnqueueBatchAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        await using var enqueue = new MySqlCommand(EnqueueBatchSql(requests.Count), connection, transaction);
        enqueue.Parameters.Add(new MySqlParameter("@requests", MySqlDbType.JSON) { Value = RequestsJson(requests) });

        try
        {
            await using MySqlDataReader reader = await enqueue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var results = new WorkEnqueueResult[requests.Count];

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // FOR ORDINALITY counts from 1.
                int position = (int)reader.GetInt64(0) - 1;
                WorkEnqueueStatusEnum status = EnqueueStatus(requests[position].Queue.Shape, reader.GetInt64(2) == 1);

                results[position] = new WorkEnqueueResult(status, reader.GetInt64(1)) { UntilDue = DurationOf(reader, 3) };
            }

            return results;
        }
        catch (MySqlException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(exception, cancellationToken);
        }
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

    // A fenced write that ends a hold, in one command of a transaction of the store's own: true when it changed the item
    // held with the claim's fence, false when there is none and nothing was written.
    //
    // One lock order holds for every operation that locks the row of an item's key and the item's row: the key's row
    // first, but a requeue locks the dead item's row first, as RequeueSql says. Which of the other rows comes next
    // differs, as a delete locks the item's row before the row that names it, and does not matter once the key's row is
    // held. A fenced write locks the key's row, the row that names the item and the item's row, in that order, then
    // deletes the scope row; a write that locked the item's row first and then deleted the key's rows, as a completion,
    // a finish and a give-up of a log or run item do, would deadlock with an enqueue of the key. An item without a key
    // has no rows of a key, and is locked through the primary key. The locking read judges the rows by their latest
    // committed version: the fence and the mark are those that a waiting enqueue left, and an item that is not held with
    // the claim's fence is left unrecorded, so the write and the deletes of the key's rows and the scope row change
    // nothing.
    //
    // The write runs in the given transaction, which it leaves uncommitted, or in a transaction of the store's own. A
    // given transaction is checked by the call, outside an async body, as EnqueueAsync checks its own: MySqlConnector
    // sets the connection of a transaction that its API ended, by a commit, a rollback or a dispose, to null, so the
    // call refuses such a transaction, sending nothing. MySqlConnector does not see a transaction end by a statement of
    // the session, by an implicit commit or by a deadlock, and would run the command in autocommit, where each of its
    // statements commits alone and a holder whose lease is reclaimed between them writes through what the lock
    // recorded. So the command in a given transaction starts with a savepoint and its release: in autocommit the
    // savepoint ends with its statement, the release fails with error 1305, and MySQL stops the command before its
    // lock.
    private Task<bool> WriteHeldAsync(
        DbTransaction? transaction,
        string write,
        WorkClaim claim,
        MySqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        MySqlTransaction? given = null;

        if (transaction is not null)
        {
            if (transaction is not MySqlTransaction mySqlTransaction || transaction.Connection is not MySqlConnection)
            {
                throw new ArgumentException(
                    "The transaction's connection is not one of MySqlConnector, or the transaction has ended: "
                        + "the MySQL store writes only on MySQL, in an open transaction.",
                    nameof(transaction));
            }

            given = mySqlTransaction;
        }

        string sql = EndingHold(claim.Item.Key is null ? LockHeldSql : LockHeldThroughKeySql, write);

        if (given is not null)
        {
            sql = InTransactionGuardSql + sql;
        }

        if (given is null)
        {
            return OnConnectionAsync(WriteAsync, cancellationToken);
        }

        return WriteGivenAsync();

        async Task<bool> WriteGivenAsync()
        {
            try
            {
                return await WriteAsync(given.Connection!).ConfigureAwait(false);
            }
            catch (MySqlException exception) when (cancellationToken.IsCancellationRequested)
            {
                throw Cancelled(exception, cancellationToken);
            }
        }

        async Task<bool> WriteAsync(MySqlConnection connection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = new MySqlCommand(given is null ? Atomic(sql) : sql, connection, given);
            command.Parameters.Add(QueueParameter(claim.Item.Queue));
            AddFenceParameters(command, claim);
            command.Parameters.AddRange(parameters);

            await using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            bool applied = reader.GetInt64(0) == 1;
            await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

            return applied;
        }
    }

    // Fails, and so stops the command that it heads, when the session is in no transaction, as WriteHeldAsync says.
    private const string InTransactionGuardSql =
        """
        SAVEPOINT moltaro_work_in_transaction;
        RELEASE SAVEPOINT moltaro_work_in_transaction;

        """;

    // Locks the row of the held item's key, the row that names the item and the item's row, each through its primary key,
    // in that order, which STRAIGHT_JOIN keeps, where the item is held with the claim's fence, and records the item with
    // its scope and its mark. A held item always has the rows of its key.
    private const string LockHeldThroughKeySql =
        """
        INSERT INTO moltaro_work_step (id, scope, at)
        SELECT item.id, item.scope, item.again_due_at
        FROM moltaro_work_active_key AS held_key
        STRAIGHT_JOIN moltaro_work_key_item AS held_item ON held_item.queue = held_key.queue AND held_item.item_key = held_key.item_key
        STRAIGHT_JOIN moltaro_work_item AS item ON item.id = held_item.item_id
        WHERE held_key.queue = @queue AND held_key.item_key = @key AND held_item.item_id = @id
            AND item.state = 2 AND item.fence = @fence
        FOR UPDATE;
        """;

    // As LockHeldThroughKeySql for an item without a key, through the primary key.
    private const string LockHeldSql =
        """
        INSERT INTO moltaro_work_step (id, scope, at)
        SELECT id, scope, again_due_at
        FROM moltaro_work_item
        WHERE id = @id AND state = 2 AND fence = @fence
        FOR UPDATE;
        """;

    // Makes a fenced write that ends a hold into one command: the lock of the held item, the write, the delete of the
    // scope row that names the item, which comes after the write locked and changed the item's row, and whether the
    // fence held. Both lock paths select at most one item by id. Check for its presence without counting the table.
    private static string EndingHold(string lockHeld, string write)
    {
        return $"""
            {Step}
            {lockHeld}
            {write}

            DELETE hold
            FROM moltaro_work_step AS step
            STRAIGHT_JOIN moltaro_work_scope AS hold FORCE INDEX (PRIMARY)
                ON hold.queue = @queue AND hold.scope = step.scope AND hold.item_id = step.id;

            SELECT EXISTS (SELECT 1 FROM moltaro_work_step);
            """;
    }

    // A claim and a fenced write change several tables. Keep the locks through the last
    // statement, with the transaction boundaries in the same request as the operation.
    private static string Atomic(string sql)
    {
        return "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; START TRANSACTION; "
            + sql + "\nCOMMIT;";
    }

    private async Task<T> OnConnectionAsync<T>(
        Func<MySqlConnection, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await using var connection = (MySqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await operation(connection).ConfigureAwait(false);
            }
            catch
            {
                // A cancelled batch can stop before COMMIT. Never leave locks on a pooled connection.
                if (connection.State == ConnectionState.Open)
                {
                    await using var rollback = new MySqlCommand("ROLLBACK", connection);
                    await rollback.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
        }
        catch (MySqlException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(exception, cancellationToken);
        }
    }

    // The caller's cancellation, which MySqlConnector reported as its own error, with that error as the inner one.
    private static OperationCanceledException Cancelled(MySqlException exception, CancellationToken cancellationToken)
    {
        return new OperationCanceledException("The operation was cancelled through its token.", exception, cancellationToken);
    }

    // Reads the schema's version and runs the scripts of the steps after it up to SchemaVersion, each as it is, in one
    // command, then reads the version again. Each script creates its tables only where they are missing and writes its
    // version last, so a version proves the tables of its step, and a script completes what a call, a script or a
    // migration tool that failed halfway left, whose CREATE TABLE statements MySQL committed one by one. Two calls at once
    // may both find a step missing: a CREATE TABLE of the later one waits for the earlier one's and then finds the table.
    // The later one's insert of the row 1 fails as a duplicate entry, the row that the other call inserted after every
    // table of version 1, and the call goes on with step 2, whose version write inserts 2 where it is missing and
    // deletes 1. A run of the script of version 1 that inserts its row 1 after another call's write of version 2 leaves
    // a row 1 beside 2: the store reads the highest version, and a call that finds a row of an earlier version beside
    // SchemaVersion deletes it. No advisory lock is needed. It runs outside a transaction, which each CREATE TABLE would
    // commit, and keeps the cancellation rule as OnConnectionAsync does.
    private async Task ApplySchemaWhereMissingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = (MySqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            (int? found, _, _, _) = await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false);

            foreach (int step in MissingSteps(found))
            {
                try
                {
                    await using var apply = new MySqlCommand(GetSchemaScript(step), connection);
                    await apply.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (MySqlException exception) when (exception.Number == DuplicateEntry)
                {
                    // The other call's row of version 1, which the script of version 1 inserts last.
                }
            }

            (int? version, int? lowest, _, _) = await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false);

            if (version == SchemaVersion && lowest < SchemaVersion)
            {
                await using var delete = new MySqlCommand(DeleteEarlierVersionsSql, connection);
                delete.Parameters.Add(new MySqlParameter("@version", MySqlDbType.Int32) { Value = SchemaVersion });
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            CheckSchemaVersion(version);
        }
        catch (MySqlException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(exception, cancellationToken);
        }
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

    // The schema's version, the highest of its rows, and the lowest, with the settings of binary logging of the session,
    // or no version where the version table or its rows are missing. A version proves the tables of its step, which its
    // script creates before it.
    private static async Task<(int? Version, int? Lowest, bool LogBin, string BinlogFormat)> ReadVersionAsync(
        MySqlConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var read = new MySqlCommand("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; " + ReadVersionSql, connection);
            await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

            if (reader.IsDBNull(0))
            {
                return (null, null, false, "");
            }

            return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2) == 1, reader.GetString(3));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.NoSuchTable)
        {
            return (null, null, false, "");
        }
    }

    // Refuses a schema that is missing or of another version than the one this store needs, naming both, and says how
    // to bring a missing or an earlier one up. Version 1, the one earlier version, takes the script of SchemaVersion.
    private static void CheckSchemaVersion(int? found)
    {
        if (found is null)
        {
            throw new InvalidOperationException(
                $"The database has no schema of Moltaro.Work, and the MySQL store needs version {SchemaVersion}: "
                + "apply it with ApplySchemaAsync, or apply the scripts of GetSchemaScript, in the order of their versions, with the "
                + "application's migration tool.");
        }

        if (found is >= 1 and < SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the MySQL store needs version {SchemaVersion}: "
                + $"ApplySchemaAsync brings the database up, or the application's migration tool does with the script of version {SchemaVersion}, "
                + $"which GetSchemaScript({SchemaVersion}) returns.");
        }

        if (found != SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the MySQL store needs version {SchemaVersion}. "
                + "A later version of the schema needs a later version of Moltaro.Work.");
        }
    }

    // A duration of NextDueSql or of a claim, in microseconds: null where there is none, and zero where it is negative,
    // a time that has passed.
    private static TimeSpan? DurationOf(MySqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        long microseconds = reader.GetInt64(ordinal);

        return microseconds <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(microseconds * TimeSpan.TicksPerMicrosecond);
    }

    // The earlier of two durations, either of which may be none.
    private static TimeSpan? Earlier(TimeSpan? first, TimeSpan? second)
    {
        if (first is null || second is null)
        {
            return first ?? second;
        }

        return first < second ? first : second;
    }

    // The queue's name, as the varchar of its column.
    private static MySqlParameter QueueParameter(WorkQueue queue)
    {
        return new MySqlParameter("@queue", MySqlDbType.VarChar) { Value = queue.Name };
    }

    // A duration goes to the database as whole microseconds, truncated, which the statements add with INTERVAL …
    // MICROSECOND, a bigint that holds every duration the core passes, up to 3650 days.
    private static long ToMicroseconds(TimeSpan duration)
    {
        return duration.Ticks / TimeSpan.TicksPerMicrosecond;
    }

    // The outcomes of a batch as the one JSON parameter of WriteOutcomesSql, which reads it with JSON_TABLE: an array per
    // outcome of its claim's id and fence, its kind, its delay in microseconds and its reason, or null where it has none.
    // Utf8JsonWriter escapes every character outside ASCII, so a reason of any character, U+0001 and U+FFFF among them,
    // comes back whole, at most 7 bytes for each of its UTF-16 characters once MySqlConnector escapes the backslash.
    private static string OutcomesJson(IReadOnlyList<WorkOutcome> outcomes)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (WorkOutcome outcome in outcomes)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(outcome.Claim.Item.Id);
                writer.WriteNumberValue(outcome.Claim.Fence);
                writer.WriteNumberValue((int)outcome.Kind);
                writer.WriteNumberValue(ToMicroseconds(outcome.Delay));

                if (outcome.Reason is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(outcome.Reason);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // The requests of a batch enqueue as the one JSON parameter of EnqueueBatchSql, which reads it with JSON_TABLE: an
    // array per request of its queue's name, its key, its scope and its payload, each null where it has none, and its
    // delay in microseconds. Utf8JsonWriter escapes every character outside ASCII, so a text of any character, U+0001
    // and U+FFFF among them, comes back whole, as in OutcomesJson.
    private static string RequestsJson(IReadOnlyList<WorkEnqueueRequest> requests)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (WorkEnqueueRequest request in requests)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(request.Queue.Name);
                writer.WriteStringValue(request.Key);
                writer.WriteStringValue(request.Scope);
                writer.WriteStringValue(request.Payload);
                writer.WriteNumberValue(ToMicroseconds(request.Delay ?? TimeSpan.Zero));
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string ReadSchemaScript(int version)
    {
        using Stream stream = typeof(MySqlWorkStore).Assembly
            .GetManifestResourceStream($"Moltaro.Work.MySql.Schema.version-{version}.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
