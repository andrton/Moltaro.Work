using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Moltaro.Work.SqlServer;

/// <summary>
/// The store of Moltaro.Work on SQL Server: the provider of an application whose database is SQL Server or Azure SQL
/// Database.
/// </summary>
/// <remarks>
/// <para>
/// It works with SQL Server 2019 or later, or with Azure SQL Database. The database needs READ_COMMITTED_SNAPSHOT ON,
/// because without it the reads of the candidates of a claim deadlock with claims; <see cref="CheckDatabaseAsync"/>
/// checks it together with the schema version, before a worker runs. Its claims read with <c>UPDLOCK, READPAST</c>,
/// because under that setting a plain read does not skip locked rows.
/// </para>
/// <para>
/// Its tables are those of the scripts of <see cref="GetSchemaScript"/>, up to version <see cref="SchemaVersion"/>, in
/// the connection's default schema. <see cref="ApplySchemaAsync"/> applies the scripts of the versions that are
/// missing, in one transaction, all or nothing; an application with a migration tool of its own applies the scripts
/// with that tool instead. Either is done before a worker of this version runs. Lock escalation is off for the item
/// table, so that a large claim or delete never locks every queue.
/// </para>
/// <para>
/// Every session that changes the tables, the caller's included, needs the SET options of filtered indexes:
/// ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL and QUOTED_IDENTIFIER ON, and
/// NUMERIC_ROUNDABORT OFF. The defaults of Microsoft.Data.SqlClient meet them at a compatibility level of 90 or higher.
/// The script sets them itself, because <c>sqlcmd</c> leaves QUOTED_IDENTIFIER OFF.
/// </para>
/// <para>
/// The transactions of its own operations run at READ COMMITTED. The caller's transaction of
/// <see cref="EnqueueAsync"/> may run at any isolation. At any isolation an enqueue may fail as a deadlock victim
/// (1205), and under SNAPSHOT with an update conflict (3960), both as a <see cref="SqlException"/>: the caller rolls
/// its transaction back and retries it, as for any write. Inside its batch the enqueue handles the duplicate key that a
/// concurrent insert of its key causes, once that insert committed, as an enqueue into that item; every other error
/// reaches the caller unchanged.
/// </para>
/// <para>
/// Once the token of any of its operations is cancelled, a failure of the driver ends the task cancelled, with the
/// driver's exception as its inner one. Microsoft.Data.SqlClient reports the cancellation of a command it sent as a
/// <see cref="SqlException"/> of error number 0 or 3980, with "Operation cancelled by user." among its errors, and of a
/// command not yet sent as an <see cref="InvalidOperationException"/>: that is the caller's cancellation, not a database
/// error.
/// </para>
/// <para>
/// Every member may be called from any thread at any time. Every member is implemented, for items of every shape, with
/// a scope or without one.
/// </para>
/// </remarks>
public sealed class SqlServerWorkStore : IWorkStore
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
    /// Creates a store over the data source of the application's SQL Server database.
    /// </summary>
    /// <param name="dataSource">
    /// The data source of the database, usually one that <c>SqlClientFactory.Instance.CreateDataSource</c> creates,
    /// whose connections are <see cref="SqlConnection"/> of Microsoft.Data.SqlClient. The store keeps it and opens its
    /// own connections from it; the application owns it and disposes it after the store's last use.
    /// </param>
    /// <remarks>
    /// To see the type of the data source's connections it creates one connection, opens nothing and disposes it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The connections of <paramref name="dataSource"/> are not <see cref="SqlConnection"/> of Microsoft.Data.SqlClient.
    /// </exception>
    public SqlServerWorkStore(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        using (DbConnection connection = dataSource.CreateConnection())
        {
            if (connection is not SqlConnection)
            {
                throw new ArgumentException(
                    "The data source creates connections of another database: the SQL Server store needs connections of Microsoft.Data.SqlClient.",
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
    /// The text of the script, one batch, without <c>GO</c>. The assembly carries it as an embedded resource, made from
    /// the provider's source file of the version, such as <c>Schema/version-1.sql</c>.
    /// </returns>
    /// <remarks>
    /// <see cref="ApplySchemaAsync"/> applies the scripts that a database lacks. An application with a migration tool
    /// of its own applies them with that tool instead, each once and in the order of their versions, before a worker of
    /// this version runs: every script on a database without the schema, and on an earlier version the scripts after
    /// it. The script of version 1 sets the SET options its filtered indexes need.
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
        // The database's setting first, which a store cannot change, then the schema's version.
        (int? version, bool readCommittedSnapshot) = await OnConnectionAsync(
            connection => ReadDatabaseAsync(connection, null, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (!readCommittedSnapshot)
        {
            throw new InvalidOperationException(
                "The database's READ_COMMITTED_SNAPSHOT is OFF, and the SQL Server store needs it ON: without it the reads "
                + "of the candidates of a claim deadlock with claims.");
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
        // transaction open. Microsoft.Data.SqlClient sets the connection of a transaction that has ended to null, so
        // the call refuses such a transaction as well.
        if (transaction is not SqlTransaction sqlTransaction || transaction.Connection is not SqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of Microsoft.Data.SqlClient: the SQL Server store enqueues only on SQL Server.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkEnqueueResult>(cancellationToken);
        }

        // The core passes a key for every coalescing item, and a payload for every log or run item; a scope only in a
        // scoped queue.
        string sql = queue.Shape == WorkShapeEnum.Coalescing ? EnqueueCoalescingSql : EnqueueWithPayloadSql;

        return EnqueueInTransactionAsync(sql, connection, sqlTransaction, queue, key, scope, payload, delay ?? TimeSpan.Zero, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        // Checked by the call, as EnqueueAsync checks it.
        if (transaction is not SqlTransaction sqlTransaction || transaction.Connection is not SqlConnection connection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of Microsoft.Data.SqlClient: the SQL Server store enqueues only on SQL Server.",
                nameof(transaction));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<WorkEnqueueResult>>(cancellationToken);
        }

        return EnqueueBatchAsync(connection, sqlTransaction, requests, cancellationToken);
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
                await using var claim = new SqlCommand(queue.Scoped ? ClaimScopedSql : ClaimSql, connection);
                claim.Parameters.Add(QueueParameter(queue));
                claim.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
                claim.Parameters.AddRange(DurationParameters("lease", lease));

                await using SqlDataReader reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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
                await using var heartbeat = new SqlCommand(Atomic(HeartbeatSql(claims.Count)), connection);

                for (int position = 0; position < claims.Count; position++)
                {
                    heartbeat.Parameters.Add(new SqlParameter($"@id{position}", SqlDbType.BigInt) { Value = claims[position].Item.Id });
                    heartbeat.Parameters.Add(new SqlParameter($"@fence{position}", SqlDbType.BigInt) { Value = claims[position].Fence });
                }

                heartbeat.Parameters.AddRange(DurationParameters("lease", lease));

                await using SqlDataReader reader = await heartbeat.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var renewed = new List<WorkClaim>();
                var refused = new List<WorkClaim>();

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    WorkClaim claim = claims[reader.GetInt32(0)];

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

        var connection = (SqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // A pooled connection keeps the isolation of its last transaction, so the begin names it.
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
        string sql = claim.Item.Queue.Shape switch
        {
            WorkShapeEnum.Coalescing => CompleteCoalescingSql,
            WorkShapeEnum.Log => DeleteLogSql,
            _ => FinishRunSql,
        };

        return WriteHeldAsync(transaction, sql, claim, [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        SqlParameter[] parameters =
        [
            .. DurationParameters("delay", delay),
            new SqlParameter("@reason", SqlDbType.NVarChar, ReasonLength) { Value = reason },
        ];

        return WriteHeldAsync(transaction, RetrySql, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        SqlParameter[] parameters =
        [
            new SqlParameter("@reason", SqlDbType.NVarChar, ReasonLength) { Value = reason },
            new SqlParameter("@coalescing", SqlDbType.Bit) { Value = claim.Item.Queue.Shape == WorkShapeEnum.Coalescing },
        ];

        return WriteHeldAsync(transaction, GiveUpSql, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        return WriteHeldAsync(transaction, ReleaseSql, claim, DurationParameters("delay", delay), cancellationToken);
    }

    private static void AddFenceParameters(SqlCommand write, WorkClaim claim)
    {
        write.Parameters.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = claim.Item.Id });
        write.Parameters.Add(new SqlParameter("@fence", SqlDbType.BigInt) { Value = claim.Fence });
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
                await using var write = new SqlCommand { Connection = connection };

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
                    write.CommandText = WriteOutcomesSql;
                    write.Parameters.Add(new SqlParameter("@outcomes", SqlDbType.Xml) { Value = OutcomesXml(outcomes) });
                    write.Parameters.Add(new SqlParameter("@coalescing", SqlDbType.Bit) { Value = queue.Shape == WorkShapeEnum.Coalescing });
                    write.Parameters.Add(new SqlParameter("@run", SqlDbType.Bit) { Value = queue.Shape == WorkShapeEnum.Run });
                }

                write.Parameters.Add(QueueParameter(queue));
                write.Parameters.Add(new SqlParameter("@scoped", SqlDbType.Bit) { Value = queue.Scoped });

                await using SqlDataReader reader = await write.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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
                        written[reader.GetInt32(0)] = true;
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
        // caller sets the queue's signal. The duplicate key reaches this method only after the dispose of the
        // transaction rolled it back, and is reported as the status it means, never as the database's error: the one
        // unique index that the statement can violate is that of the active keys.
        try
        {
            return await OnConnectionAsync(
                async connection =>
                {
                    await using var transaction = (SqlTransaction)await connection
                        .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                    await using var requeue = new SqlCommand(RequeueSql, connection, transaction);
                    requeue.Parameters.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = itemId });
                    requeue.Parameters.Add(QueueParameter(queue));

                    await using SqlDataReader reader = await requeue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    bool requeued = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                    await reader.CloseAsync().ConfigureAwait(false);
                    await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return requeued ? WorkRequeueStatusEnum.Requeued : WorkRequeueStatusEnum.NotDead;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException exception) when (exception.Number == DuplicateKey)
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
                await using var read = new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; " + NextDueSql, connection);
                read.Parameters.Add(QueueParameter(queue));
                read.Parameters.Add(new SqlParameter("@scoped", SqlDbType.Bit) { Value = queue.Scoped });
                read.Parameters.AddRange(DurationParameters("finished_retention", queue.FinishedRetention));
                read.Parameters.AddRange(DurationParameters("dead_retention", queue.DeadRetention));

                await using SqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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
                await using var delete = new SqlCommand(Atomic(DeleteExpiredSql), connection);
                delete.Parameters.Add(QueueParameter(queue));
                delete.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
                delete.Parameters.AddRange(DurationParameters("finished_retention", queue.FinishedRetention));
                delete.Parameters.AddRange(DurationParameters("dead_retention", queue.DeadRetention));

                await using SqlDataReader reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                int deleted = reader.GetInt32(0);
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
                await using var take = new SqlCommand(TakeReportsSql, connection);
                take.Parameters.Add(QueueParameter(queue));
                take.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
                take.Parameters.AddRange(DurationParameters("lease", lease));

                await using SqlDataReader reader = await take.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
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
                await using var complete = new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ COMMITTED; " + CompleteReportSql, connection);
                complete.Parameters.Add(new SqlParameter("@item_id", SqlDbType.BigInt) { Value = report.Item.Id });
                complete.Parameters.Add(new SqlParameter("@fence", SqlDbType.BigInt) { Value = report.Fence });

                return (int)(await complete.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == 1;
            },
            cancellationToken);
    }

    // The error that the insert of a key raises where a unique index holds that key: of the index of the active keys,
    // the one unique index that an enqueue or a requeue can violate.
    private const int DuplicateKey = 2601;

    // The error of a CREATE of an object that exists: of the tables of another call of ApplySchemaAsync.
    private const int ObjectExists = 2714;

    // The lengths of the columns of a queue name, a key or a scope, and a reason, which the core checks.
    private const int QueueLength = 100;

    private const int KeyLength = 200;

    private const int ReasonLength = 4000;

    // The database's now of a batch: SYSUTCDATETIME(), read once, so that every statement of the batch compares and
    // stores the same instant, and truncated to the microsecond, as every time is stored: a cast of its seven digits to
    // datetime2(6) would round, into the next microsecond at worst. A duration is added to it as whole seconds and the
    // microseconds left over, because DATEADD takes an int, which holds the microseconds of about 35 minutes only.
    private const string Now =
        """
        DECLARE @clock datetime2(7) = SYSUTCDATETIME();
        DECLARE @now datetime2(6) = DATEADD(nanosecond, -(DATEPART(nanosecond, @clock) % 1000), @clock);
        """;

    // The enqueue runs in the caller's transaction, at its isolation, and takes no lock beyond those of its own
    // statements: no key-range lock, which would make the enqueues of other keys wait for the caller's transaction. It
    // updates the active item of the key, as the statement of its shape says, or adds an item where there is none.
    //
    // One lock order holds where an enqueue of a key and a write of the holder of its item can wait for each other: the
    // entry of the key in the unique index of the active keys before the item's row. A write of the holder locks the
    // entry WITH (UPDLOCK) and then the row. The enqueue keeps no lock on the entry of an item that it may wait for: it
    // finds the item through that index with a read WITH (READCOMMITTEDLOCK), which waits for a transaction that
    // changes the entry, among them one whose uncommitted enqueue added it, and keeps no lock once it has read; then it
    // updates the row through the primary key, which waits for a transaction that locks the row and judges its latest
    // committed version, and changes no column of that index. An enqueue that held the entry while it waited for the
    // row would deadlock with a write that holds the row and changes the entry. A delete locks the row and the entry
    // WITH (READPAST) and waits for neither; a requeue locks a dead item's row, for which no transaction that holds an
    // entry waits. The index seek is forced, because a scan would lock and wait for the rows of other keys and queues,
    // and its filter is repeated, so that the index serves the parameter of the key. Under SNAPSHOT an item added after
    // the transaction's snapshot is not the update's to see, so an update that finds no row is made again WITH
    // (READCOMMITTEDLOCK); an item that changed after it fails with an update conflict (3960).
    //
    // Every read of the store that locks items and whose plan may expect more than one row locks rows (ROWLOCK), never
    // a page: the enqueue's read here, the read WITH (UPDLOCK) of a key's entry in LockKeyEntry and in the loop of
    // WriteOutcomesSql, and the delete's read of a dead item's entry. A seek by the primary key, such as a claim's lock
    // of one row, expects one row and needs no hint. SQL Server may lock pages for a read whose plan expects many rows,
    // and a read through the index of the active keys expects every item of the queue when its plan does not know the
    // key, as for all of these but the single enqueue's, and for any of them under PARAMETER_SNIFFING OFF: the
    // optimizer does not take a filtered index as unique. In a large queue such a page lock holds back every
    // transaction that adds or locks another entry on that page, and two transactions that each wait for a page on
    // which the other locked an entry deadlock: concurrent enqueues and writes of distinct keys did.
    //
    // Two transactions that both found no item race to add one: the insert of the second waits for the first one's key
    // in the unique index and, once that committed, fails with a duplicate key, which the batch catches, and the loop
    // finds and updates the item the first one added. The failed insert keeps its lock on that entry until the caller's
    // transaction ends, so the update then locks the row after the entry, as a write of the holder does. The loop adds
    // the item again only if the item it found was ended in between. SET XACT_ABORT OFF, which ends with the batch,
    // keeps the caller's transaction committable after the caught error, whatever the caller's session sets. Any other
    // error is thrown again unchanged, a deadlock (1205) or an update conflict under SNAPSHOT (3960) among them.
    // The batch returns the item's id and whether the enqueue added it.
    private static string Upsert(string update, string insert)
    {
        return $"""
            SET NOCOUNT ON;
            SET XACT_ABORT OFF;
            {Now}
            DECLARE @due datetime2(6) = DATEADD(microsecond, @delay_microseconds, DATEADD(second, @delay_seconds, @now));
            DECLARE @written TABLE (id bigint NOT NULL, added bit NOT NULL, due_at datetime2(6) NULL);
            DECLARE @id bigint;

            {UpsertLoop(update, insert)}

            SELECT id, added, DATEDIFF_BIG(microsecond, SYSUTCDATETIME(), due_at) FROM @written;
            """;
    }

    // The loop of an upsert, as Upsert says, on @queue, @key, @scope, @payload and @due, which records the item's id and
    // whether the enqueue added it in @written, which is empty before. Each pass is one TRY, and its CATCH lets only the
    // insert's duplicate key go round again. Any other error of the pass is thrown again and ends the batch: under
    // XACT_ABORT OFF an error such as a wait beyond the session's LOCK_TIMEOUT (1222), of the read or of an update, would
    // end its statement alone and send the loop round again for as long as the other transaction held the lock. No
    // update of a pass raises a duplicate key, because none changes the queue or the active key, the columns of the one
    // unique index that the insert can violate.
    private static string UpsertLoop(string update, string insert)
    {
        return $"""
            WHILE NOT EXISTS (SELECT 1 FROM @written)
            BEGIN
                BEGIN TRY
                    SET @id = (
                        SELECT id
                        FROM moltaro_work_item WITH (READCOMMITTEDLOCK, ROWLOCK, INDEX (moltaro_work_item_active_key), FORCESEEK)
                        WHERE queue = @queue AND active_key = @key AND active_key IS NOT NULL);

                    IF @id IS NULL
                    BEGIN
                        {insert}
                    END
                    ELSE
                    BEGIN
                        UPDATE moltaro_work_item
                        {update}
                        WHERE id = @id AND queue = @queue AND active_key = @key;

                        IF @@ROWCOUNT = 0
                            UPDATE moltaro_work_item WITH (READCOMMITTEDLOCK)
                            {update}
                            WHERE id = @id AND queue = @queue AND active_key = @key;
                    END;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() <> {DuplicateKey} THROW;
                END CATCH;
            END;
            """;
    }

    // The update of the coalescing item of the key, as docs/storage.md says per state of the item: while the item
    // waits, its due time becomes the earlier of the two, unless it waits for a retry (attempts above zero); while it is
    // held, its mark to run again takes the earlier of the mark and the new due time; while it is dead, it is revived,
    // waiting at the new due time with its attempts at zero and its reason kept, and the enqueue added it. The item
    // keeps the scope of the enqueue that added it. Every expression reads the row as it was before the update.
    private const string CoalesceUpdate =
        """
        SET due_at = CASE
                WHEN state = 4 THEN @due
                WHEN state = 1 AND attempts = 0 AND @due < due_at THEN @due
                ELSE due_at
            END,
            again_due_at = CASE
                WHEN state = 2 AND (again_due_at IS NULL OR @due < again_due_at) THEN @due
                ELSE again_due_at
            END,
            state = CASE WHEN state = 4 THEN 1 ELSE state END,
            attempts = CASE WHEN state = 4 THEN 0 ELSE attempts END,
            finished_at = CASE WHEN state = 4 THEN NULL ELSE finished_at END
        OUTPUT deleted.id, CASE WHEN deleted.state = 4 THEN 1 ELSE 0 END,
            CASE WHEN inserted.state = 1 THEN inserted.due_at END INTO @written
        """;

    // The new waiting item of a coalescing enqueue.
    private const string NewCoalescingItem =
        """
        INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
        OUTPUT inserted.id, 1, inserted.due_at INTO @written
        VALUES (@queue, 1, @key, @key, @scope, @due, @now);
        """;

    // The update of the active log or run item of the key: it sets the item's key to itself, a column outside every
    // index, which changes no value but locks the row until the caller's transaction ends, as a coalescing enqueue does,
    // and reports that item.
    private const string KeepUpdate =
        """
        SET item_key = item_key
        OUTPUT deleted.id, 0, CASE WHEN inserted.state = 1 THEN inserted.due_at END INTO @written
        """;

    // The new waiting item of a log or run enqueue, with its payload and its scope.
    private const string NewItemWithPayload =
        """
        INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, payload, due_at, enqueued_at)
        OUTPUT inserted.id, 1, inserted.due_at INTO @written
        VALUES (@queue, 1, @key, @key, @scope, @payload, @due, @now);
        """;

    // The enqueue of a coalescing item: one row per key in every state, which the unique index on queue and active_key
    // keeps, changed as CoalesceUpdate says, or added.
    private static readonly string EnqueueCoalescingSql = Upsert(CoalesceUpdate, NewCoalescingItem);

    // The enqueue of a log or run item: the active item of the key is reported, its row locked as KeepUpdate says, or a
    // waiting item is added with its payload and its scope. Only an active key is in the unique index, so an item
    // without a key never conflicts, and one whose key a finished or dead item had is added.
    private static readonly string EnqueueWithPayloadSql = Upsert(KeepUpdate, NewItemWithPayload);

    // A batch enqueue, in one batch of statements in the caller's transaction, at its isolation. The list of
    // RequestsXml carries one element per request: its position, its queue, and its key, scope and payload, each where
    // it has one, as the base64 of its UTF-16, and its delay as SecondsAndMicroseconds splits it.
    //
    // The insert records the requests in @request in the lock order, the order of the queue and the key under the
    // binary collation of the unique index of the active keys, the requests of one key in request order and the
    // requests without a key first in their queue; an INSERT ... SELECT ... ORDER BY gives the identity in the order of
    // its ORDER BY. The requests of one key fold into the write of the first, its lead, as single enqueues in request
    // order would leave the item: the lead decides whether an item is added, with its scope and its payload, and a later
    // request only enqueues into that item. For a coalescing key that is the earliest due time, so the lead writes the
    // earliest due time of its key; for a log or run key a later request changes nothing. A request without a key is its
    // own lead. A coalescing request carries no payload and a log or run request always one, as the core passes them.
    //
    // The loop then enqueues each lead in the lock order, one at a time, as the single enqueue of its shape does,
    // UpsertLoop with the statements of EnqueueCoalescingSql or EnqueueWithPayloadSql, the handling of a duplicate key
    // included; one statement would lock in the order of its plan, which no ORDER BY fixes. So no row is written twice,
    // and the rows that the batch locks are locked in key order. The last statement returns a row per request, by its
    // position: the id of the item that its lead added or found, and whether the request added it, which only a lead
    // does.
    private static readonly string EnqueueBatchSql =
        $"""
        SET NOCOUNT ON;
        SET XACT_ABORT OFF;
        {Now}
        DECLARE @request TABLE (
            lock_order int IDENTITY(1, 1) PRIMARY KEY,
            position int NOT NULL UNIQUE,
            lead_position int NOT NULL,
            queue varchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
            item_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
            scope nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
            payload nvarchar(max) NULL,
            due datetime2(6) NOT NULL,
            id bigint NULL,
            added bit NULL,
            due_at datetime2(6) NULL);

        INSERT INTO @request (position, lead_position, queue, item_key, scope, payload, due)
        SELECT
            position,
            CASE WHEN item_key IS NULL THEN position ELSE MIN(position) OVER (PARTITION BY queue, item_key) END,
            queue,
            item_key,
            scope,
            payload,
            CASE WHEN payload IS NULL THEN MIN(due) OVER (PARTITION BY queue, item_key) ELSE due END
        FROM (
            SELECT
                request.value('@p', 'int') AS position,
                request.value('@q', 'varchar(100)') COLLATE Latin1_General_100_BIN2 AS queue,
                CAST(request.value('xs:base64Binary(@k)', 'varbinary(max)') AS nvarchar(200)) COLLATE Latin1_General_100_BIN2 AS item_key,
                CAST(request.value('xs:base64Binary(@c)', 'varbinary(max)') AS nvarchar(200)) COLLATE Latin1_General_100_BIN2 AS scope,
                CAST(request.value('xs:base64Binary(@l)', 'varbinary(max)') AS nvarchar(max)) AS payload,
                DATEADD(microsecond, request.value('@u', 'int'), DATEADD(second, request.value('@s', 'int'), @now)) AS due
            FROM @requests.nodes('/r') AS list(request)
        ) AS listed
        ORDER BY queue, item_key, position;

        DECLARE @count int = @@ROWCOUNT;
        DECLARE @next int = 1;
        DECLARE @queue varchar(100);
        DECLARE @key nvarchar(200);
        DECLARE @scope nvarchar(200);
        DECLARE @payload nvarchar(max);
        DECLARE @due datetime2(6);
        DECLARE @written TABLE (id bigint NOT NULL, added bit NOT NULL, due_at datetime2(6) NULL);
        DECLARE @id bigint;

        WHILE @next <= @count
        BEGIN
            SELECT @queue = queue, @key = item_key, @scope = scope, @payload = payload, @due = due
            FROM @request
            WHERE lock_order = @next AND position = lead_position;

            IF @@ROWCOUNT = 1
            BEGIN
                DELETE FROM @written;

                IF @payload IS NULL
                BEGIN
                    {UpsertLoop(CoalesceUpdate, NewCoalescingItem)}
                END
                ELSE
                BEGIN
                    {UpsertLoop(KeepUpdate, NewItemWithPayload)}
                END;

                UPDATE request
                SET id = written.id,
                    added = written.added,
                    due_at = written.due_at
                FROM @request AS request
                CROSS JOIN @written AS written
                WHERE request.lock_order = @next;
            END;

            SET @next += 1;
        END;

        SELECT request.position, lead.id, CAST(CASE WHEN request.position = request.lead_position THEN lead.added ELSE 0 END AS bit),
            DATEDIFF_BIG(microsecond, SYSUTCDATETIME(), lead.due_at)
        FROM @request AS request
        JOIN @request AS lead ON lead.position = request.lead_position;
        """;

    // The candidates of a claim, in the order in which it takes them, with the scope of each and its source: 1 for a
    // held item whose lease ended, 2 for a waiting item.
    private const string ClaimCandidates =
        """
        DECLARE @candidate TABLE (
            position int IDENTITY(1, 1) PRIMARY KEY,
            id bigint NOT NULL,
            scope nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
            source tinyint NOT NULL);
        """;

    // A claim reads each source of claimable items in its own order through its filtered index, as a plain read on the
    // statement's snapshot, and locks each row it takes from there through the primary key, WITH (UPDLOCK, READPAST),
    // which skips a row that another transaction locks, and judges the row by its latest committed version. TOP stops
    // at the count and one more: the forced seek makes each lock a nested loop's seek of one row, so that no plan locks
    // a row that the claim does not read, and READPAST on the row itself, not on an index, finds every writer, because
    // every write locks the row. First the held items whose lease ended, by lease_until, so that an item whose holder
    // died is taken by the next claim.
    private const string LeaseEnded =
        """
        INSERT INTO @candidate (id, scope, source)
        SELECT TOP (@count + 1) locked.id, locked.scope, 1
        FROM moltaro_work_item AS ended WITH (INDEX (moltaro_work_item_held))
        CROSS APPLY (
            SELECT item.id, item.scope
            FROM moltaro_work_item AS item WITH (UPDLOCK, READPAST, FORCESEEK)
            WHERE item.id = ended.id AND item.state = 2 AND item.lease_until <= @now
        ) AS locked
        WHERE ended.queue = @queue AND ended.state = 2 AND ended.lease_until <= @now
        ORDER BY ended.lease_until, ended.id;

        DECLARE @ended int = @@ROWCOUNT;
        """;

    // The end of a claim. The rows it locked cannot change before the update, which gives each candidate that passes
    // taken a new fence, counts its attempt and leases it from the database's now, through the primary key. More is
    // claimable when the claim read an item beyond its count and took its count, so a claim that lost a race for a
    // scope reports none. The row it read and did not take stays locked until its transaction ends, a moment later.
    //
    // The last SELECT reads the claims from a derived table of one row, so that a claim that takes nothing returns that
    // row alone and its two values are read once, not once per claim. From @now, as a read of the row versions that
    // waits for no lock, until_due is the time until the earliest waiting item that is not due and passes waiting, read
    // from the first entry of the filtered waiting index after @now, as the look reads it, so that no statistics make
    // it read every entry; a due item that the claim did not take, beyond its count or locked by another transaction,
    // is not counted. report_due says whether the earliest pending report of the queue, one entry of its index on queue
    // and due_at, is due. It reads after the update and after the scope rows of a scoped claim, so that it sees the
    // scopes this claim took. An item that commits between the statements of the batch comes with a wake of its own.
    private static string Claimed(string taken, string waiting)
    {
        return $"""
            DECLARE @claimed TABLE (
                position int PRIMARY KEY,
                id bigint NOT NULL,
                item_key nvarchar(200) NULL,
                scope nvarchar(200) NULL,
                payload nvarchar(max) NULL,
                attempts int NOT NULL,
                fence bigint NOT NULL);

            UPDATE item
            SET state = 2,
                fence = item.fence + 1,
                attempts = item.attempts + 1,
                lease_until = DATEADD(microsecond, @lease_microseconds, DATEADD(second, @lease_seconds, @now)),
                claimed_at = @now
            OUTPUT candidate.position, inserted.id, inserted.item_key, inserted.scope, inserted.payload, inserted.attempts, inserted.fence
            INTO @claimed
            FROM @candidate AS candidate
            JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = candidate.id
            WHERE {taken};

            DECLARE @taken int = @@ROWCOUNT;

            SELECT
                claimed.id, claimed.item_key, claimed.scope, claimed.payload, claimed.attempts, claimed.fence,
                CAST(CASE WHEN @found > @count AND @taken = @count THEN 1 ELSE 0 END AS bit),
                next_due.until_due, next_due.until_report
            FROM (
                SELECT
                    DATEDIFF_BIG(
                        microsecond,
                        @now,
                        (
                            SELECT TOP (1) item.due_at
                            FROM moltaro_work_item AS item WITH (INDEX (moltaro_work_item_waiting))
                            WHERE item.queue = @queue AND item.state = 1 AND item.due_at > @now
                                {waiting}
                            ORDER BY item.due_at
                        )) AS until_due,
                    DATEDIFF_BIG(microsecond, @now, (
                        SELECT TOP (1) report.due_at
                        FROM moltaro_work_report AS report
                        WHERE report.queue = @queue
                        ORDER BY report.due_at
                    )) AS until_report
            ) AS next_due
            LEFT JOIN @claimed AS claimed ON 1 = 1
            ORDER BY claimed.position;
            """;
    }

    // The claim of a queue that is not scoped, in one batch: the held items whose lease ended, then the waiting items
    // that are due, in the order of due_at and id, together one item more than the count.
    private static readonly string ClaimSql =
        Atomic($"""
        SET NOCOUNT ON;
        {Now}
        {ClaimCandidates}
        {LeaseEnded}

        INSERT INTO @candidate (id, scope, source)
        SELECT TOP (@count + 1 - @ended) locked.id, locked.scope, 2
        FROM moltaro_work_item AS due WITH (INDEX (moltaro_work_item_waiting))
        CROSS APPLY (
            SELECT item.id, item.scope
            FROM moltaro_work_item AS item WITH (UPDLOCK, READPAST, FORCESEEK)
            WHERE item.id = due.id AND item.state = 1 AND item.due_at <= @now
        ) AS locked
        WHERE due.queue = @queue AND due.state = 1 AND due.due_at <= @now
        ORDER BY due.due_at, due.id;

        DECLARE @found int = @ended + @@ROWCOUNT;

        {Claimed("candidate.position <= @count", string.Empty)}
        """);

    // The claim of a scoped queue, in one batch, as ClaimSql with the scope rows (rule 10, D9). A held item whose lease
    // ended is claimed again with the row that names it. It walks the due waiting items in the order of due_at and id
    // through the waiting index, as ClaimSql does, and passes over an item whose scope has a row and an item that an
    // earlier waiting item of its scope precedes, which one forced seek of the scoped index finds; an item without a
    // scope is not serialized. So the waiting items of a held scope, and the later ones of a free scope, are left out
    // before it counts: they never fill its count, and the one item more that it reads is one that a larger count would
    // have taken.
    //
    // The walk is a derived table under a TOP, which keeps its filters below the CROSS APPLY that locks: without it SQL
    // Server may lock an item before it filters it, and so lock items that the claim leaves out. The filters judge each
    // item on the statement's snapshot, so a due item that another transaction locks is skipped and keeps the later
    // items of its scope out of this claim until that transaction ends. Each check is a forced seek, so that no
    // plan, one cached for a small queue among them, scans the scope rows or the scoped index once per item. The walk
    // reads each due item it passes over, of a held scope or behind an earlier item of its scope: where many items of
    // one scope fall due before those of other scopes, a claim reads each of them.
    //
    // It inserts the rows of the scopes it takes one after another, in the order of the scope, so that two claims never
    // wait for each other's rows in a cycle; one INSERT … SELECT … ORDER BY would not promise the order of its locks. A
    // row that another transaction inserted after the snapshot waits for that transaction; the primary key ignores a
    // duplicate, so once that transaction committed the insert discards its row with a warning, never a unique
    // violation, and once it rolled back the insert adds it. The claim takes an item of a scope only where its own
    // insert added the scope's row, as @@ROWCOUNT of that one-row insert tells: one when it added the row, none when it
    // discarded it. A row that another transaction committed may name the very item, as when it was written by hand,
    // and so does not tell whose the hold is. A claim that lost such a race took fewer than it asked for and reports no
    // more claimable work.
    private static readonly string ClaimScopedSql =
        Atomic($"""
        SET NOCOUNT ON;
        {Now}
        {ClaimCandidates}
        {LeaseEnded}

        INSERT INTO @candidate (id, scope, source)
        SELECT TOP (@count + 1 - @ended) locked.id, locked.scope, 2
        FROM (
            SELECT TOP (9223372036854775807) due.id, due.due_at
            FROM moltaro_work_item AS due WITH (INDEX (moltaro_work_item_waiting))
            WHERE due.queue = @queue AND due.state = 1 AND due.due_at <= @now
                AND (
                    due.scope IS NULL
                    OR NOT EXISTS (
                        SELECT 1
                        FROM moltaro_work_scope AS hold WITH (FORCESEEK)
                        WHERE hold.queue = @queue AND hold.scope = due.scope)
                    AND NOT EXISTS (
                        SELECT 1
                        FROM moltaro_work_item AS earlier WITH (INDEX (moltaro_work_item_scoped), FORCESEEK)
                        WHERE earlier.queue = @queue AND earlier.state = 1 AND earlier.scope = due.scope
                            AND earlier.due_at <= due.due_at
                            AND (earlier.due_at < due.due_at OR earlier.id < due.id)))
            ORDER BY due.due_at, due.id
        ) AS walk
        CROSS APPLY (
            SELECT item.id, item.scope
            FROM moltaro_work_item AS item WITH (UPDLOCK, READPAST, FORCESEEK)
            WHERE item.id = walk.id AND item.state = 1 AND item.due_at <= @now
        ) AS locked
        ORDER BY walk.due_at, walk.id;

        DECLARE @found int = @ended + @@ROWCOUNT;
        DECLARE @hold TABLE (
            position int IDENTITY(1, 1) PRIMARY KEY,
            id bigint NOT NULL,
            scope nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
            added bit NOT NULL DEFAULT 0);

        INSERT INTO @hold (id, scope)
        SELECT id, scope
        FROM @candidate
        WHERE position <= @count AND source = 2 AND scope IS NOT NULL
        ORDER BY scope;

        DECLARE @holds int = @@ROWCOUNT;
        DECLARE @next int = 1;

        WHILE @next <= @holds
        BEGIN
            INSERT INTO moltaro_work_scope (queue, scope, item_id)
            SELECT @queue, scope, id
            FROM @hold
            WHERE position = @next;

            IF @@ROWCOUNT = 1
                UPDATE @hold SET added = 1 WHERE position = @next;

            SET @next += 1;
        END;

        {Claimed(ScopedTaken, ScopedWaiting)}
        """);

    // The candidates that a scoped claim takes: within its count, a held item whose lease ended, which its scope row
    // names, an item without a scope, and an item whose scope row the claim's own insert added.
    private const string ScopedTaken =
        """
        candidate.position <= @count
            AND (
                candidate.source = 1
                OR candidate.scope IS NULL
                OR EXISTS (SELECT 1 FROM @hold AS hold WHERE hold.id = candidate.id AND hold.added = 1))
        """;

    // The waiting items whose due time a scoped claim counts, with the look's filter of the scopes: an item without a
    // scope, and one whose scope has no row, the rows that this claim inserted included. An item that waits behind an
    // earlier item of its scope is counted, and the read passes each waiting item of a held scope that falls due before
    // the first that passes, each with a forced seek of the scope rows, as in ClaimScopedSql.
    private const string ScopedWaiting =
        """
        AND (
            item.scope IS NULL
            OR NOT EXISTS (
                SELECT 1
                FROM moltaro_work_scope AS hold WITH (FORCESEEK)
                WHERE hold.queue = @queue AND hold.scope = item.scope))
        """;

    // The heartbeat of a batch, in one batch of statements. It locks the rows of the claims it can through the primary
    // key, skipping those another transaction locks, so that it waits for no enqueue of a key and delays no other
    // claim, and judges each locked row by its latest committed version and the claim's fence, claim by claim: two
    // claims of one item, the one whose lease ended and the one that took the item again, are judged each by its own
    // fence. A claim comes back renewed when its row is held with its fence, refused when its row is locked and not
    // held with its fence or is gone, and not at all when another transaction locks its row. The position of a claim in
    // the batch names it, so that the result holds the objects the caller passed. Each claim is a row of parameters, so
    // a batch of each size has a text, and a cached plan, of its own: at most as many as a worker has lanes, a thousand
    // at most, as many as one VALUES takes.
    private static string HeartbeatSql(int count)
    {
        var claims = new StringBuilder();

        for (int position = 0; position < count; position++)
        {
            if (position > 0)
            {
                claims.Append(", ");
            }

            claims.Append(CultureInfo.InvariantCulture, $"({position}, @id{position}, @fence{position})");
        }

        return $"""
            SET NOCOUNT ON;
            {Now}
            DECLARE @claim TABLE (position int PRIMARY KEY, id bigint NOT NULL, fence bigint NOT NULL);
            DECLARE @locked TABLE (position int PRIMARY KEY, state tinyint NOT NULL, fence bigint NOT NULL);

            INSERT INTO @claim (position, id, fence)
            VALUES {claims};

            INSERT INTO @locked (position, state, fence)
            SELECT claim.position, locked.state, locked.fence
            FROM @claim AS claim
            CROSS APPLY (
                SELECT item.state, item.fence
                FROM moltaro_work_item AS item WITH (UPDLOCK, READPAST, FORCESEEK)
                WHERE item.id = claim.id
            ) AS locked;

            UPDATE item
            SET lease_until = DATEADD(microsecond, @lease_microseconds, DATEADD(second, @lease_seconds, @now))
            FROM @claim AS claim
            JOIN @locked AS locked ON locked.position = claim.position
            JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = claim.id
            WHERE locked.state = 2 AND locked.fence = claim.fence;

            SELECT claim.position, CAST(CASE WHEN locked.state = 2 AND locked.fence = claim.fence THEN 1 ELSE 0 END AS bit)
            FROM @claim AS claim
            LEFT JOIN @locked AS locked ON locked.position = claim.position
            WHERE locked.position IS NOT NULL
                OR NOT EXISTS (SELECT 1 FROM moltaro_work_item AS item WHERE item.id = claim.id);
            """;
    }

    // The fenced writes below are one batch each, on the row of the item held with the claim's fence. Each waits for a
    // transaction that locks the row, such as a caller's enqueue of the key, and decides by the row as that transaction
    // left it: under READ_COMMITTED_SNAPSHOT an UPDATE or a DELETE still finds its rows by a scan that locks each and
    // reads its latest committed version, never the statement's snapshot, so the current fence is never refused for the
    // lock, and a mark that a committed enqueue set is the one the write keeps or applies. Each ends the hold of the
    // item's scope in that same batch, as EndingHold makes it.

    // The completion of a held coalescing item. It locks the entry of its key first, and then the row WITH (UPDLOCK),
    // which waits for a transaction that locks it and reads its latest committed version, and decides from the locked
    // row: deleted without a mark, and with one waiting again at the mark's due time with its attempts at zero. A
    // choice by a snapshot would miss a mark committed during the wait and refuse the current holder. Either ends the
    // hold: the scope row that names the item is deleted after the row of the item was locked.
    private static readonly string CompleteCoalescingSql =
        $"""
        SET NOCOUNT ON;
        {HeldTable("@held", ", again_due_at datetime2(6) NULL")}
        {LockKeyEntry}

        INSERT INTO @held (id, queue, scope, again_due_at)
        SELECT id, queue, scope, again_due_at
        FROM moltaro_work_item WITH (UPDLOCK, FORCESEEK)
        WHERE id = @id AND state = 2 AND fence = @fence;

        DELETE item
        FROM @held AS held
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = held.id
        WHERE held.again_due_at IS NULL;

        UPDATE item
        SET state = 1,
            due_at = held.again_due_at,
            again_due_at = NULL,
            lease_until = NULL,
            attempts = 0
        FROM @held AS held
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = held.id
        WHERE held.again_due_at IS NOT NULL;

        {FreeScope("@held")}
        """;

    // A completed log item is deleted.
    private static readonly string DeleteLogSql = EndingHold(
        """
        DELETE FROM moltaro_work_item
        """);

    // A completed run is finished, kept with its attempts, times and last reason, and gives up its key.
    private static readonly string FinishRunSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 3,
            active_key = NULL,
            lease_until = NULL,
            finished_at = @now
        """);

    // A retried item is waiting after the delay, the backoff of its attempt, with its attempts and the reason; a mark
    // to run again stays for the next attempt.
    private static readonly string RetrySql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = DATEADD(microsecond, @delay_microseconds, DATEADD(second, @delay_seconds, @now)),
            lease_until = NULL,
            reason = @reason
        """);

    // A given-up item is dead with the reason; a dead log or run item gives up its key, while a coalescing item keeps
    // its key in every state. A coalescing item with a mark is revived at once instead, as an enqueue of a dead item
    // would revive it: waiting at the mark's due time, with its attempts at zero and the reason kept. A log or
    // run item never has a mark. Every expression reads the row as it was before this update.
    //
    // An item that became dead, one without a mark, gets its pending report in the same batch, due at the batch's now,
    // with the claim's fence, which the update keeps: the update of the stale report of an earlier death, else an
    // insert; a revived item gets none. Both come after the item's row was locked, the lock order of docs/storage.md.
    // The update waits for a take that has locked the stale report, which reads the item as held and deletes the
    // report; the update then finds no row, and the insert, whose plain read sees the take's commit, adds the report.
    // No other transaction adds a report of the item, because a give-up of the item holds its row.
    private static readonly string GiveUpSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = CASE WHEN again_due_at IS NULL THEN 4 ELSE 1 END,
            active_key = CASE WHEN @coalescing = 1 THEN active_key END,
            due_at = COALESCE(again_due_at, due_at),
            again_due_at = NULL,
            lease_until = NULL,
            attempts = CASE WHEN again_due_at IS NULL THEN attempts ELSE 0 END,
            finished_at = CASE WHEN again_due_at IS NULL THEN @now END,
            reason = @reason
        """,
        """
        UPDATE report
        SET fence = @fence,
            due_at = @now
        FROM @written AS written
        JOIN moltaro_work_report AS report WITH (FORCESEEK) ON report.item_id = written.id
        WHERE written.again_due_at IS NULL;

        INSERT INTO moltaro_work_report (item_id, queue, fence, due_at)
        SELECT written.id, written.queue, @fence, @now
        FROM @written AS written
        WHERE written.again_due_at IS NULL
            AND NOT EXISTS (SELECT 1 FROM moltaro_work_report AS report WHERE report.item_id = written.id);
        """);

    // A released item is waiting after the delay, zero for a stop and the handler's for a defer, with the attempt of
    // this claim given back, because the stop or the defer, not the item, ended it; a mark stays, as with a retry, and
    // so does the reason.
    private static readonly string ReleaseSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = DATEADD(microsecond, @delay_microseconds, DATEADD(second, @delay_seconds, @now)),
            lease_until = NULL,
            attempts = attempts - 1
        """);

    // The outcomes of a batch, in one batch of statements. The list of OutcomesXml carries one element per outcome: its
    // position, the claim's id and fence, its kind, 1 complete, 2 retry, 3 give-up or 4 release as WorkOutcomeKindEnum
    // numbers them, its delay and its reason, each read only where the single write of its kind takes it. The claims are
    // of one queue, whose shape @coalescing and @run give.
    //
    // The insert into @outcome records each outcome with its item's scope and active key, read on the statement's
    // snapshot, which waits for no lock: a held item's scope and key do not change while it is held. It records them in
    // the lock order: the items with a key in key order, the order of the unique index of the active keys under the
    // column's binary collation, then those without one in id order. An INSERT ... SELECT ... ORDER BY gives the
    // identity in the order of its ORDER BY. An item that is gone has no row to record, and its outcome is refused.
    //
    // The loop then locks the recorded items one at a time, in that order, as a single write locks its item: the entry
    // of the key in the unique index of the active keys WITH (UPDLOCK, ROWLOCK), as LockKeyEntry does, then the item's
    // row WITH (UPDLOCK), which waits for a transaction that locks it, such as a caller's enqueue of the key, and
    // judges its latest committed version. held marks an item still held with the claim's fence, and again_due_at
    // records the mark that the row has then, so that a mark that an enqueue committed meanwhile is the one kept or
    // applied, and the current holder is never refused for the lock. One statement that locked every row would lock
    // them in the order of its plan, which no ORDER BY fixes; the loop fixes it. Every item is locked before an item, a
    // report or a scope row is written, and the locks are kept until the commit.
    //
    // The writes then touch only the locked rows. The delete removes a completed log item and a completed coalescing
    // item without a mark; the update writes every other held outcome, each column as the single write of its kind
    // sets it, every expression reading the row as it was before the update: a completed run is finished, a completed
    // coalescing item with a mark waits at the mark's due time, a retry and a release wait after their delay, and a
    // give-up is dead, or revives a coalescing item with a mark, as GiveUpSql writes it. Each item that became dead gets
    // its pending report as GiveUpSql gives it one, and the scope rows that name the written items are deleted, as
    // FreeScope deletes them. The last statement returns the position of each outcome written, which names the outcome
    // as in HeartbeatSql.
    private static readonly string WriteOutcomesSql =
        Atomic($"""
        SET NOCOUNT ON;
        {Now}
        DECLARE @outcome TABLE (
            lock_order int IDENTITY(1, 1) PRIMARY KEY,
            position int NOT NULL,
            id bigint NOT NULL,
            fence bigint NOT NULL,
            kind tinyint NOT NULL,
            delay_seconds int NOT NULL,
            delay_microseconds int NOT NULL,
            reason nvarchar(4000) NULL,
            scope nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
            active_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
            again_due_at datetime2(6) NULL,
            held bit NOT NULL DEFAULT 0);

        INSERT INTO @outcome (position, id, fence, kind, delay_seconds, delay_microseconds, reason, scope, active_key)
        SELECT listed.position, listed.id, listed.fence, listed.kind, listed.delay_seconds, listed.delay_microseconds,
            listed.reason, item.scope, item.active_key
        FROM (
            SELECT
                outcome.value('@p', 'int') AS position,
                outcome.value('@i', 'bigint') AS id,
                outcome.value('@f', 'bigint') AS fence,
                outcome.value('@k', 'tinyint') AS kind,
                outcome.value('@s', 'int') AS delay_seconds,
                outcome.value('@u', 'int') AS delay_microseconds,
                CAST(outcome.value('xs:base64Binary(@r)', 'varbinary(max)') AS nvarchar(4000)) AS reason
            FROM @outcomes.nodes('/o') AS list(outcome)
        ) AS listed
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = listed.id
        ORDER BY CASE WHEN item.active_key IS NULL THEN 1 ELSE 0 END, item.active_key, item.id;

        DECLARE @count int = @@ROWCOUNT;
        DECLARE @next int = 1;
        DECLARE @lock_key nvarchar(200);
        DECLARE @entry_id bigint;

        WHILE @next <= @count
        BEGIN
            SELECT @lock_key = active_key FROM @outcome WHERE lock_order = @next;

            SELECT @entry_id = id
            FROM moltaro_work_item WITH (UPDLOCK, ROWLOCK, INDEX (moltaro_work_item_active_key), FORCESEEK)
            WHERE queue = @queue AND active_key = @lock_key AND active_key IS NOT NULL;

            UPDATE outcome
            SET held = 1,
                again_due_at = item.again_due_at
            FROM @outcome AS outcome
            JOIN moltaro_work_item AS item WITH (UPDLOCK, FORCESEEK) ON item.id = outcome.id
            WHERE outcome.lock_order = @next AND item.state = 2 AND item.fence = outcome.fence;

            SET @next += 1;
        END;

        DELETE item
        FROM @outcome AS outcome
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = outcome.id
        WHERE outcome.held = 1
            AND outcome.kind = 1 AND @run = 0 AND (@coalescing = 0 OR outcome.again_due_at IS NULL);

        UPDATE item
        SET state = CASE
                WHEN outcome.kind = 1 AND @run = 1 THEN 3
                WHEN outcome.kind = 3 AND outcome.again_due_at IS NULL THEN 4
                ELSE 1
            END,
            active_key = CASE
                WHEN outcome.kind = 1 AND @run = 1 THEN NULL
                WHEN outcome.kind = 3 AND @coalescing = 0 THEN NULL
                ELSE item.active_key
            END,
            due_at = CASE
                WHEN outcome.kind IN (2, 4)
                    THEN DATEADD(microsecond, outcome.delay_microseconds, DATEADD(second, outcome.delay_seconds, @now))
                ELSE COALESCE(outcome.again_due_at, item.due_at)
            END,
            again_due_at = CASE WHEN outcome.kind IN (1, 3) THEN NULL ELSE item.again_due_at END,
            lease_until = NULL,
            attempts = CASE
                WHEN outcome.kind = 4 THEN item.attempts - 1
                WHEN outcome.kind IN (1, 3) AND outcome.again_due_at IS NOT NULL THEN 0
                ELSE item.attempts
            END,
            finished_at = CASE
                WHEN outcome.kind = 1 AND @run = 1 THEN @now
                WHEN outcome.kind = 3 AND outcome.again_due_at IS NULL THEN @now
                ELSE item.finished_at
            END,
            reason = CASE WHEN outcome.kind IN (2, 3) THEN outcome.reason ELSE item.reason END
        FROM @outcome AS outcome
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = outcome.id
        WHERE outcome.held = 1
            AND NOT (outcome.kind = 1 AND @run = 0 AND (@coalescing = 0 OR outcome.again_due_at IS NULL));

        UPDATE report
        SET fence = outcome.fence,
            due_at = @now
        FROM @outcome AS outcome
        JOIN moltaro_work_report AS report WITH (FORCESEEK) ON report.item_id = outcome.id
        WHERE outcome.held = 1 AND outcome.kind = 3 AND outcome.again_due_at IS NULL;

        INSERT INTO moltaro_work_report (item_id, queue, fence, due_at)
        SELECT outcome.id, @queue, outcome.fence, @now
        FROM @outcome AS outcome
        WHERE outcome.held = 1 AND outcome.kind = 3 AND outcome.again_due_at IS NULL
            AND NOT EXISTS (SELECT 1 FROM moltaro_work_report AS report WHERE report.item_id = outcome.id);

        DELETE hold
        FROM @outcome AS outcome
        JOIN moltaro_work_scope AS hold WITH (FORCESEEK)
            ON hold.queue = @queue AND hold.scope = outcome.scope AND hold.item_id = outcome.id
        WHERE outcome.held = 1;

        SELECT position FROM @outcome WHERE held = 1;
        """ + OutcomeDeadlineSql);

    // Read after the write so a released scope or a mark is visible in the same request.
    private const string OutcomeDeadlineSql =
        """
        SELECT DATEDIFF_BIG(microsecond, @now, (
            SELECT TOP (1) due_at FROM moltaro_work_item AS item
            WHERE queue = @queue AND state = 1
                AND (@scoped = 0 OR scope IS NULL OR NOT EXISTS (
                    SELECT 1 FROM moltaro_work_scope AS hold WHERE hold.queue = @queue AND hold.scope = item.scope))
            ORDER BY due_at
        )),
            CAST(CASE WHEN EXISTS (SELECT 1 FROM moltaro_work_report WHERE queue = @queue AND due_at <= @now) THEN 1 ELSE 0 END AS bit);
        """;

    private static readonly string CompleteCoalescingWithDeadlineSql =
        Atomic(Now + "\n" + CompleteCoalescingSql + OutcomeDeadlineSql);

    private static readonly string DeleteLogWithDeadlineSql =
        Atomic(DeleteLogSql + OutcomeDeadlineSql);

    private static readonly string FinishRunWithDeadlineSql =
        Atomic(FinishRunSql + OutcomeDeadlineSql);

    // A requeued item is waiting at once, with its attempts at zero and its reason kept. A log or run item takes
    // its key back: where an active item of the queue has that key, the unique index on queue and active_key refuses
    // the statement with a duplicate key, also once an enqueue of the key that the statement waited for has committed,
    // and the store reports KeyActive. A coalescing item kept its key while dead, so it never conflicts. The statement
    // locks the dead item's row before it waits for the entry of the key, so that a delete skips the item meanwhile.
    // For a log or run item that entry belongs to another item, or to an uncommitted enqueue, whose transaction does
    // not wait for the dead item's row; a coalescing item keeps its own entry, which the requeue does not change, so it
    // waits for no entry. It returns the requeued item's id.
    private static readonly string RequeueSql =
        $"""
        SET NOCOUNT ON;
        {Now}

        UPDATE moltaro_work_item
        SET state = 1,
            due_at = @now,
            active_key = item_key,
            attempts = 0,
            finished_at = NULL
        OUTPUT inserted.id
        WHERE id = @id AND queue = @queue AND state = 4;
        """;

    // The delete of expired items, in one batch (rule 11). Each state is read in the order of finished_at through the
    // index on queue, state and finished_at, from its own range, under its own retention, at most the count of each, on
    // the statement's snapshot, and each row is locked through the primary key WITH (UPDLOCK, READPAST), as a claim
    // locks its rows: a row that another transaction locks, such as a requeue or an enqueue that revives a dead item,
    // is skipped, so that the delete waits for no transaction and deletes nothing that one may change, and a row that a
    // transaction changed and committed after the snapshot is judged by its state and finished_at as they are then. A
    // dead coalescing item keeps its key, whose entry in the index of the active keys the delete removes; it locks that
    // entry as well, WITH (UPDLOCK, READPAST), and never a page, by the rule over the enqueue (ROWLOCK), and skips the
    // item while another transaction locks the entry, so that it never waits for the entry. The oldest of both states
    // together are deleted, at most the count; the other rows it locked stay locked until its transaction ends, a
    // moment later.
    private static readonly string DeleteExpiredSql =
        $"""
        SET NOCOUNT ON;
        {Now}
        DECLARE @finished_before datetime2(6) = DATEADD(
            microsecond, -@finished_retention_microseconds, DATEADD(second, -@finished_retention_seconds, @now));
        DECLARE @dead_before datetime2(6) = DATEADD(
            microsecond, -@dead_retention_microseconds, DATEADD(second, -@dead_retention_seconds, @now));
        DECLARE @expired TABLE (id bigint PRIMARY KEY, finished_at datetime2(6) NOT NULL);

        INSERT INTO @expired (id, finished_at)
        SELECT TOP (@count) locked.id, locked.finished_at
        FROM moltaro_work_item AS ended WITH (INDEX (moltaro_work_item_ended))
        CROSS APPLY (
            SELECT item.id, item.finished_at
            FROM moltaro_work_item AS item WITH (UPDLOCK, READPAST, FORCESEEK)
            WHERE item.id = ended.id AND item.state = 3 AND item.finished_at <= @finished_before
        ) AS locked
        WHERE ended.queue = @queue AND ended.state = 3 AND ended.finished_at <= @finished_before
        ORDER BY ended.finished_at;

        INSERT INTO @expired (id, finished_at)
        SELECT TOP (@count) locked.id, locked.finished_at
        FROM moltaro_work_item AS ended WITH (INDEX (moltaro_work_item_ended))
        CROSS APPLY (
            SELECT item.id, item.finished_at
            FROM moltaro_work_item AS item WITH (UPDLOCK, READPAST, FORCESEEK)
            WHERE item.id = ended.id AND item.state = 4 AND item.finished_at <= @dead_before
                AND (
                    item.active_key IS NULL
                    OR EXISTS (
                        SELECT 1
                        FROM moltaro_work_item AS keyed WITH (UPDLOCK, READPAST, ROWLOCK, INDEX (moltaro_work_item_active_key), FORCESEEK)
                        WHERE keyed.queue = item.queue AND keyed.active_key = item.active_key AND keyed.active_key IS NOT NULL))
        ) AS locked
        WHERE ended.queue = @queue AND ended.state = 4 AND ended.finished_at <= @dead_before
        ORDER BY ended.finished_at;

        DELETE item
        FROM (SELECT TOP (@count) id FROM @expired ORDER BY finished_at) AS oldest
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = oldest.id;

        SELECT @@ROWCOUNT;
        """;

    // The take of a queue's due reports (rule 13), in one batch, by the lock order of docs/storage.md. The first statement
    // reads the due reports in the order of due_at and item_id through the index on queue and due_at, as a plain read on
    // the statement's snapshot, and locks each through the primary key WITH (UPDLOCK, READPAST), as a claim locks its
    // items: a report that another transaction locks, a give-up that replaces it, another take or a completion, is
    // skipped, and a report that changed and committed after the snapshot is judged by its due_at as it is then. It
    // locks no item. The second statement reads anew, on a snapshot of its own taken after the reports were locked, each
    // locked report's item as the latest commit left it: a report whose item is dead with its fence is live, and its due
    // time moves to the batch's now plus the lease; every other locked report is stale, its item requeued, revived,
    // claimed again or deleted, and is deleted. The live reports come back as their items were last claimed, with the
    // items' reasons. The table keeps SQL Server's lock escalation, unlike the item table: a statement of a take locks at
    // most 1,000 reports, at most three locks each, the row and an old and a new entry of the index on queue and due_at,
    // below the 5,000 locks of one statement at which SQL Server escalates; a give-up and a completion lock one report.
    private static readonly string TakeReportsSql =
        Atomic($"""
        SET NOCOUNT ON;
        {Now}
        DECLARE @locked TABLE (item_id bigint PRIMARY KEY, fence bigint NOT NULL, due_at datetime2(6) NOT NULL);
        DECLARE @live TABLE (
            item_id bigint PRIMARY KEY,
            fence bigint NOT NULL,
            due_at datetime2(6) NOT NULL,
            item_key nvarchar(200) NULL,
            scope nvarchar(200) NULL,
            payload nvarchar(max) NULL,
            attempts int NOT NULL,
            reason nvarchar(4000) NOT NULL);

        INSERT INTO @locked (item_id, fence, due_at)
        SELECT TOP (@count) locked.item_id, locked.fence, locked.due_at
        FROM moltaro_work_report AS due WITH (INDEX (moltaro_work_report_due))
        CROSS APPLY (
            SELECT report.item_id, report.fence, report.due_at
            FROM moltaro_work_report AS report WITH (UPDLOCK, READPAST, FORCESEEK)
            WHERE report.item_id = due.item_id AND report.due_at <= @now
        ) AS locked
        WHERE due.queue = @queue AND due.due_at <= @now
        ORDER BY due.due_at, due.item_id;

        INSERT INTO @live (item_id, fence, due_at, item_key, scope, payload, attempts, reason)
        SELECT locked.item_id, locked.fence, locked.due_at, item.item_key, item.scope, item.payload, item.attempts, item.reason
        FROM @locked AS locked
        JOIN moltaro_work_item AS item WITH (FORCESEEK) ON item.id = locked.item_id
        WHERE item.state = 4 AND item.fence = locked.fence;

        DELETE report
        FROM @locked AS locked
        JOIN moltaro_work_report AS report WITH (FORCESEEK) ON report.item_id = locked.item_id
        WHERE NOT EXISTS (SELECT 1 FROM @live AS live WHERE live.item_id = locked.item_id);

        UPDATE report
        SET due_at = DATEADD(microsecond, @lease_microseconds, DATEADD(second, @lease_seconds, @now))
        FROM @live AS live
        JOIN moltaro_work_report AS report WITH (FORCESEEK) ON report.item_id = live.item_id;

        SELECT item_id, item_key, scope, payload, attempts, reason, fence
        FROM @live
        ORDER BY due_at, item_id;
        """);

    // The completion of a report: the row is deleted while it has the report's fence, in one statement that locks the
    // report alone. It returns the count of rows it deleted.
    private const string CompleteReportSql =
        """
        SET NOCOUNT ON;

        DELETE FROM moltaro_work_report
        WHERE item_id = @item_id AND fence = @fence;

        SELECT @@ROWCOUNT;
        """;

    // The next due times of a queue, in one batch, as durations in microseconds from the database's now; negative once
    // the time has passed, and NULL where there is none. An item is claimable at once while a held item's lease has
    // ended, and otherwise when the earliest waiting item without a scope, or of a scope that has no row, is due: a
    // lease that has not ended is never a due time, and a waiting item of a held scope is claimable only once that
    // hold ended. The earliest waiting item of a free scope is the first of its scope, so the look needs no check
    // of earlier items. It walks the filtered index in the order of due_at from its first entry and stops at the first
    // item that passes, so that no statistics make it read every entry; the check of the scope row is a forced seek, as
    // in ClaimScopedSql, and it reads each waiting item of a held scope that falls due before that item. A queue that
    // is not scoped leaves the scope rows out (@scoped) and takes the first waiting item, one with a scope as well,
    // which a process that declared the queue scoped may have left and which ClaimSql claims. The next expiry is the
    // earlier of the ends of the retentions of the earliest finished item and of the earliest dead one, each by the
    // retention of its state, each read in the order of finished_at from the first entry of its range of the ended
    // index, so that no statistics taken before a backlog make it read the whole range: the look after every batch of a
    // delete pass reads it while the range is largest. For the gauges, the batch counts the queue's waiting items
    // through the waiting index, whose time grows with them, and reads the earliest due one from its first entry; the
    // age is NULL when no waiting item is due. It counts the queue's dead items through their range of the ended index,
    // and stops at WorkNextDue.MaxDeadItems of them, so that its time grows with them only up to that bound. The next
    // report is the earliest due_at of the queue's pending reports, read from the first entry of its range of the index
    // on queue and due_at, a stale report included. Each statement reads its own snapshot, a moment apart.
    private static readonly string NextDueSql =
        $"""
        SET NOCOUNT ON;
        {Now}
        DECLARE @until_claimable bigint;

        IF EXISTS (SELECT 1 FROM moltaro_work_item WHERE queue = @queue AND state = 2 AND lease_until <= @now)
            SET @until_claimable = 0;
        ELSE
            SET @until_claimable = DATEDIFF_BIG(
                microsecond,
                @now,
                (
                    SELECT TOP (1) due_at
                    FROM moltaro_work_item AS item
                    WHERE queue = @queue AND state = 1
                        AND (
                            @scoped = 0
                            OR scope IS NULL
                            OR NOT EXISTS (
                                SELECT 1
                                FROM moltaro_work_scope AS hold WITH (FORCESEEK)
                                WHERE hold.queue = @queue AND hold.scope = item.scope))
                    ORDER BY due_at
                ));

        DECLARE @finished_expiry datetime2(6) = (
            SELECT TOP (1) DATEADD(microsecond, @finished_retention_microseconds, DATEADD(second, @finished_retention_seconds, finished_at))
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 3
            ORDER BY finished_at);
        DECLARE @dead_expiry datetime2(6) = (
            SELECT TOP (1) DATEADD(microsecond, @dead_retention_microseconds, DATEADD(second, @dead_retention_seconds, finished_at))
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 4
            ORDER BY finished_at);

        SELECT
            @until_claimable,
            DATEDIFF_BIG(
                microsecond,
                @now,
                CASE WHEN @dead_expiry < @finished_expiry OR @finished_expiry IS NULL THEN @dead_expiry ELSE @finished_expiry END),
            (SELECT COUNT_BIG(*) FROM moltaro_work_item WHERE queue = @queue AND state = 1),
            (
                SELECT TOP (1) DATEDIFF_BIG(microsecond, due_at, @now)
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 1 AND due_at <= @now
                ORDER BY due_at
            ),
            DATEDIFF_BIG(
                microsecond,
                @now,
                (
                    SELECT TOP (1) due_at
                    FROM moltaro_work_report
                    WHERE queue = @queue
                    ORDER BY due_at
                )),
            (
                SELECT COUNT_BIG(*)
                FROM (
                    SELECT TOP ({WorkNextDue.MaxDeadItems}) 1 AS item
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 4
                ) AS dead
            );
        """;

    // The schema's version, NULL where the schema is missing: no table moltaro_work_schema in the connection's default
    // schema, where the store looks for its tables; and whether the database has READ_COMMITTED_SNAPSHOT ON. The read
    // of the version is compiled only when the table exists.
    private const string ReadDatabaseSql =
        """
        SET NOCOUNT ON;
        DECLARE @version int;

        IF OBJECT_ID(N'moltaro_work_schema', N'U') IS NOT NULL
            SELECT @version = version FROM moltaro_work_schema;

        SELECT @version, is_read_committed_snapshot_on
        FROM sys.databases
        WHERE database_id = DB_ID();
        """;

    // A fenced write of one batch, as EndingHold or CompleteCoalescingSql makes it, in the given transaction, which it
    // leaves uncommitted, or in a transaction of the store's own: true when the batch changed the row of the item held
    // with the claim's fence, false when there is none and nothing was written. A given transaction is checked by the
    // call, outside an async body, as EnqueueAsync checks its own: Microsoft.Data.SqlClient sets the connection of a
    // transaction to null once the server reported its end, by a commit, a rollback or the end of the session, so the
    // call refuses such a transaction, sending nothing, instead of running the batch outside it. That check also sees
    // a COMMIT and a BEGIN TRANSACTION of the handler, after which the batch would run in the server's new transaction.
    // It cannot see a nested BEGIN TRANSACTION, after which SqlTransaction.Commit only lowers @@TRANCOUNT to 1 and the
    // connection's return to the pool rolls everything back, so the batch in a given transaction starts with a guard
    // that stops it unless @@TRANCOUNT is 1. The guard holds for a session in no transaction as well.
    private Task<bool> WriteHeldAsync(
        DbTransaction? transaction,
        string sql,
        WorkClaim claim,
        SqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        SqlTransaction? given = null;

        if (transaction is not null)
        {
            if (transaction is not SqlTransaction sqlTransaction || transaction.Connection is not SqlConnection)
            {
                throw new ArgumentException(
                    "The transaction's connection is not one of Microsoft.Data.SqlClient, or the transaction has ended: "
                        + "the SQL Server store writes only on SQL Server, in an open transaction.",
                    nameof(transaction));
            }

            given = sqlTransaction;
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
            catch (Exception exception) when (IsCancellation(exception, cancellationToken))
            {
                throw Cancelled(exception, cancellationToken);
            }
        }

        async Task<bool> WriteAsync(SqlConnection connection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var write = new SqlCommand(given is null ? Atomic(sql) : sql, connection, given);
            AddFenceParameters(write, claim);
            write.Parameters.AddRange(parameters);

            await using SqlDataReader reader = await write.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            bool applied = reader.GetBoolean(0);
            await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false);

            return applied;
        }
    }

    // Stops the batch that it heads, with error 50000, unless the session is in exactly one transaction, as
    // WriteHeldAsync says. THROW ends the batch, so no statement after it runs.
    private const string InTransactionGuardSql =
        """
        IF @@TRANCOUNT <> 1
            THROW 50000, N'The transaction of the fenced write has ended or is nested: the store writes only in the one transaction that it began.', 1;

        """;

    // A claim and a fenced write change several tables. Keep the locks through the last
    // statement, with the transaction boundaries in the same request as the operation.
    private static string Atomic(string sql)
    {
        return "SET XACT_ABORT ON; SET TRANSACTION ISOLATION LEVEL READ COMMITTED; BEGIN TRANSACTION; "
            + sql + "\nCOMMIT;";
    }

    private async Task<T> OnConnectionAsync<T>(
        Func<SqlConnection, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await using var connection = (SqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await operation(connection).ConfigureAwait(false);
            }
            catch
            {
                // A cancelled batch can stop before COMMIT. Never leave locks on a pooled connection.
                if (connection.State == ConnectionState.Open)
                {
                    await using var rollback = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK", connection);
                    await rollback.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
        {
            throw Cancelled(exception, cancellationToken);
        }
    }

    // Schema steps span several commands and must commit together.
    private async Task<T> InOwnTransactionAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = (SqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqlTransaction)await connection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            T result = await operation(connection, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return result;
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
        {
            throw Cancelled(exception, cancellationToken);
        }
    }

    // Runs the enqueue's batch on the caller's connection, in the caller's transaction, at its isolation, and reports
    // the item's id and status. A database error that ends the batch reaches the caller as Microsoft.Data.SqlClient
    // raises it, and neither the batch nor the transaction is retried; inside the batch only the duplicate key of a
    // concurrent enqueue of its key is handled, as Upsert says. It keeps the cancellation rule as
    // InOwnTransactionAsync does.
    private static async Task<WorkEnqueueResult> EnqueueInTransactionAsync(
        string sql,
        SqlConnection connection,
        SqlTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await using var enqueue = new SqlCommand(sql, connection, transaction);
        enqueue.Parameters.Add(QueueParameter(queue));
        enqueue.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, KeyLength) { Value = (object?)key ?? DBNull.Value });
        enqueue.Parameters.Add(new SqlParameter("@scope", SqlDbType.NVarChar, KeyLength) { Value = (object?)scope ?? DBNull.Value });
        enqueue.Parameters.Add(new SqlParameter("@payload", SqlDbType.NVarChar, -1) { Value = (object?)payload ?? DBNull.Value });
        enqueue.Parameters.AddRange(DurationParameters("delay", delay));

        try
        {
            await using SqlDataReader reader = await enqueue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

            long id = reader.GetInt64(0);
            WorkEnqueueStatusEnum status = EnqueueStatus(queue.Shape, reader.GetBoolean(1));

            return new WorkEnqueueResult(status, id) { UntilDue = DurationOf(reader, 2) };
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
        {
            throw Cancelled(exception, cancellationToken);
        }
    }

    // Runs a batch enqueue, EnqueueBatchSql, on the caller's connection, in the caller's transaction, at its isolation,
    // as EnqueueInTransactionAsync runs a single enqueue: a database error that ends the batch reaches the caller as
    // Microsoft.Data.SqlClient raises it, and neither the batch nor the transaction is retried. Each row names its
    // request by its position, so the results never depend on the order in which the rows come back.
    private static async Task<IReadOnlyList<WorkEnqueueResult>> EnqueueBatchAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        await using var enqueue = new SqlCommand(EnqueueBatchSql, connection, transaction);
        enqueue.Parameters.Add(new SqlParameter("@requests", SqlDbType.Xml) { Value = RequestsXml(requests) });

        try
        {
            await using SqlDataReader reader = await enqueue.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var results = new WorkEnqueueResult[requests.Count];

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                int position = reader.GetInt32(0);
                WorkEnqueueStatusEnum status = EnqueueStatus(requests[position].Queue.Shape, reader.GetBoolean(2));

                results[position] = new WorkEnqueueResult(status, reader.GetInt64(1)) { UntilDue = DurationOf(reader, 3) };
            }

            return results;
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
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

    // Whether exception is the driver's report of the caller's cancellation: once the token is cancelled,
    // Microsoft.Data.SqlClient reports the cancellation of a command it sent as a SqlException, of error number 0 or
    // 3980, and of one not yet sent as an InvalidOperationException. Either is the caller's own cancellation, not a
    // database error.
    private static bool IsCancellation(Exception exception, CancellationToken cancellationToken)
    {
        return cancellationToken.IsCancellationRequested && exception is SqlException or InvalidOperationException;
    }

    // The cancellation of the token, with the driver's exception as its inner one.
    private static OperationCanceledException Cancelled(Exception exception, CancellationToken cancellationToken)
    {
        return new OperationCanceledException("The operation was cancelled through its token.", exception, cancellationToken);
    }

    // Reads the schema's version and applies the steps after it up to SchemaVersion in one transaction, all or nothing:
    // every step where the schema is missing, none where SchemaVersion is in place. Two calls at once may both find a
    // step missing: the CREATE TABLE of the later one waits for the earlier one's transaction and, once that committed,
    // fails as an object that exists. The later call then reads the version again and applies the steps still missing
    // in a new transaction, so a call that loses to a call of 0.1 on an empty database applies step 2. A call loses only
    // to a step that another call committed, so it loses at most once per step; an object that exists after which the
    // version did not move was of something else, and is the database's error. No advisory lock is needed.
    private async Task ApplySchemaWhereMissingAsync(CancellationToken cancellationToken)
    {
        int? version;

        while (true)
        {
            // The version that the attempt found, before its steps.
            int? found = null;

            try
            {
                version = await InOwnTransactionAsync(
                    async (connection, transaction) =>
                    {
                        (found, _) = await ReadDatabaseAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                        int? reached = found;

                        foreach (int step in MissingSteps(found))
                        {
                            await using var apply = new SqlCommand(GetSchemaScript(step), connection, transaction);
                            await apply.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            reached = step;
                        }

                        return reached;
                    },
                    cancellationToken).ConfigureAwait(false);

                break;
            }
            catch (SqlException exception) when (exception.Number == ObjectExists)
            {
                // The other call's steps, once it committed.
                (int? reached, _) = await InOwnTransactionAsync(
                    (connection, transaction) => ReadDatabaseAsync(connection, transaction, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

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

    // The schema's version, or null where the schema is missing, and whether the database has READ_COMMITTED_SNAPSHOT
    // ON, as ReadDatabaseSql reads them.
    private static async Task<(int? Version, bool ReadCommittedSnapshot)> ReadDatabaseAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var read = new SqlCommand(transaction is null ? "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; " + ReadDatabaseSql : ReadDatabaseSql, connection, transaction);
        await using SqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        return (reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.GetBoolean(1));
    }

    // Refuses a schema that is missing or of another version than the one this store needs, naming both, and says how
    // to bring a missing or an earlier one up. Version 1, the one earlier version, takes the script of SchemaVersion.
    private static void CheckSchemaVersion(int? found)
    {
        if (found is null)
        {
            throw new InvalidOperationException(
                $"The database has no schema of Moltaro.Work, and the SQL Server store needs version {SchemaVersion}: "
                + "apply it with ApplySchemaAsync, or apply the scripts of GetSchemaScript, in the order of their versions, with the "
                + "application's migration tool.");
        }

        if (found is >= 1 and < SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the SQL Server store needs version {SchemaVersion}: "
                + $"ApplySchemaAsync brings the database up, or the application's migration tool does with the script of version {SchemaVersion}, "
                + $"which GetSchemaScript({SchemaVersion}) returns.");
        }

        if (found != SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the SQL Server store needs version {SchemaVersion}. "
                + "A later version of the schema needs a later version of Moltaro.Work.");
        }
    }

    // A duration of NextDueSql or of a claim, in microseconds: null where there is none, and zero where it is negative,
    // a time that has passed.
    private static TimeSpan? DurationOf(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        long microseconds = reader.GetInt64(ordinal);

        return microseconds <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(microseconds * TimeSpan.TicksPerMicrosecond);
    }

    // The queue's name, as the varchar of its column, so that a comparison with the column needs no conversion of it.
    private static SqlParameter QueueParameter(WorkQueue queue)
    {
        return new SqlParameter("@queue", SqlDbType.VarChar, QueueLength) { Value = queue.Name };
    }

    // A duration goes to the database as whole seconds and the microseconds left over, truncated, which the statements
    // add one after the other: DATEADD takes an int, which holds the seconds of every duration the core passes, up to
    // 3650 days, but the microseconds of about 35 minutes only.
    private static SqlParameter[] DurationParameters(string name, TimeSpan duration)
    {
        (int seconds, int microseconds) = SecondsAndMicroseconds(duration);

        return
        [
            new SqlParameter($"@{name}_seconds", SqlDbType.Int) { Value = seconds },
            new SqlParameter($"@{name}_microseconds", SqlDbType.Int) { Value = microseconds },
        ];
    }

    // A duration as whole seconds and the microseconds left over, truncated, as DurationParameters and OutcomesXml pass
    // it.
    private static (int Seconds, int Microseconds) SecondsAndMicroseconds(TimeSpan duration)
    {
        return (
            checked((int)(duration.Ticks / TimeSpan.TicksPerSecond)),
            (int)(duration.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond));
    }

    // The outcomes of a batch as the one XML parameter of WriteOutcomesSql, which reads it with nodes(): an element per
    // outcome, with its position, its claim's id and fence, its kind, its delay as SecondsAndMicroseconds splits it, and
    // its reason, where it has one, as the base64 of its UTF-16. XML cannot carry every character that a reason may
    // hold, such as U+0001 or U+FFFF, and its parser turns CR LF into LF, so a reason travels as bytes. One parameter
    // for the whole list, because SQL Server takes at most 2,100 parameters, fewer than five for each of 1,000 outcomes.
    private static string OutcomesXml(IReadOnlyList<WorkOutcome> outcomes)
    {
        var list = new StringBuilder();

        for (int position = 0; position < outcomes.Count; position++)
        {
            WorkOutcome outcome = outcomes[position];
            (int seconds, int microseconds) = SecondsAndMicroseconds(outcome.Delay);

            list.Append(
                CultureInfo.InvariantCulture,
                $"<o p=\"{position}\" i=\"{outcome.Claim.Item.Id}\" f=\"{outcome.Claim.Fence}\" k=\"{(int)outcome.Kind}\" s=\"{seconds}\" u=\"{microseconds}\"");

            if (outcome.Reason is not null)
            {
                list.Append(" r=\"").Append(Convert.ToBase64String(Encoding.Unicode.GetBytes(outcome.Reason))).Append('"');
            }

            list.Append("/>");
        }

        return list.ToString();
    }

    // The requests of a batch enqueue as the one XML parameter of EnqueueBatchSql, which reads it with nodes(): an
    // element per request, with its position, its queue's name, its delay as SecondsAndMicroseconds splits it, and its
    // key, its scope and its payload, each where it has one, as the base64 of its UTF-16, which carries every character
    // that a key, a scope or a payload may hold, as OutcomesXml carries a reason. One parameter for the whole list, as
    // for OutcomesXml.
    private static string RequestsXml(IReadOnlyList<WorkEnqueueRequest> requests)
    {
        var list = new StringBuilder();

        for (int position = 0; position < requests.Count; position++)
        {
            WorkEnqueueRequest request = requests[position];
            (int seconds, int microseconds) = SecondsAndMicroseconds(request.Delay ?? TimeSpan.Zero);

            // A queue's name is of A-Z a-z 0-9 _ -, which XML carries as it is.
            list.Append(
                CultureInfo.InvariantCulture,
                $"<r p=\"{position}\" q=\"{request.Queue.Name}\" s=\"{seconds}\" u=\"{microseconds}\"");
            AppendText(list, "k", request.Key);
            AppendText(list, "c", request.Scope);
            AppendText(list, "l", request.Payload);
            list.Append("/>");
        }

        return list.ToString();
    }

    // Appends the attribute of a text of RequestsXml, the base64 of its UTF-16, where the text is given.
    private static void AppendText(StringBuilder list, string attribute, string? text)
    {
        if (text is not null)
        {
            list.Append(' ').Append(attribute).Append("=\"").Append(Convert.ToBase64String(Encoding.Unicode.GetBytes(text))).Append('"');
        }
    }

    // The table variable of the item whose hold a fenced write ended, with the columns that name its scope row, and
    // those given.
    private static string HeldTable(string name, string columns)
    {
        return $"""
            DECLARE {name} TABLE (
                id bigint NOT NULL,
                queue varchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
                scope nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL{columns});
            """;
    }

    // Deletes the scope row that names the item of the table variable, if any, and returns whether the table variable
    // holds an item: whether the fenced write changed the item's row. An item without a scope has no row, and a write
    // that the fence refused left the table variable empty, so it deletes nothing.
    private static string FreeScope(string name)
    {
        return $"""
            DELETE hold
            FROM {name} AS written
            JOIN moltaro_work_scope AS hold WITH (FORCESEEK)
                ON hold.queue = written.queue AND hold.scope = written.scope AND hold.item_id = written.id;

            SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM {name}) THEN 1 ELSE 0 END AS bit);
            """;
    }

    // Locks the entry of the key of the held item @id in the unique index of the active keys WITH (UPDLOCK), before the
    // batch locks the item's row, as the lock order of the enqueue's comment says. The item's queue and key come from
    // the statement's snapshot, which waits for no lock: a held item's key does not change while it is held. A read of
    // the index alone, which holds the item's id, locks the entry and no row, and never a page, by the rule over the
    // enqueue (ROWLOCK); an item without a key has no entry, and nothing is locked.
    private const string LockKeyEntry =
        """
        DECLARE @entry_queue varchar(100);
        DECLARE @entry_key nvarchar(200);
        DECLARE @entry_id bigint;

        SELECT @entry_queue = queue, @entry_key = active_key
        FROM moltaro_work_item
        WHERE id = @id;

        SELECT @entry_id = id
        FROM moltaro_work_item WITH (UPDLOCK, ROWLOCK, INDEX (moltaro_work_item_active_key), FORCESEEK)
        WHERE queue = @entry_queue AND active_key = @entry_key AND active_key IS NOT NULL;
        """;

    // Makes a fenced write that ends a hold, the head of an UPDATE or a DELETE of the row of the item held with the
    // claim's fence, into the one batch that also ends the hold of the item's scope: OUTPUT INTO carries the item that
    // the write changed, with the mark it had, to the delete of its scope row, which comes after the write locked and
    // changed the item's row. also holds further statements that read @written before that delete: the give-up's
    // report. The batch locks the entry of the item's key first.
    private static string EndingHold(string write, string also = "")
    {
        return $"""
            SET NOCOUNT ON;
            {Now}
            {HeldTable("@written", ", again_due_at datetime2(6) NULL")}
            {LockKeyEntry}

            {write}
            OUTPUT deleted.id, deleted.queue, deleted.scope, deleted.again_due_at INTO @written
            WHERE id = @id AND state = 2 AND fence = @fence;

            {also}
            {FreeScope("@written")}
            """;
    }

    private static string ReadSchemaScript(int version)
    {
        using Stream stream = typeof(SqlServerWorkStore).Assembly
            .GetManifestResourceStream($"Moltaro.Work.SqlServer.Schema.version-{version}.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
