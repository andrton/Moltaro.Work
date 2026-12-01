using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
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
/// Its tables are those of <see cref="SchemaScript"/>, of version <see cref="SchemaVersion"/>, in the connection's
/// database. <see cref="ApplySchemaAsync"/> applies the script where it is missing; an application with a migration
/// tool of its own applies the script with that tool instead. Either is done before a worker runs. MySQL commits every
/// <c>CREATE TABLE</c> at once, so a call of <see cref="ApplySchemaAsync"/> that fails halfway leaves tables behind,
/// and the next call completes them.
/// </para>
/// <para>
/// The transactions of its own operations run at READ COMMITTED, which it sets on each. The caller's transaction of
/// <see cref="EnqueueAsync"/> may run at any isolation, and at every one an enqueue may fail as a deadlock (1213), or
/// after waiting out <c>innodb_lock_wait_timeout</c> (1205) for a row that another transaction holds, both as a
/// <see cref="MySqlException"/>: the caller rolls its transaction back and retries it, as for any write.
/// </para>
/// <para>
/// Its own operations pass ids from one statement to the next through a temporary table of the session, so the
/// database user of its data source needs the right CREATE TEMPORARY TABLES besides its rights on the tables; without
/// it they fail with error 1044.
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
    /// The version of the schema that this store needs and that <see cref="SchemaScript"/> creates. The one row of the
    /// table <c>moltaro_work_schema</c> holds it; a later version comes with a script that changes the tables and that
    /// row.
    /// </summary>
    public const int SchemaVersion = 1;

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
    /// The schema script of version <see cref="SchemaVersion"/>: the text that creates the store's tables in the
    /// connection's database.
    /// </summary>
    /// <remarks>
    /// <see cref="ApplySchemaAsync"/> applies it where it is missing; an application with a migration tool of its own
    /// applies it once with that tool instead, before a worker runs. MySQL commits every <c>CREATE TABLE</c> at once,
    /// also inside a transaction, so a script that fails halfway leaves the tables it created behind. The assembly
    /// carries it as an embedded resource, made from the source file <c>Schema/version-1.sql</c> of the provider.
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
    public async Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        (bool logBin, string binlogFormat, int? version) = await InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                HashSet<string> tables = await ReadTablesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

                if (tables.Count < Tables.Length)
                {
                    return (LogBin: false, BinlogFormat: "", Version: (int?)null);
                }

                await using var read = new MySqlCommand(ReadVersionSql, connection, transaction);
                await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return (LogBin: false, BinlogFormat: "", Version: (int?)null);
                }

                return (LogBin: reader.GetInt64(1) == 1, BinlogFormat: reader.GetString(2), Version: (int?)reader.GetInt32(0));
            },
            commitWithoutToken: false,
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
        MySqlParameter[] Parameters() =>
        [
            QueueParameter(queue),
            new MySqlParameter("@key", MySqlDbType.VarChar) { Value = (object?)key ?? DBNull.Value },
            new MySqlParameter("@scope", MySqlDbType.VarChar) { Value = (object?)scope ?? DBNull.Value },
            new MySqlParameter("@payload", MySqlDbType.LongText) { Value = (object?)payload ?? DBNull.Value },
            new MySqlParameter("@delay", MySqlDbType.Int64) { Value = ToMicroseconds(delay ?? TimeSpan.Zero) },
        ];

        return EnqueueInTransactionAsync(connection, mySqlTransaction, queue.Shape, key is not null, Parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var claim = new MySqlCommand(queue.Scoped ? ClaimScopedSql : ClaimSql, connection, transaction);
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

                // More is claimable when the claim locked an item beyond its count and took its count, so a scoped claim
                // that lost a race for a scope reports none.
                return new WorkClaimResult(claims, found > count && claims.Count == count);
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var heartbeat = new MySqlCommand(HeartbeatSql(claims.Count), connection, transaction);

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

                return new WorkHeartbeatResult(renewed, refused);
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CompleteAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        string write = claim.Item.Queue.Shape switch
        {
            WorkShapeEnum.Coalescing => CompleteCoalescing,
            WorkShapeEnum.Log => DeleteLog,
            _ => FinishRun,
        };

        return WriteHeldAsync(write, claim, [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(WorkClaim claim, TimeSpan delay, string reason, CancellationToken cancellationToken)
    {
        MySqlParameter[] parameters =
        [
            new MySqlParameter("@delay", MySqlDbType.Int64) { Value = ToMicroseconds(delay) },
            new MySqlParameter("@reason", MySqlDbType.Text) { Value = reason },
        ];

        return WriteHeldAsync(Retry, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        MySqlParameter[] parameters =
        [
            new MySqlParameter("@reason", MySqlDbType.Text) { Value = reason },
            new MySqlParameter("@coalescing", MySqlDbType.Bool) { Value = claim.Item.Queue.Shape == WorkShapeEnum.Coalescing },
        ];

        return WriteHeldAsync(GiveUp, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        return WriteHeldAsync(Release, claim, [], cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        // The transaction commits without the token, so that a requeue that committed completes with its status and the
        // caller sets the queue's signal. The duplicate entry reaches this method only after the dispose of the
        // transaction rolled it back, and is reported as the status it means, never as the database's error: the one
        // unique index that the statement can violate is that of the active keys.
        try
        {
            return await InOwnTransactionAsync(
                async (connection, transaction) =>
                {
                    await using var requeue = new MySqlCommand(RequeueSql, connection, transaction);
                    requeue.Parameters.Add(new MySqlParameter("@id", MySqlDbType.Int64) { Value = itemId });
                    requeue.Parameters.Add(QueueParameter(queue));

                    long requeued = (long)(await requeue.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

                    return requeued == 1 ? WorkRequeueStatusEnum.Requeued : WorkRequeueStatusEnum.NotDead;
                },
                commitWithoutToken: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (MySqlException exception) when (exception.Number == DuplicateEntry)
        {
            return WorkRequeueStatusEnum.KeyActive;
        }
    }

    /// <inheritdoc/>
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var read = new MySqlCommand(NextDueSql, connection, transaction);
                read.Parameters.Add(QueueParameter(queue));
                read.Parameters.Add(new MySqlParameter("@scoped", MySqlDbType.Bool) { Value = queue.Scoped });
                read.Parameters.Add(new MySqlParameter("@finished_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.FinishedRetention) });
                read.Parameters.Add(new MySqlParameter("@dead_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.DeadRetention) });

                await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                // A held item whose lease ended is claimable at once; otherwise the earlier of the two due times is next.
                TimeSpan? untilClaimable = reader.GetInt64(0) == 1
                    ? TimeSpan.Zero
                    : Earlier(DurationOf(reader, 1), DurationOf(reader, 2));

                return new WorkNextDue(
                    UntilClaimable: untilClaimable,
                    UntilExpired: Earlier(DurationOf(reader, 3), DurationOf(reader, 4)),
                    Depth: reader.GetInt64(5),
                    OldestDueAge: DurationOf(reader, 6));
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var delete = new MySqlCommand(DeleteExpiredSql, connection, transaction);
                delete.Parameters.Add(QueueParameter(queue));
                delete.Parameters.Add(new MySqlParameter("@count", MySqlDbType.Int32) { Value = count });
                delete.Parameters.Add(new MySqlParameter("@finished_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.FinishedRetention) });
                delete.Parameters.Add(new MySqlParameter("@dead_retention", MySqlDbType.Int64) { Value = ToMicroseconds(queue.DeadRetention) });

                return (int)(long)(await delete.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // The error of an insert, or of an update of a unique index, whose key another row holds: of the index of the
    // active keys, the one unique index that an update of a requeue can violate, or of the version row of another call
    // of ApplySchemaAsync.
    private const int DuplicateEntry = 1062;

    // The error of a CREATE TABLE of a table that exists: of the tables of another call of ApplySchemaAsync.
    private const int TableExists = 1050;

    // The tables of the schema, in the order in which the script creates them.
    private static readonly string[] Tables = ["moltaro_work_schema", "moltaro_work_item", "moltaro_work_scope"];

    // The temporary table of the session through which the statements of one operation of the store pass the items it
    // works on to each other: the claim's candidates, the heartbeat's claims, the item a fenced write holds, the expired
    // items of a delete. A statement may read it once only (1137). MySQL creates it without committing the transaction,
    // and a pooled connection whose application turned ConnectionReset off keeps it, so each command creates it where it
    // is missing and empties it first. position orders its rows, in the order of their insert; flag marks a row as the
    // operation decides it, as each statement says.
    private const string Step =
        """
        CREATE TEMPORARY TABLE IF NOT EXISTS moltaro_work_step (
            position bigint      NOT NULL AUTO_INCREMENT,
            id       bigint      NOT NULL,
            source   tinyint     NULL,
            fence    bigint      NULL,
            at       datetime(6) NULL,
            scope    varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
            flag     tinyint     NULL,
            PRIMARY KEY (position)
        );
        DELETE FROM moltaro_work_step;
        """;

    // The due time of an enqueue: the database's now plus its delay. UTC_TIMESTAMP(6), unlike NOW(), does not follow the
    // session's time zone; it is one instant within a statement.
    private const string Due = "UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND";

    // The changes of an enqueue to the coalescing item of its key, as docs/storage.md says per state: while the item
    // waits, its due time becomes the earlier of the two, unless it waits for a retry (attempts above zero, PQ8); while
    // it is held, its mark to run again takes the earlier of the mark and the new due time (W3); while it is dead, it is
    // revived, waiting at the new due time with its attempts at zero and its reason kept (PQ1). The item keeps the scope
    // of the enqueue that added it (W3). MySQL applies the assignments of one table from left to right, each seeing the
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

    // The first round trip of an enqueue of a key: the id of the item that has the key, by a read at the caller's
    // isolation, which locks nothing at READ COMMITTED and REPEATABLE READ; at SERIALIZABLE MySQL makes it a locking read.
    private const string FindKeySql = "SELECT id FROM moltaro_work_item WHERE queue = @queue AND active_key = @key";

    // The second round trip where the read found the item: a locking read through the primary key, which locks the row
    // and no gap and returns its state as the latest committed version has it, and the update of a coalescing item
    // through the same key. The row no longer has the key where the item ended, or changed its key, after the read; then
    // the locking read returns no row and the update changes none, and the enqueue inserts.
    private const string CoalesceFoundSql =
        $"""
        SELECT state FROM moltaro_work_item WHERE id = @id AND queue = @queue AND active_key = @key FOR UPDATE;
        UPDATE moltaro_work_item
        SET {Coalesce}
        WHERE id = @id AND queue = @queue AND active_key = @key;
        """;

    // As CoalesceFoundSql for a log or run item, whose active key is the enqueue's: the locking read alone, which keeps the
    // active item locked until the caller's transaction ends and writes nothing.
    private const string LockFoundSql =
        "SELECT state FROM moltaro_work_item WHERE id = @id AND queue = @queue AND active_key = @key FOR UPDATE";

    // The insert of an enqueue: a new waiting item of the key, or without one. The insert meets an item of its key only
    // where another transaction added it after the read of the first round trip; it waits for that transaction and, once
    // it committed, ON DUPLICATE KEY UPDATE coalesces into that item and reports it through LAST_INSERT_ID(expr): its id
    // negated where the enqueue did not add it, and as it is where it revived a dead coalescing item. An insert sets
    // LAST_INSERT_ID() to the new id. The assignment of id keeps the id, so that only LAST_INSERT_ID changes.
    private const string InsertCoalescingSql =
        $"""
        INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, due_at, enqueued_at)
        VALUES (@queue, 1, @key, @key, @scope, {Due}, UTC_TIMESTAMP(6))
        ON DUPLICATE KEY UPDATE
            id = id + 0 * LAST_INSERT_ID(CASE WHEN state = 4 THEN id ELSE -id END),
            {Coalesce};
        SELECT CAST(LAST_INSERT_ID() AS SIGNED);
        """;

    // As InsertCoalescingSql for a log or run item: an active item of the key is reported, its row locked and unchanged
    // (W2), and only an active key is in the unique index, so an item without a key never meets one.
    private const string InsertWithPayloadSql =
        $"""
        INSERT INTO moltaro_work_item (queue, state, item_key, active_key, scope, payload, due_at, enqueued_at)
        VALUES (@queue, 1, @key, @key, @scope, @payload, {Due}, UTC_TIMESTAMP(6))
        ON DUPLICATE KEY UPDATE id = id + 0 * LAST_INSERT_ID(-id);
        SELECT CAST(LAST_INSERT_ID() AS SIGNED);
        """;

    // The candidates of an unscoped claim, locked in one statement, skipping locked rows: first the held items whose
    // lease ended, by lease_until, so that an item whose holder died is taken by the next claim (W7), then the waiting
    // items that are due, by due_at and id, each through its index in that order. The outer LIMIT stops the reading, and
    // so the locking, at the count and one more, whichever source they come from; MySQL reads the two parts of a UNION
    // ALL one after the other and inserts the rows in that order. Every candidate is marked locked.
    private const string LockClaimableSql =
        """
        INSERT INTO moltaro_work_step (id, source, flag)
        (
            SELECT id, 1, 1
            FROM moltaro_work_item FORCE INDEX (moltaro_work_item_held)
            WHERE queue = @queue AND state = 2 AND lease_until <= UTC_TIMESTAMP(6)
            ORDER BY lease_until, id
            LIMIT @found
            FOR UPDATE SKIP LOCKED
        )
        UNION ALL
        (
            SELECT id, 2, 1
            FROM moltaro_work_item FORCE INDEX (moltaro_work_item_waiting)
            WHERE queue = @queue AND state = 1 AND due_at <= UTC_TIMESTAMP(6)
            ORDER BY due_at, id
            LIMIT @found
            FOR UPDATE SKIP LOCKED
        )
        LIMIT @found;
        """;

    // Takes the first count of the locked candidates, by their position; the one beyond them stays locked until the
    // claim's transaction ends, a moment later.
    private const string TakeSql = "UPDATE moltaro_work_step SET flag = 2 WHERE flag = 1 ORDER BY position LIMIT @count;";

    // The end of a claim. The rows it locked cannot change before the update, which gives each taken candidate that
    // passes "taken" a new fence, counts its attempt and leases it from the database's now. Then the claims, in the order
    // of their position: a taken candidate that the update left out is still waiting. Then, as a result set of its own,
    // the number of the candidates it locked, from which the store tells whether more is claimable.
    private static string Claimed(string taken)
    {
        return $"""
            UPDATE moltaro_work_item AS item
            JOIN moltaro_work_step AS step ON item.id = step.id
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

            SELECT COUNT(*) FROM moltaro_work_step WHERE flag IS NOT NULL;
            """;
    }

    // The claim of a queue that is not scoped, in one command: its candidates, the count it takes of them, and its end.
    private static readonly string ClaimSql =
        $"""
        {Step}
        {LockClaimableSql}
        {TakeSql}
        {Claimed("step.flag = 2")}
        """;

    // The claim of a scoped queue, in one command, as ClaimSql with the scope rows (rule 10, D9). A held item whose lease
    // ended is claimed again with the row that names it. Of the due waiting items it considers the first of each scope
    // that has no row, by due_at and id, and every item without a scope, which is not serialized; so the waiting items of
    // a held scope, and the repeated ones of a free scope, are left out before it counts: they never fill its count, and
    // the one item more that it locks is one that a larger count would have taken.
    //
    // The choice is made by a consistent read, which locks nothing, from one window over the due items with a scope
    // together with the queue's scope rows, so that no plan reads the scope rows once per item; a due item that another
    // transaction locks keeps the other items of its scope out of this claim until that transaction ends (W7). The
    // candidates are numbered in the order of source, due time and id.
    private const string ChooseScopedSql =
        """
        INSERT INTO moltaro_work_step (id, source, scope)
        SELECT id, source, scope
        FROM (
            SELECT id, 1 AS source, lease_until AS claimable_at, scope
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 2 AND lease_until <= UTC_TIMESTAMP(6)
            UNION ALL
            SELECT id, 2, due_at, scope
            FROM (
                SELECT id, scope, due_at, held, ROW_NUMBER() OVER (PARTITION BY scope ORDER BY held DESC, due_at, id) AS place
                FROM (
                    SELECT id, scope, due_at, 0 AS held
                    FROM moltaro_work_item
                    WHERE queue = @queue AND state = 1 AND due_at <= UTC_TIMESTAMP(6) AND scope IS NOT NULL
                    UNION ALL
                    SELECT item_id, scope, NULL, 1
                    FROM moltaro_work_scope
                    WHERE queue = @queue
                ) AS entry
            ) AS head
            WHERE place = 1 AND held = 0
            UNION ALL
            SELECT id, 2, due_at, scope
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 1 AND due_at <= UTC_TIMESTAMP(6) AND scope IS NULL
        ) AS candidate
        ORDER BY source, claimable_at, id;
        """;

    // Locks the chosen candidates in the order of their position, through the primary key, skipping a row that another
    // transaction locks, and marks each it locked, until it locked the count and one more: LIMIT counts the rows whose
    // locking read found the row, so the update stops reading, and locking, there. Each row is judged by its latest
    // committed version, so a candidate that another claim took after the choice is left. A derived or LATERAL table
    // could record what it locked only in a second temporary table, and an UPDATE of several tables takes no LIMIT.
    private const string LockChosenSql =
        """
        UPDATE moltaro_work_step AS step
        SET step.flag = 1
        WHERE EXISTS (
            SELECT 1
            FROM moltaro_work_item AS item
            WHERE item.id = step.id
                AND CASE step.source
                    WHEN 1 THEN item.state = 2 AND item.lease_until <= UTC_TIMESTAMP(6)
                    ELSE item.state = 1 AND item.due_at <= UTC_TIMESTAMP(6)
                END
            FOR UPDATE SKIP LOCKED)
        ORDER BY step.position
        LIMIT @found;
        """;

    // The scope rows of the taken waiting items with a scope, inserted one after another in the order of the scope, so
    // that two claims never wait for each other's rows in a cycle. A row that another transaction inserted after the
    // choice waits for that transaction; once it committed the duplicate changes nothing, never a unique violation, and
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

    private static readonly string ClaimScopedSql =
        $"""
        {Step}
        {ChooseScopedSql}
        {LockChosenSql}
        {TakeSql}
        {HoldScopesSql}
        {Claimed(ScopedTaken)}
        """;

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

            UPDATE moltaro_work_item AS item
            JOIN moltaro_work_step AS step ON item.id = step.id
            SET item.lease_until = UTC_TIMESTAMP(6) + INTERVAL @lease MICROSECOND
            WHERE step.flag = 2;

            SELECT step.position, CASE WHEN step.flag = 2 THEN 1 ELSE 0 END
            FROM moltaro_work_step AS step
            WHERE step.flag IS NOT NULL
                OR NOT EXISTS (SELECT 1 FROM moltaro_work_item AS item WHERE item.id = step.id);
            """;
    }

    // The fenced writes below each end a hold, in one command that EndingHold makes, on the item that the command locked
    // and recorded in the temporary table where it is held with the claim's fence. A completion of a coalescing item: one
    // without a mark is deleted, one with a mark is waiting again at the mark's due time with its attempts at zero (W3).
    // The choice reads the mark of the locked row, as the recorded again_due_at, so a mark that an enqueue committed
    // while the completion waited for it is applied, and the current holder is never refused for the lock.
    private const string CompleteCoalescing =
        """
        DELETE item
        FROM moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id
        WHERE step.at IS NULL;

        UPDATE moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id
        SET item.state = 1,
            item.due_at = step.at,
            item.again_due_at = NULL,
            item.lease_until = NULL,
            item.attempts = 0
        WHERE step.at IS NOT NULL;
        """;

    // A completed log item is deleted (PQ2).
    private const string DeleteLog =
        """
        DELETE item
        FROM moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id;
        """;

    // A completed run is finished, kept with its attempts, times and last reason, and gives up its key.
    private const string FinishRun =
        """
        UPDATE moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id
        SET item.state = 3,
            item.active_key = NULL,
            item.lease_until = NULL,
            item.finished_at = UTC_TIMESTAMP(6);
        """;

    // A retried item is waiting after the delay, the backoff of its attempt, with its attempts and the reason; a mark to
    // run again stays for the next attempt (W3).
    private const string Retry =
        """
        UPDATE moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id
        SET item.state = 1,
            item.due_at = UTC_TIMESTAMP(6) + INTERVAL @delay MICROSECOND,
            item.lease_until = NULL,
            item.reason = @reason;
        """;

    // A given-up item is dead with the reason; a dead log or run item gives up its key, while a coalescing item keeps its
    // key in every state. A coalescing item with a mark, the recorded again_due_at, is revived at once instead, as an
    // enqueue of a dead item would revive it (PQ1): waiting at the mark's due time, with its attempts at zero and the
    // reason kept. A log or run item never has a mark. MySQL assigns the columns of an update of several tables in no
    // promised order, so every assignment reads the record or its own column as it was.
    private const string GiveUp =
        """
        UPDATE moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id
        SET item.state = CASE WHEN step.at IS NULL THEN 4 ELSE 1 END,
            item.active_key = CASE WHEN @coalescing THEN item.active_key END,
            item.due_at = COALESCE(step.at, item.due_at),
            item.again_due_at = NULL,
            item.lease_until = NULL,
            item.attempts = CASE WHEN step.at IS NULL THEN item.attempts ELSE 0 END,
            item.finished_at = CASE WHEN step.at IS NULL THEN UTC_TIMESTAMP(6) END,
            item.reason = @reason;
        """;

    // A released item is waiting at once, with the attempt of this claim given back, because the stop, not the item,
    // ended it (PQ7); a mark stays, as with a retry.
    private const string Release =
        """
        UPDATE moltaro_work_item AS item
        JOIN moltaro_work_step AS step ON item.id = step.id
        SET item.state = 1,
            item.due_at = UTC_TIMESTAMP(6),
            item.lease_until = NULL,
            item.attempts = item.attempts - 1;
        """;

    // A requeued item is waiting at once, with its attempts at zero and its reason kept (W8). A log or run item takes its
    // key back: where an active item of the queue has that key, the unique index on queue and active_key refuses the
    // statement with a duplicate entry, also once an enqueue of the key that the statement waited for has committed, and
    // the store reports KeyActive. A coalescing item kept its key while dead, so it never conflicts. The update locks the
    // dead item's row before it waits for the entry of the key, so that a delete skips the item meanwhile; the entry
    // belongs to another item or to an uncommitted enqueue, whose transaction does not wait for the dead item's row.
    // Every requeue changes the row's state, so its count of rows is the same whatever UseAffectedRows sets.
    private const string RequeueSql =
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = UTC_TIMESTAMP(6),
            active_key = item_key,
            attempts = 0,
            finished_at = NULL
        WHERE id = @id AND queue = @queue AND state = 4;
        SELECT ROW_COUNT();
        """;

    // The expired items of one state, locked in the order of finished_at through the index on queue, state and
    // finished_at, from the range of that state, under its own retention, at most the count, skipping a row that another
    // transaction locks, such as a requeue or an enqueue that revives a dead item, so that the delete waits for no
    // transaction and deletes nothing that one may change. Each row is judged by its state and finished_at as they are
    // then. The entry of a dead coalescing item's key in the index of the active keys, which the delete removes, is
    // locked as well, skipping the item where another transaction locks it: an enqueue that checked a key for a
    // duplicate keeps a lock on the entry after it, also of another item, until its transaction ends. An item without a
    // key has an entry without one, which MySQL finds only among every such entry of the queue, so it is not locked
    // first: such an entry is locked by another transaction only where it is the first of its queue's entries after the
    // last key of another queue that an enqueue checked.
    private static string Expired(string state, string retention)
    {
        return $"""
            (
                SELECT item.id, item.finished_at
                FROM moltaro_work_item AS item FORCE INDEX (moltaro_work_item_ended)
                WHERE item.queue = @queue AND item.state = {state}
                    AND item.finished_at <= UTC_TIMESTAMP(6) - INTERVAL {retention} MICROSECOND
                    AND (
                        item.active_key IS NULL
                        OR EXISTS (
                            SELECT 1
                            FROM moltaro_work_item AS entry FORCE INDEX (moltaro_work_item_active_key)
                            WHERE entry.queue = item.queue AND entry.active_key = item.active_key
                            FOR UPDATE SKIP LOCKED))
                ORDER BY item.finished_at
                LIMIT @count
                FOR UPDATE SKIP LOCKED
            )
            """;
    }

    // The delete of expired items, in one command (rule 11): the expired items of both states, each up to the count, and
    // the oldest of them together, at most the count, deleted; the other rows it locked stay locked until its
    // transaction ends, a moment later. It returns the number deleted, which a delete counts the same whatever
    // UseAffectedRows sets.
    private static readonly string DeleteExpiredSql =
        $"""
        {Step}
        INSERT INTO moltaro_work_step (id, at)
        {Expired("3", "@finished_retention")}
        UNION ALL
        {Expired("4", "@dead_retention")};

        DELETE item
        FROM moltaro_work_item AS item
        JOIN (SELECT id FROM moltaro_work_step ORDER BY at, position LIMIT @count) AS oldest ON item.id = oldest.id;

        SELECT ROW_COUNT();
        """;

    // The next due times of a queue, in one statement, as durations in microseconds from UTC_TIMESTAMP(6), one instant
    // within the statement; negative once the time has passed, and NULL where there is none. The store takes the earlier
    // of each pair. An item is claimable at once while a held item's lease has ended, and otherwise when the earliest of
    // its waiting items without a scope, and of the first waiting items of the scopes that have no row, is due: a lease
    // that has not ended is never a due time (W7), and a waiting item of a held scope is claimable only once that hold
    // ended (Q2). The first items of the scopes come from one aggregate of the waiting items with a scope together with
    // the scope rows, as in ClaimScopedSql, so that no plan reads the scope rows once per item; its cost grows linearly
    // with the queue's waiting items. A queue that is not scoped leaves that aggregate out (@scoped) and counts every
    // waiting item, one with a scope as well, which a process that declared the queue scoped may have left and which
    // ClaimSql claims. The earliest waiting item, and the earliest finished and dead item, are each read in order from
    // the first entry of its range of an index. For the gauges, the statement counts the queue's waiting items through
    // the waiting index, whose time grows with them, and reads the earliest due one; the age is NULL when no waiting
    // item is due.
    private const string NextDueSql =
        """
        SELECT
            EXISTS (
                SELECT 1 FROM moltaro_work_item
                WHERE queue = @queue AND state = 2 AND lease_until <= UTC_TIMESTAMP(6)
            ) AS lease_ended,
            TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), (
                SELECT due_at
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 1 AND (scope IS NULL OR NOT @scoped)
                ORDER BY due_at
                LIMIT 1
            )) AS until_earliest,
            CASE WHEN @scoped THEN TIMESTAMPDIFF(MICROSECOND, UTC_TIMESTAMP(6), (
                SELECT MIN(first_due_at)
                FROM (
                    SELECT MIN(due_at) AS first_due_at, MAX(held) AS held
                    FROM (
                        SELECT scope, due_at, 0 AS held
                        FROM moltaro_work_item
                        WHERE queue = @queue AND state = 1 AND scope IS NOT NULL
                        UNION ALL
                        SELECT scope, NULL, 1
                        FROM moltaro_work_scope
                        WHERE queue = @queue
                    ) AS entry
                    GROUP BY scope
                ) AS head
                WHERE held = 0
            )) END AS until_free_scope,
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
            ) AS oldest_due_age
        """;

    // The tables of the schema that the connection's database has.
    private static readonly string ReadTablesSql =
        $"""
        SELECT table_name
        FROM information_schema.tables
        WHERE table_schema = DATABASE() AND table_name IN ({string.Join(", ", Tables.Select(table => $"'{table}'"))})
        """;

    // The schema's version, with the settings of binary logging of the session in the same statement.
    private const string ReadVersionSql = "SELECT version, @@log_bin, @@binlog_format FROM moltaro_work_schema";

    // The statements of the schema script, as the store applies them one by one where their table or the version row is
    // missing: its comments, whole lines, left out, and the rest cut at each semicolon.
    private static readonly string[] SchemaStatements = SplitSchemaScript();

    // The enqueue, in the caller's transaction, at its isolation. A key's item is found by a read first, so that an
    // enqueue that coalesces writes through the item's id and locks no gap: an insert that meets the key keeps a
    // gap lock at the end of the item table's primary key at REPEATABLE READ and SERIALIZABLE, for which every enqueue of
    // a new item would wait. It neither catches nor retries a database error (W10); MySqlConnector reports a command
    // that the token cancelled as an OperationCanceledException.
    private static async Task<WorkEnqueueResult> EnqueueInTransactionAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        WorkShapeEnum shape,
        bool keyed,
        Func<MySqlParameter[]> parameters,
        CancellationToken cancellationToken)
    {
        bool coalescing = shape == WorkShapeEnum.Coalescing;

        if (keyed)
        {
            await using var find = new MySqlCommand(FindKeySql, connection, transaction);
            find.Parameters.AddRange(parameters());
            object? found = await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            if (found is long id)
            {
                // The item that the read found, written under the lock of its row; no state where the row no longer has
                // the key, and the enqueue inserts.
                await using var write = new MySqlCommand(coalescing ? CoalesceFoundSql : LockFoundSql, connection, transaction);
                write.Parameters.AddRange(parameters());
                write.Parameters.Add(new MySqlParameter("@id", MySqlDbType.Int64) { Value = id });
                object? state = await write.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

                if (state is not null)
                {
                    return new WorkEnqueueResult(FoundStatus(coalescing, Convert.ToInt32(state, CultureInfo.InvariantCulture)), id);
                }
            }
        }

        await using var insert = new MySqlCommand(coalescing ? InsertCoalescingSql : InsertWithPayloadSql, connection, transaction);
        insert.Parameters.AddRange(parameters());
        long inserted = (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

        if (inserted > 0)
        {
            return new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, inserted);
        }

        return new WorkEnqueueResult(coalescing ? WorkEnqueueStatusEnum.Coalesced : WorkEnqueueStatusEnum.KeyActive, -inserted);
    }

    // The status of an enqueue into the item of its key that its read found, by the state the item had: a dead
    // coalescing item was revived, and so added.
    private static WorkEnqueueStatusEnum FoundStatus(bool coalescing, int state)
    {
        if (!coalescing)
        {
            return WorkEnqueueStatusEnum.KeyActive;
        }

        return state == 4 ? WorkEnqueueStatusEnum.Added : WorkEnqueueStatusEnum.Coalesced;
    }

    // A fenced write that ends a hold, in one command of a transaction of the store's own: true when it changed the item
    // held with the claim's fence, false when there is none and nothing was written.
    //
    // One lock order holds for every operation that locks both the entry of an item's key in the index of the active
    // keys and the item's row: the entry first. The insert of an enqueue that meets the key locks the entry and then the
    // row, and a fenced write locks the entry through that index and the row with it, then deletes the scope row; a
    // write that locked the row first and changed the entry, as a finish, a give-up of a log or run item and a delete
    // do, would deadlock with such an enqueue. The enqueue that found its item locks the row alone, and a delete skips
    // both where another transaction locks either. An item without a key has no entry that an enqueue locks, and is
    // locked through the primary key. The locking read judges the row by its latest committed version: the fence and the
    // mark are those that a waiting enqueue left, and a row that is not held with the claim's fence is left unlocked and
    // unrecorded, so the write and the delete of the scope row change nothing.
    private Task<bool> WriteHeldAsync(
        string write,
        WorkClaim claim,
        MySqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        string sql = EndingHold(claim.Item.Key is null ? LockHeldSql : LockHeldThroughKeySql, write);

        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var command = new MySqlCommand(sql, connection, transaction);
                command.Parameters.Add(QueueParameter(claim.Item.Queue));
                command.Parameters.Add(new MySqlParameter("@key", MySqlDbType.VarChar) { Value = (object?)claim.Item.Key ?? DBNull.Value });
                command.Parameters.Add(new MySqlParameter("@id", MySqlDbType.Int64) { Value = claim.Item.Id });
                command.Parameters.Add(new MySqlParameter("@fence", MySqlDbType.Int64) { Value = claim.Fence });
                command.Parameters.AddRange(parameters);

                return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == 1;
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // Locks the entry of the held item's key and then its row, through the index of the active keys, where the item is
    // held with the claim's fence, and records it with its scope and its mark.
    private const string LockHeldThroughKeySql =
        """
        INSERT INTO moltaro_work_step (id, scope, at)
        SELECT id, scope, again_due_at
        FROM moltaro_work_item FORCE INDEX (moltaro_work_item_active_key)
        WHERE queue = @queue AND active_key = @key AND id = @id AND state = 2 AND fence = @fence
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
    // scope row that names the item, which comes after the write locked and changed the item's row, and the number of
    // items it wrote, 1 or 0. An item without a scope has no row, and a write that the fence refused recorded no item,
    // so it deletes nothing.
    private static string EndingHold(string lockHeld, string write)
    {
        return $"""
            {Step}
            {lockHeld}
            {write}

            DELETE hold
            FROM moltaro_work_scope AS hold
            JOIN moltaro_work_step AS step ON hold.queue = @queue AND hold.scope = step.scope AND hold.item_id = step.id;

            SELECT COUNT(*) FROM moltaro_work_step;
            """;
    }

    // Runs operation on a connection and in a transaction of the store's own, then commits that transaction, without the
    // token when commitWithoutToken, so that an operation whose statement ran completes with its result. Each such
    // transaction runs at READ COMMITTED, which SKIP LOCKED, the consistent reads of the claims and the reads of the
    // latest committed rows rely on; MySqlConnector sets it for the session. A failure of operation propagates, and the
    // dispose of the transaction rolls it back. A token that is already cancelled ends it cancelled before it opens a
    // connection, as IWorkStore promises for every operation; MySqlConnector reports a command that the token cancelled
    // as an OperationCanceledException.
    private async Task<T> InOwnTransactionAsync<T>(
        Func<MySqlConnection, MySqlTransaction, Task<T>> operation,
        bool commitWithoutToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using var connection = (MySqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using MySqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        T result = await operation(connection, transaction).ConfigureAwait(false);

        await transaction.CommitAsync(commitWithoutToken ? CancellationToken.None : cancellationToken).ConfigureAwait(false);

        return result;
    }

    // Applies the statements of the schema script whose table, or whose version row, is missing, so that a call that
    // failed halfway, whose CREATE TABLE statements MySQL committed one by one, is completed. Two calls at once may both
    // find a table missing: the CREATE TABLE of the later one waits for the earlier one's and fails as a table that
    // exists, and the insert of the version row fails as a duplicate entry; each means that the other call applied it,
    // and the call goes on. No advisory lock is needed.
    private async Task ApplySchemaWhereMissingAsync(CancellationToken cancellationToken)
    {
        await using var connection = (MySqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        HashSet<string> tables = await ReadTablesAsync(connection, null, cancellationToken).ConfigureAwait(false);
        int? version = tables.Contains(Tables[0]) ? await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false) : null;

        if (version is not null)
        {
            CheckSchemaVersion(version);
        }

        foreach (string statement in SchemaStatements)
        {
            string? table = Tables.FirstOrDefault(name => statement.StartsWith($"CREATE TABLE {name} ", StringComparison.Ordinal));
            bool missing = table is null ? version is null : !tables.Contains(table);

            if (!missing)
            {
                continue;
            }

            try
            {
                await using var apply = new MySqlCommand(statement, connection);
                await apply.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MySqlException exception) when (exception.Number is TableExists or DuplicateEntry)
            {
                // The other call's table or version row.
            }
        }

        CheckSchemaVersion(await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false));
    }

    // The tables of the schema that the connection's database, its default schema, has.
    private static async Task<HashSet<string>> ReadTablesAsync(
        MySqlConnection connection,
        MySqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var read = new MySqlCommand(ReadTablesSql, connection, transaction);
        await using MySqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var tables = new HashSet<string>(StringComparer.Ordinal);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    // The schema's version, or null where the table holds no row.
    private static async Task<int?> ReadVersionAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        await using var read = new MySqlCommand(ReadVersionSql, connection);
        object? version = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return version is null ? null : Convert.ToInt32(version, CultureInfo.InvariantCulture);
    }

    // Refuses a schema that is missing or of another version than the one this store needs, naming both.
    private static void CheckSchemaVersion(int? found)
    {
        if (found is null)
        {
            throw new InvalidOperationException(
                $"The database has no schema of Moltaro.Work, and the MySQL store needs version {SchemaVersion}: "
                + "apply it with ApplySchemaAsync, or apply SchemaScript with the application's migration tool.");
        }

        if (found != SchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database has version {found} of the schema of Moltaro.Work, and the MySQL store needs version {SchemaVersion}.");
        }
    }

    // A duration of NextDueSql, in microseconds: null where there is none, and zero where it is negative, a time that
    // has passed.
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

    private static string[] SplitSchemaScript()
    {
        IEnumerable<string> lines = SchemaScript
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal));

        return string.Join('\n', lines)
            .Split(';')
            .Select(statement => statement.Trim())
            .Where(statement => statement.Length > 0)
            .ToArray();
    }

    private static string ReadSchemaScript()
    {
        using Stream stream = typeof(MySqlWorkStore).Assembly
            .GetManifestResourceStream("Moltaro.Work.MySql.Schema.version-1.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
