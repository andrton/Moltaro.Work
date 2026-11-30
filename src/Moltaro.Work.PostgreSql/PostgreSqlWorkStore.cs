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
/// <see cref="CheckDatabaseAsync"/>, <see cref="EnqueueAsync"/> and <see cref="CompleteAsync"/> of a coalescing item
/// without a scope, <see cref="ClaimAsync"/> and <see cref="GetNextDueAsync"/> of a queue that is not scoped, and
/// <see cref="HeartbeatAsync"/>. Not implemented yet: an enqueue or a completion of a log or run item or of an item
/// with a scope, a claim and the next due times of a scoped queue, and every other operation of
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

        return ClaimUnscopedAsync(queue, count, lease, cancellationToken);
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

        if (claim.Item.Queue.Shape != WorkShapeEnum.Coalescing)
        {
            throw new NotSupportedException("Completing a log or run item on PostgreSQL is not implemented yet.");
        }

        if (claim.Item.Scope is not null)
        {
            throw new NotSupportedException("Completing an item with a scope on PostgreSQL is not implemented yet.");
        }

        return CompleteCoalescingAsync(claim, cancellationToken);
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
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkNextDue>(cancellationToken);
        }

        if (queue.Scoped)
        {
            throw new NotSupportedException("Reading the next due times of a scoped queue on PostgreSQL is not implemented yet.");
        }

        return ReadNextDueAsync(queue, cancellationToken);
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
        long delayMicroseconds = ToMicroseconds(delay);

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
    // and refuse the current holder.
    private const string CompleteCoalescingSql =
        """
        WITH held AS (
            SELECT id, again_due_at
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
        )
        SELECT (SELECT count(*) FROM deleted) + (SELECT count(*) FROM waiting) = 1
        """;

    // The next due times of an unscoped queue, in one statement, as durations in microseconds from
    // statement_timestamp(), the database's now; negative once the time has passed, and NULL where there is none. An
    // item is claimable at once while a held item's lease has ended, and otherwise when its earliest waiting item is
    // due: a lease that has not ended is never a due time (W7). The next expiry is the earlier of the ends of the
    // retentions of the earliest finished item and of the earliest dead one, each by the retention of its state. Each
    // minimum is read from the first entry of its partial index.
    private const string NextDueSql =
        """
        SELECT
            CASE
                WHEN EXISTS (
                    SELECT FROM moltaro_work_item
                    WHERE queue = @queue AND state = 2 AND lease_until <= statement_timestamp()
                ) THEN 0
                ELSE ceil(extract(epoch FROM (
                    SELECT min(due_at) FROM moltaro_work_item WHERE queue = @queue AND state = 1
                ) - statement_timestamp()) * 1000000)::bigint
            END AS until_claimable,
            ceil(extract(epoch FROM least(
                (SELECT min(finished_at) FROM moltaro_work_item WHERE queue = @queue AND state = 3)
                    + @finished_retention * interval '1 microsecond',
                (SELECT min(finished_at) FROM moltaro_work_item WHERE queue = @queue AND state = 4)
                    + @dead_retention * interval '1 microsecond'
            ) - statement_timestamp()) * 1000000)::bigint AS until_expired
        """;

    // Claims, on a connection and in a READ COMMITTED transaction of the store's own, as ClaimSql says.
    private async Task<WorkClaimResult> ClaimUnscopedAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var claims = new List<WorkClaim>(count);
        bool moreClaimable = false;

        await using (var claim = new NpgsqlCommand(ClaimSql, connection, transaction))
        {
            claim.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
            claim.Parameters.Add(new NpgsqlParameter<int>("count", count));
            claim.Parameters.Add(new NpgsqlParameter<long>("lease", ToMicroseconds(lease)));

            await using NpgsqlDataReader reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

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
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new WorkClaimResult(claims, moreClaimable);
    }

    // Renews leases, on a connection and in a READ COMMITTED transaction of the store's own, as HeartbeatSql says.
    private async Task<WorkHeartbeatResult> RenewLeasesAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        long[] ids = claims.Select(claim => claim.Item.Id).ToArray();
        long[] fences = claims.Select(claim => claim.Fence).ToArray();

        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var renewed = new List<WorkClaim>();
        var refused = new List<WorkClaim>();

        await using (var heartbeat = new NpgsqlCommand(HeartbeatSql, connection, transaction))
        {
            heartbeat.Parameters.Add(new NpgsqlParameter<long[]>("ids", ids));
            heartbeat.Parameters.Add(new NpgsqlParameter<long[]>("fences", fences));
            heartbeat.Parameters.Add(new NpgsqlParameter<long>("lease", ToMicroseconds(lease)));

            await using NpgsqlDataReader reader = await heartbeat.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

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
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new WorkHeartbeatResult(renewed, refused);
    }

    // Completes a coalescing item, on a connection and in a READ COMMITTED transaction of the store's own, as
    // CompleteCoalescingSql says.
    private async Task<bool> CompleteCoalescingAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        bool completed;

        await using (var complete = new NpgsqlCommand(CompleteCoalescingSql, connection, transaction))
        {
            complete.Parameters.Add(new NpgsqlParameter<long>("id", claim.Item.Id));
            complete.Parameters.Add(new NpgsqlParameter<long>("fence", claim.Fence));

            completed = (bool)(await complete.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return completed;
    }

    // Reads the next due times, on a connection and in a READ COMMITTED transaction of the store's own, as NextDueSql
    // says.
    private async Task<WorkNextDue> ReadNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        await using var connection = (NpgsqlConnection)await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        WorkNextDue next;

        await using (var read = new NpgsqlCommand(NextDueSql, connection, transaction))
        {
            read.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
            read.Parameters.Add(new NpgsqlParameter<long>("finished_retention", ToMicroseconds(queue.FinishedRetention)));
            read.Parameters.Add(new NpgsqlParameter<long>("dead_retention", ToMicroseconds(queue.DeadRetention)));

            await using NpgsqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

            next = new WorkNextDue(UntilReached(reader, 0), UntilReached(reader, 1));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return next;
    }

    // A duration of NextDueSql: zero once the time has passed, null where there is none.
    private static TimeSpan? UntilReached(NpgsqlDataReader reader, int ordinal)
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

    // A duration goes to the database as whole microseconds, truncated, which the statements add as microseconds:
    // Npgsql sends a TimeSpan of a day or more as an interval of days, which PostgreSQL adds as calendar days in the
    // session's time zone, so that a delay or a lease across a change of daylight saving time would be an hour off.
    private static long ToMicroseconds(TimeSpan duration)
    {
        return duration.Ticks / TimeSpan.TicksPerMicrosecond;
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
