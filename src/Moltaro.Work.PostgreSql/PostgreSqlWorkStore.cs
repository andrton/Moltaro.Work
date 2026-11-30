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
/// Every member may be called from any thread at any time. Every member is implemented, for items of every shape, with
/// a scope or without one.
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

        TimeSpan due = delay ?? TimeSpan.Zero;

        // The core passes a key for every coalescing item, and a payload for every log or run item; a scope only in a
        // scoped queue.
        if (queue.Shape == WorkShapeEnum.Coalescing)
        {
            return EnqueueCoalescingAsync(connection, npgsqlTransaction, queue.Name, key!, scope, due, cancellationToken);
        }

        return EnqueueWithPayloadAsync(connection, npgsqlTransaction, queue.Name, key, scope, payload!, due, cancellationToken);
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

        return ClaimItemsAsync(queue.Scoped ? ClaimScopedSql : ClaimSql, queue, count, lease, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkHeartbeatResult>(cancellationToken);
        }

        return RenewLeasesAsync(claims, lease, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CompleteAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        return claim.Item.Queue.Shape switch
        {
            WorkShapeEnum.Coalescing => CompleteCoalescingAsync(claim, cancellationToken),
            WorkShapeEnum.Log => WriteHeldAsync(DeleteLogSql, claim, [], cancellationToken),
            _ => WriteHeldAsync(FinishRunSql, claim, [], cancellationToken),
        };
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(WorkClaim claim, TimeSpan delay, string reason, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        NpgsqlParameter[] parameters =
        [
            new NpgsqlParameter<long>("delay", ToMicroseconds(delay)),
            new NpgsqlParameter<string>("reason", reason),
        ];

        return WriteHeldAsync(RetrySql, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        NpgsqlParameter[] parameters =
        [
            new NpgsqlParameter<string>("reason", reason),
            new NpgsqlParameter<bool>("coalescing", claim.Item.Queue.Shape == WorkShapeEnum.Coalescing),
        ];

        return WriteHeldAsync(GiveUpSql, claim, parameters, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        return WriteHeldAsync(ReleaseSql, claim, [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkRequeueStatusEnum>(cancellationToken);
        }

        return RequeueDeadAsync(queue, itemId, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkNextDue>(cancellationToken);
        }

        return ReadNextDueAsync(queue, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<int>(cancellationToken);
        }

        return DeleteExpiredItemsAsync(queue, count, cancellationToken);
    }

    // Adds a waiting item of the key, or coalesces into the item of the key while it waits or is held: one row per key
    // in every state, which the unique index on queue and active_key keeps. While the item waits, its due time becomes
    // the earlier of the two, unless it waits for a retry (attempts above zero, PQ8); while it is held, its mark to run
    // again takes the earlier of the mark and the new due time (W3). The item keeps the scope of the enqueue that added
    // it (W3). A dead item is locked, as every conflicting row of ON CONFLICT DO UPDATE is, but not updated, so no row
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
        RETURNING item.id, item.id = (SELECT id FROM candidate) AS added
        """;

    // Revives the dead item of the key, which the upsert locked: a coalescing item that is neither waiting nor held is
    // dead, because it is deleted instead of finished. It is waiting again at now plus the delay, with its attempts at
    // zero, its reason and the scope of the enqueue that added it kept (PQ1, W3).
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
        string? scope,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        long delayMicroseconds = ToMicroseconds(delay);

        await using (var upsert = new NpgsqlCommand(UpsertCoalescingSql, connection, transaction))
        {
            upsert.Parameters.Add(new NpgsqlParameter<string>("queue", queue));
            upsert.Parameters.Add(new NpgsqlParameter<string>("key", key));
            upsert.Parameters.Add(new NpgsqlParameter<string?>("scope", scope));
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

    // Adds a waiting log or run item with its payload and its scope, or reports the active item of its key (W2). Only an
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
        RETURNING item.id, item.id = (SELECT id FROM candidate) AS added
        """;

    // The enqueue of a log or run item, in the caller's transaction, at its isolation, in one statement that catches no
    // database error (W10).
    private static async Task<WorkEnqueueResult> EnqueueWithPayloadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string queue,
        string? key,
        string? scope,
        string payload,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await using var upsert = new NpgsqlCommand(UpsertWithPayloadSql, connection, transaction);
        upsert.Parameters.Add(new NpgsqlParameter<string>("queue", queue));
        upsert.Parameters.Add(new NpgsqlParameter<string?>("key", key));
        upsert.Parameters.Add(new NpgsqlParameter<string?>("scope", scope));
        upsert.Parameters.Add(new NpgsqlParameter<string>("payload", payload));
        upsert.Parameters.Add(new NpgsqlParameter<long>("delay", ToMicroseconds(delay)));

        await using NpgsqlDataReader reader = await upsert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        long id = reader.GetInt64(0);
        WorkEnqueueStatusEnum status = reader.GetBoolean(1) ? WorkEnqueueStatusEnum.Added : WorkEnqueueStatusEnum.KeyActive;

        return new WorkEnqueueResult(status, id);
    }

    // The claim of an unscoped queue, in one statement. Each source of claimable items is read in its own order through
    // its partial index, skipping locked rows: first the held items whose lease ended, so that an item whose holder died
    // is taken by the next claim (W7), then the waiting items that are due, in the order of due_at and id. Together the
    // two read one item more than the count, so that the statement knows whether more is claimable; that item stays
    // locked until the claim's transaction ends, a moment later. The rows it locked cannot change before the UPDATE,
    // which gives each taken item a new fence, counts its attempt and leases it from statement_timestamp(), the
    // database's now.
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
        )
        SELECT id, item_key, scope, payload, attempts, fence, (SELECT count(*) FROM candidate) > @count AS more_claimable
        FROM claimed
        ORDER BY source, claimable_at, id
        """;

    // The claim of a scoped queue, in one statement, as ClaimSql with the scope rows (rule 10, D9). A held item whose
    // lease ended is claimed again with the row that names it. Of the due waiting items it considers the first of each
    // scope that has no row, by due_at and id, and every item without a scope, which is not serialized; so the waiting
    // items of a held scope, and the repeated ones of a free scope, are left out before it counts: they never fill its
    // count, and the one item more that it reads is one that a larger count would have taken.
    //
    // No step costs a scan per row it scans, whatever the statistics say, because statistics taken before a burst make
    // PostgreSQL choose nested loops: head sorts the due items with a scope together with the queue's scope rows once,
    // and keeps the first entry of each scope, which is the scope's row while the scope is held; due is read once; and
    // its rows are locked in the order of due_at and id through the primary key, one at a time, skipping locked rows,
    // until the count is reached. The cost grows linearly with the queue's due items. The choice is made on the
    // statement's snapshot, so a due item that another transaction locks keeps the other items of its scope out of this
    // claim until that transaction ends (W7).
    //
    // The claim inserts the rows of the scopes it takes in the order of the scope, so that two claims never wait for
    // each other's rows in a cycle. A row that another claim inserted after this snapshot conflicts, once that claim
    // committed if it had not: DO NOTHING inserts no row, never a unique violation, and the item of that scope is not
    // taken. Only an item whose row was inserted, or that needs none, is claimed, so a claim that lost such a race took
    // fewer than it asked for and reports no more claimable work.
    private const string ClaimScopedSql =
        """
        WITH lease_ended AS (
            SELECT id, 1 AS source, lease_until AS claimable_at, scope
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 2 AND lease_until <= statement_timestamp()
            ORDER BY lease_until
            LIMIT @count + 1
            FOR UPDATE SKIP LOCKED
        ),
        head AS MATERIALIZED (
            SELECT DISTINCT ON (scope) id, due_at, held
            FROM (
                SELECT id, scope, due_at, false AS held
                FROM moltaro_work_item
                WHERE queue = @queue AND state = 1 AND due_at <= statement_timestamp() AND scope IS NOT NULL
                UNION ALL
                SELECT item_id, scope, NULL, true
                FROM moltaro_work_scope
                WHERE queue = @queue
            ) AS entry
            ORDER BY scope, held DESC, due_at, id
        ),
        due AS MATERIALIZED (
            SELECT id, due_at
            FROM head
            WHERE NOT held
            UNION ALL
            SELECT id, due_at
            FROM moltaro_work_item
            WHERE queue = @queue AND state = 1 AND due_at <= statement_timestamp() AND scope IS NULL
        ),
        waiting AS (
            SELECT locked.id, 2 AS source, locked.due_at AS claimable_at, locked.scope
            FROM (SELECT id FROM due ORDER BY due_at, id) AS next
            CROSS JOIN LATERAL (
                SELECT id, due_at, scope
                FROM moltaro_work_item AS item
                WHERE item.id = next.id AND item.state = 1 AND item.due_at <= statement_timestamp()
                FOR UPDATE SKIP LOCKED
            ) AS locked
            LIMIT @count + 1 - (SELECT count(*) FROM lease_ended)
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
        )
        SELECT
            id, item_key, scope, payload, attempts, fence,
            (SELECT count(*) FROM candidate) > @count AND (SELECT count(*) FROM claimed) = @count AS more_claimable
        FROM claimed
        ORDER BY source, claimable_at, id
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
    // time with its attempts at zero (W3). A choice by the scanned version would miss a mark committed during the wait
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

    // A completed log item is deleted (PQ2).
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
    // run again stays for the next attempt (W3).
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
    // revive it (PQ1): waiting at the mark's due time, with its attempts at zero and the reason kept. A log or run item
    // never has a mark. Every expression reads the row as it was before this update.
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
        """);

    // A released item is waiting at once, with the attempt of this claim given back, because the stop, not the item,
    // ended it (PQ7); a mark stays, as with a retry.
    private static readonly string ReleaseSql = EndingHold(
        """
        UPDATE moltaro_work_item
        SET state = 1,
            due_at = statement_timestamp(),
            lease_until = NULL,
            attempts = attempts - 1
        WHERE id = @id AND state = 2 AND fence = @fence
        """);

    // A requeued item is waiting at once, with its attempts at zero and its reason kept (W8). A log or run item takes its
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

    // The next due times of a queue, in one statement, as durations in microseconds from statement_timestamp(), the
    // database's now; negative once the time has passed, and NULL where there is none. An item is claimable at once
    // while a held item's lease has ended, and otherwise when the earliest of its waiting items without a scope, and of
    // the first waiting items of the scopes that have no row, is due: a lease that has not ended is never a due time
    // (W7), and a waiting item of a held scope is claimable only once that hold ended (Q2). The first items of the
    // scopes come from one sort of the waiting items with a scope together with the scope rows, as in ClaimScopedSql,
    // so that no plan scans the scope rows once per item, whatever the statistics say; its cost grows linearly with the
    // queue's waiting items. A queue that is not scoped leaves that sort out (@scoped) and counts every waiting item, one
    // with a scope as well, which a process that declared the queue scoped may have left and which ClaimSql claims. The
    // earliest waiting item without a scope, or of any scope in a queue that is not scoped, is read in the order of
    // due_at from the partial index, from its first entry that passes, so that no statistics make it read every entry.
    // The next expiry is the earlier of the ends of the retentions of the earliest finished item and of the earliest dead
    // one, each by the retention of its state, each read in the order of finished_at from the first entry of its range of
    // the ended index, as the earliest waiting item is, so that no statistics taken before a backlog make it read the
    // whole range: the look after every batch of a delete pass reads it while the range is largest. For the gauges, the
    // statement counts the queue's waiting items through the waiting index, whose time grows with them, and reads the
    // earliest due one from its first entry; the age is NULL when no waiting item is due.
    private const string NextDueSql =
        """
        SELECT
            CASE
                WHEN EXISTS (
                    SELECT FROM moltaro_work_item
                    WHERE queue = @queue AND state = 2 AND lease_until <= statement_timestamp()
                ) THEN 0
                ELSE ceil(extract(epoch FROM least(
                    (
                        SELECT due_at
                        FROM moltaro_work_item
                        WHERE queue = @queue AND state = 1 AND (scope IS NULL OR NOT @scoped)
                        ORDER BY due_at
                        LIMIT 1
                    ),
                    CASE WHEN @scoped THEN (
                        SELECT min(due_at)
                        FROM (
                            SELECT DISTINCT ON (scope) due_at, held
                            FROM (
                                SELECT scope, due_at, false AS held
                                FROM moltaro_work_item
                                WHERE queue = @queue AND state = 1 AND scope IS NOT NULL
                                UNION ALL
                                SELECT scope, NULL, true
                                FROM moltaro_work_scope
                                WHERE queue = @queue
                            ) AS entry
                            ORDER BY scope, held DESC, due_at
                        ) AS head
                        WHERE NOT held
                    ) END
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
            ) AS oldest_due_age
        """;

    // Claims, in a transaction of the store's own, with ClaimSql or, in a scoped queue, ClaimScopedSql.
    private Task<WorkClaimResult> ClaimItemsAsync(
        string sql,
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var claim = new NpgsqlCommand(sql, connection, transaction);
                claim.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                claim.Parameters.Add(new NpgsqlParameter<int>("count", count));
                claim.Parameters.Add(new NpgsqlParameter<long>("lease", ToMicroseconds(lease)));

                await using NpgsqlDataReader reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var claims = new List<WorkClaim>(count);
                bool moreClaimable = false;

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
                    moreClaimable = reader.GetBoolean(6);
                }

                return new WorkClaimResult(claims, moreClaimable);
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // Renews leases, in a transaction of the store's own, as HeartbeatSql says.
    private Task<WorkHeartbeatResult> RenewLeasesAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                long[] ids = claims.Select(claim => claim.Item.Id).ToArray();
                long[] fences = claims.Select(claim => claim.Fence).ToArray();

                await using var heartbeat = new NpgsqlCommand(HeartbeatSql, connection, transaction);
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

                return new WorkHeartbeatResult(renewed, refused);
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // Completes a coalescing item, in a transaction of the store's own, as CompleteCoalescingSql says.
    private Task<bool> CompleteCoalescingAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var complete = new NpgsqlCommand(CompleteCoalescingSql, connection, transaction);
                complete.Parameters.Add(new NpgsqlParameter<long>("id", claim.Item.Id));
                complete.Parameters.Add(new NpgsqlParameter<long>("fence", claim.Fence));

                return (bool)(await complete.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // A fenced write of one statement, as EndingHold makes it, in a transaction of the store's own: true when the
    // statement changed the row of the item held with the claim's fence, false when there is none and nothing was
    // written.
    private Task<bool> WriteHeldAsync(
        string sql,
        WorkClaim claim,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var write = new NpgsqlCommand(sql, connection, transaction);
                write.Parameters.Add(new NpgsqlParameter<long>("id", claim.Item.Id));
                write.Parameters.Add(new NpgsqlParameter<long>("fence", claim.Fence));
                write.Parameters.AddRange(parameters);

                return (bool)(await write.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // Requeues, in a transaction of the store's own, as RequeueSql says. The transaction commits without the token, so
    // that a requeue that committed completes with its status and the caller sets the queue's signal. The unique
    // violation reaches this method only after the dispose of the transaction rolled it back, and is reported as the
    // status it means, never as the database's error.
    private async Task<WorkRequeueStatusEnum> RequeueDeadAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        try
        {
            return await InOwnTransactionAsync(
                async (connection, transaction) =>
                {
                    await using var requeue = new NpgsqlCommand(RequeueSql, connection, transaction);
                    requeue.Parameters.Add(new NpgsqlParameter<long>("id", itemId));
                    requeue.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));

                    int requeued = await requeue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                    return requeued == 1 ? WorkRequeueStatusEnum.Requeued : WorkRequeueStatusEnum.NotDead;
                },
                commitWithoutToken: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception)
            when (exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == ActiveKeyIndex)
        {
            return WorkRequeueStatusEnum.KeyActive;
        }
    }

    // Reads the next due times, in a transaction of the store's own, as NextDueSql says.
    private Task<WorkNextDue> ReadNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var read = new NpgsqlCommand(NextDueSql, connection, transaction);
                read.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                read.Parameters.Add(new NpgsqlParameter<bool>("scoped", queue.Scoped));
                read.Parameters.Add(new NpgsqlParameter<long>("finished_retention", ToMicroseconds(queue.FinishedRetention)));
                read.Parameters.Add(new NpgsqlParameter<long>("dead_retention", ToMicroseconds(queue.DeadRetention)));

                await using NpgsqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                return new WorkNextDue(
                    UntilClaimable: DurationOf(reader, 0),
                    UntilExpired: DurationOf(reader, 1),
                    Depth: reader.GetInt64(2),
                    OldestDueAge: DurationOf(reader, 3));
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // Deletes expired items, in a transaction of the store's own, as DeleteExpiredSql says.
    private Task<int> DeleteExpiredItemsAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using var delete = new NpgsqlCommand(DeleteExpiredSql, connection, transaction);
                delete.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                delete.Parameters.Add(new NpgsqlParameter<int>("count", count));
                delete.Parameters.Add(new NpgsqlParameter<long>("finished_retention", ToMicroseconds(queue.FinishedRetention)));
                delete.Parameters.Add(new NpgsqlParameter<long>("dead_retention", ToMicroseconds(queue.DeadRetention)));

                return await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            commitWithoutToken: false,
            cancellationToken);
    }

    // Runs operation on a connection and in a transaction of the store's own, then commits that transaction, without the
    // token when commitWithoutToken, so that an operation whose statement ran completes with its result. Each such
    // transaction runs at READ COMMITTED, which SKIP LOCKED and the reads of the latest committed rows rely on. A failure
    // of operation propagates, and the dispose of the transaction rolls it back.
    private async Task<T> InOwnTransactionAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> operation,
        bool commitWithoutToken,
        CancellationToken cancellationToken)
    {
        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        T result = await operation(connection, transaction).ConfigureAwait(false);

        await transaction.CommitAsync(commitWithoutToken ? CancellationToken.None : cancellationToken).ConfigureAwait(false);

        return result;
    }

    // A duration of NextDueSql, in microseconds: null where there is none, and zero where it is negative, a time that
    // has passed.
    private static TimeSpan? DurationOf(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        long microseconds = reader.GetInt64(ordinal);

        return microseconds <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(microseconds * TimeSpan.TicksPerMicrosecond);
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

    // The database's encoding first, which a store cannot change, then the schema's version, in a transaction of the
    // store's own. Its operation returns the version it checked, because InOwnTransactionAsync takes a result.
    private Task CheckEncodingAndVersionAsync(CancellationToken cancellationToken)
    {
        return InOwnTransactionAsync(
            async (connection, transaction) =>
            {
                await using (var read = new NpgsqlCommand("SELECT current_setting('server_encoding')", connection, transaction))
                {
                    string encoding = (string)(await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

                    if (encoding != "UTF8")
                    {
                        throw new InvalidOperationException(
                            $"The database's encoding is {encoding}, and the PostgreSQL store needs UTF8.");
                    }
                }

                int? version = await ReadSchemaVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

                CheckSchemaVersion(version);

                return version;
            },
            commitWithoutToken: false,
            cancellationToken);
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
    // scope has no row, and a write that the fence refused returns none, so it deletes nothing. The statement returns
    // whether the write changed the item's row.
    private static string EndingHold(string write)
    {
        return $"""
            WITH written AS (
                {write}
                RETURNING id, queue, scope
            ),
            freed AS (
                DELETE FROM moltaro_work_scope AS hold
                USING written
                WHERE hold.queue = written.queue AND hold.scope = written.scope AND hold.item_id = written.id
            )
            SELECT count(*) = 1 FROM written
            """;
    }

    private static string ReadSchemaScript()
    {
        using Stream stream = typeof(PostgreSqlWorkStore).Assembly
            .GetManifestResourceStream("Moltaro.Work.PostgreSql.Schema.version-1.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
