using System.Data.Common;

namespace Moltaro.Work;

/// <summary>
/// The provider contract: the operations of the core on the items of one database, implemented once per database by
/// a provider package.
/// </summary>
/// <remarks>
/// <para>
/// An item is waiting, held, finished or dead. A waiting item may be claimed once its due time is reached; a held item
/// belongs to the holder of its current claim until its lease ends; a finished run is kept for the queue's
/// <see cref="WorkQueue.FinishedRetention"/> and a dead item for its <see cref="WorkQueue.DeadRetention"/>. Every time
/// is the database's: due times, lease ends and retention are compared with the database's clock, never with a time
/// of the worker, and no method takes an instant from the caller: an enqueue takes a delay from the database's now.
/// </para>
/// <para>
/// Every method may be called concurrently. The core calls it only with arguments it has checked, so an
/// implementation checks only what the core cannot, such as the type of the transaction's connection
/// (<see cref="ArgumentException"/>). <see cref="EnqueueAsync"/> and <see cref="EnqueueManyAsync"/> run on the
/// connection of the caller's transaction, inside it; a fenced write that ends a hold runs in the transaction it is
/// given, as a paragraph below says, or in one of its own; <see cref="BeginTransactionAsync"/> begins a transaction
/// that the caller owns; <see cref="ApplySchemaAsync"/> applies the schema as its provider states; every other method
/// runs on its own connection at the isolation the provider names. The database may supply the transaction
/// implicitly. Multi-statement writes keep their locks until the entire operation commits.
/// </para>
/// <para>
/// A token that is already cancelled when a method is called gives a cancelled task, and nothing is written. A
/// cancellation that comes later ends the task cancelled, with one exception: <see cref="RequeueAsync"/> completes
/// with its result once its transaction committed, so that the caller can set the queue's signal.
/// </para>
/// <para>
/// A fenced write, <see cref="CompleteAsync"/>, <see cref="RetryAsync"/>, <see cref="GiveUpAsync"/>,
/// <see cref="ReleaseAsync"/>, each outcome of <see cref="WriteOutcomesAsync"/> and the renewals of
/// <see cref="HeartbeatAsync"/>, succeeds only while the claim's fence is the item's current one and the item is held. Otherwise it writes nothing and reports the refusal: a holder whose
/// lease was reclaimed cannot change the item. A heartbeat reports a claim whose item another transaction locks in
/// neither list; every other fenced write waits for such a transaction and decides by the item as it left it, so a
/// claim with the current fence is never refused for a lock. A write that ends a hold also ends the hold of the item's
/// scope.
/// </para>
/// <para>
/// A write that ends a hold, <see cref="CompleteAsync"/>, <see cref="RetryAsync"/>, <see cref="GiveUpAsync"/> or
/// <see cref="ReleaseAsync"/>, takes a transaction first: one that <see cref="BeginTransactionAsync"/> of the same
/// store began, in which the write runs as its one command and which it leaves uncommitted; or <see langword="null"/>
/// for a transaction of the store's own, which it commits. In a given transaction it fails, sending at most its one
/// command and changing no row, when the session is no longer in a transaction. A provider reports that by the call
/// where the transaction object shows that it ended: with <see cref="ArgumentException"/>, as the SQL Server store
/// does, and the MySQL store after a commit, a rollback or a dispose through MySqlConnector's API; or with
/// <see cref="ObjectDisposedException"/>, which Npgsql throws when the PostgreSQL store reads the connection of a
/// disposed transaction. Otherwise it reports it through the task, with the driver's exception, such as Npgsql's
/// <see cref="InvalidOperationException"/> after a commit or a rollback, or on MySQL a <c>MySqlException</c> once a
/// statement of the session, a statement that commits implicitly or a deadlock ended the transaction. Nothing else
/// differs: the fence, the wait for a transaction that locks the item's row, the effect on the item, one command, and
/// the database's now of the statement, not of the transaction's start.
/// </para>
/// <para>
/// A failure of the database is reported by the task, as the driver's <see cref="DbException"/>.
/// </para>
/// </remarks>
public interface IWorkStore
{
    /// <summary>
    /// Applies the provider's schema where it is missing or older in the store's database: brings it to the version of
    /// the schema that the store needs, and changes nothing where that version is in place.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>A task that completes when the version of the schema that the store needs is in place.</returns>
    /// <remarks>
    /// <para>
    /// The application calls it, usually once at its start, before a worker runs; the core never calls it. Each version
    /// of the schema has a step: the first creates the schema, and each later one brings the version before it up. The
    /// call applies, in order, every step that the database lacks: all of them where there is no schema, and those after
    /// its version where it is older. It never brings a schema down.
    /// </para>
    /// <para>
    /// Calls at once, from processes of one application, all end with the version that the store needs in place; one
    /// may wait for another. No advisory lock is used.
    /// </para>
    /// <para>
    /// It needs the rights to create tables. An application whose database user lacks them applies the provider's
    /// schema scripts with its own migration tool instead. It does not check the settings of the database;
    /// <see cref="CheckDatabaseAsync"/> does.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Reported by the task: a version of the schema that the store cannot bring up, such as a later one, is in the
    /// database, both versions named in the message, as <see cref="CheckDatabaseAsync"/> reports it.
    /// </exception>
    Task ApplySchemaAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Checks that the database is one the provider can work with: the schema version it needs, and each setting of
    /// the database it names.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>A task that completes when the database fits.</returns>
    /// <remarks>
    /// It changes nothing: a database without the schema, or with an earlier version of it, is refused until
    /// <see cref="ApplySchemaAsync"/> or the application's migration tool brings it up.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Reported by the task: the schema version found is not the one needed, both named in the message, which for a
    /// missing or an earlier version says how to bring the database up; or a setting that the provider needs is off,
    /// named in the message.
    /// </exception>
    Task CheckDatabaseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Enqueues an item through the caller's transaction, as the queue's <see cref="WorkShapeEnum"/> says.
    /// </summary>
    /// <param name="transaction">
    /// The caller's open transaction; the statement runs on its connection, inside it, at its isolation.
    /// </param>
    /// <param name="queue">The queue of the item.</param>
    /// <param name="key">The key of the item, or <see langword="null"/> for a log or run item without one.</param>
    /// <param name="scope">The scope of the item, or <see langword="null"/>.</param>
    /// <param name="payload">
    /// The payload of a log or run item, stored as text, never <see langword="null"/> for one;
    /// <see langword="null"/> for a coalescing item.
    /// </param>
    /// <param name="delay">
    /// How long after the database's now the item may first be claimed; <see langword="null"/> or zero means at once.
    /// The core passes zero to 3650 days. The due time, the database's now plus the delay, is stored in UTC to the
    /// microsecond, truncated.
    /// </param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see cref="WorkEnqueueStatusEnum.Added"/> with the id of the item that became waiting: a new item, or a dead
    /// coalescing item revived. <see cref="WorkEnqueueStatusEnum.Coalesced"/> with the id of the waiting or held
    /// coalescing item that absorbed the enqueue. <see cref="WorkEnqueueStatusEnum.KeyActive"/> with the id of the
    /// active log or run item that has the key.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Without a key, or when no item of the queue holds the key, it adds a waiting item due at the database's now
    /// plus <paramref name="delay"/>. For a coalescing item of that key: while it waits, its due time becomes the
    /// earlier of its due time and now plus the delay, unless it waits for a retry; while it is held, its mark to run
    /// again takes the earlier of the mark and now plus the delay; while it is dead, it is waiting again, due at now
    /// plus the delay, with its attempts at zero. For a log or run item whose key an active item has, it writes
    /// nothing, and the payload of this enqueue is dropped.
    /// </para>
    /// <para>
    /// A database error that ends the enqueue reaches the caller through the task, as the driver's
    /// <see cref="DbException"/>, and the transaction is as its database leaves it: rolled back, aborted, or with that
    /// statement alone undone. The provider retries neither that statement nor the transaction. Inside its statement
    /// it may handle one error itself: the duplicate key that a concurrent enqueue of the same key causes once that
    /// enqueue committed, which it takes as an enqueue into that item. Each provider documents which errors its enqueue
    /// can raise at which isolation.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: the transaction's connection is not one of the provider's database.
    /// </exception>
    Task<WorkEnqueueResult> EnqueueAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan? delay,
        CancellationToken cancellationToken);

    /// <summary>
    /// Enqueues a batch of items through the caller's transaction in one command, with the effects of their single
    /// enqueues, <see cref="EnqueueAsync"/>, one after another in request order.
    /// </summary>
    /// <param name="transaction">
    /// The caller's open transaction; the command runs on its connection, inside it, at its isolation.
    /// </param>
    /// <param name="requests">
    /// The requests, of any queues and shapes: at least 1 and at most 1,000, each checked by the core as it checks the
    /// arguments of <see cref="EnqueueAsync"/>. The core never passes an empty list or a <see langword="null"/>
    /// request.
    /// </param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// One result per request, in the order of <paramref name="requests"/>: the result that <see cref="EnqueueAsync"/>
    /// would give that request if the requests were enqueued one after another in their order in the transaction.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The effects are those of the single enqueues of the requests in request order. A later request of a key
    /// enqueues into the item that an earlier request of that key added or found: for a coalescing key it changes the
    /// item as a second single enqueue would, its result <see cref="WorkEnqueueStatusEnum.Coalesced"/>; for a log or
    /// run key its result is <see cref="WorkEnqueueStatusEnum.KeyActive"/>, and its payload is dropped. An item keeps
    /// the scope of the request that added it, and a dead coalescing item is revived as a single enqueue revives it,
    /// its result <see cref="WorkEnqueueStatusEnum.Added"/>. The command carries every value a single enqueue accepts,
    /// and handles inside it what a single enqueue handles inside its statement, such as the duplicate key of a
    /// concurrent enqueue that committed.
    /// </para>
    /// <para>
    /// It writes the rows that may be locked in key order, the order of the queue and the key under the provider's
    /// index of the active keys and its binary collation, computed by its SQL and never by the order of
    /// <paramref name="requests"/>; the requests of one key in request order. So the ids of new items, and the order in
    /// which they are claimed, need not follow the request order. Two batch enqueues of shared keys, and a batch
    /// enqueue and a batch outcome, <see cref="WriteOutcomesAsync"/>, over the same keys, thus never wait for each other
    /// in a cycle, though on MySQL at REPEATABLE READ or SERIALIZABLE gap locks can still end one of them as a deadlock
    /// victim, which the caller retries. A caller's transaction that locks the same keys in another order, such as by
    /// single enqueues out of key order, can deadlock with it, as with another transaction's single enqueues.
    /// </para>
    /// <para>
    /// A database error that ends the command reaches the caller through the task, as the driver's
    /// <see cref="DbException"/>, and the transaction is as its database leaves it, as for <see cref="EnqueueAsync"/>:
    /// rolled back, aborted, or with the failed statement alone undone, so that the command's other writes stand until
    /// the caller rolls the transaction back. The provider retries neither the command nor the transaction.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: the transaction's connection is not one of the provider's database; nothing is written.
    /// </exception>
    Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken);

    /// <summary>
    /// Claims at most <paramref name="count"/> of the queue's claimable items and leases them to the caller.
    /// </summary>
    /// <param name="queue">The queue whose items are claimed.</param>
    /// <param name="count">
    /// The most items to claim; at least 1 and at most 1,000, the most that a worker's lanes times its batch size,
    /// <see cref="WorkWorkerOptions.Lanes"/> times <see cref="WorkWorkerOptions.BatchSize"/>, may be.
    /// </param>
    /// <param name="lease">The lease of each claim, counted from the database's now.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// The claims, at most <paramref name="count"/> and empty when nothing was claimable; whether the claim found a
    /// claimable item beyond those it took; the time until the queue's next waiting item falls due; and whether a report
    /// of a dead item was due; as <see cref="WorkClaimResult"/> describes.
    /// </returns>
    /// <remarks>
    /// <para>
    /// An item is claimable when it waits and its due time is reached, or when it is held and its lease has ended.
    /// Each claimed item becomes held, with its fence and its attempts one higher, its lease ending at the database's
    /// now plus <paramref name="lease"/>, and its time of claim recorded. Two concurrent claims never return the same
    /// item: an item locked by another transaction is skipped. In a scoped queue at most one item of a scope is
    /// claimed, and none whose scope is held.
    /// </para>
    /// <para>
    /// The claim knows whether more is claimable from its own statement, with no statement more: it reads one
    /// claimable item more than <paramref name="count"/>, skipping locked items, and takes <paramref name="count"/>.
    /// The item it read and did not take stays locked until the claim's transaction ends, so that a concurrent claim
    /// skips it; the caller that learns of it hands the queue's signal on.
    /// </para>
    /// <para>
    /// In the same round trip the claim also reads, without a lock, how long until the queue's next waiting item falls
    /// due and whether one of its reports is due, as <see cref="WorkClaimResult.UntilDue"/> and
    /// <see cref="WorkClaimResult.ReportDue"/> say, so that a worker whose claim filled its lanes knows its next due
    /// time and a due report with no round trip more. It reads both from the now at which it chose its items, so that
    /// no item falls due between what it took and what it says comes next; a claim that found nothing to claim may read
    /// them at a later now of the same round trip. Neither read waits for a transaction.
    /// </para>
    /// </remarks>
    Task<WorkClaimResult> ClaimAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>
    /// Renews the leases of claims whose items are held with the claim's fence: each such lease ends at the database's
    /// now plus <paramref name="lease"/>.
    /// </summary>
    /// <param name="claims">
    /// The claims whose leases are renewed: each claim once, and at most 1,000, the most that a worker's lanes times its
    /// batch size, <see cref="WorkWorkerOptions.Lanes"/> times <see cref="WorkWorkerOptions.BatchSize"/>, may be; the
    /// core never passes one twice.
    /// </param>
    /// <param name="lease">The new lease, counted from the database's now.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// The claims it renewed and the claims it refused, objects of <paramref name="claims"/>, as
    /// <see cref="WorkHeartbeatResult"/> describes.
    /// </returns>
    /// <remarks>
    /// A claim is refused when its item is not held with the claim's fence, or is gone; its item is not changed. The
    /// heartbeat skips an item that another transaction locks, usually a caller's enqueue of its key, so that it delays
    /// no other claim: such a claim is neither renewed nor refused, and is in neither list. A heartbeat of no claims
    /// returns two empty lists at once and sends no statement.
    /// </remarks>
    Task<WorkHeartbeatResult> HeartbeatAsync(IReadOnlyList<WorkClaim> claims, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a connection of the store's own and begins a transaction on it at READ COMMITTED, for an attempt of a queue
    /// whose <see cref="WorkQueue.HandleInTransaction"/> is on.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>The transaction, open on its open connection.</returns>
    /// <remarks>
    /// The caller owns both: it commits the transaction or disposes it uncommitted, which rolls it back, and then
    /// disposes the connection. It sends nothing but the driver's begin. A fenced write that ends a hold runs in it when
    /// it is given it, as the remarks of <see cref="IWorkStore"/> say.
    /// </remarks>
    Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Completes a claimed item after its handler succeeded.
    /// </summary>
    /// <param name="transaction">
    /// A transaction that <see cref="BeginTransactionAsync"/> of this store began, which the write leaves uncommitted; or
    /// <see langword="null"/> for a transaction of the store's own, which it commits; as the remarks of
    /// <see cref="IWorkStore"/> say.
    /// </param>
    /// <param name="claim">The claim of the item.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see langword="true"/> when the item was completed; <see langword="false"/> when the item is not held with the
    /// claim's fence, and nothing was written.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A coalescing item is deleted, or, when an enqueue marked it to run again while it was held, is waiting again at
    /// the mark's due time with its attempts at zero. A log item is deleted. A run is finished and kept for the queue's
    /// <see cref="WorkQueue.FinishedRetention"/>, and no longer holds its key.
    /// </para>
    /// <para>
    /// Unlike a heartbeat, it waits for a transaction that locks the item, such as a caller's enqueue of its key: the
    /// mark of an enqueue that commits is applied, and one that rolls back leaves none. A claim with the current fence
    /// is never refused for such a lock.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: the connection of <paramref name="transaction"/> is not one of the provider's database, or
    /// the transaction has ended and its object shows that, as the remarks of <see cref="IWorkStore"/> say.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown by the call: the transaction was disposed, and its driver throws when its connection is read, as Npgsql
    /// does.
    /// </exception>
    Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken);

    /// <summary>
    /// Makes a claimed item waiting again after a delay, for a failed attempt or a requested retry.
    /// </summary>
    /// <param name="transaction">
    /// A transaction that <see cref="BeginTransactionAsync"/> of this store began, which the write leaves uncommitted; or
    /// <see langword="null"/> for a transaction of the store's own, which it commits; as the remarks of
    /// <see cref="IWorkStore"/> say.
    /// </param>
    /// <param name="claim">The claim of the item.</param>
    /// <param name="delay">The delay, counted from the database's now.</param>
    /// <param name="reason">The reason kept with the item; at most 4000 characters.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see langword="true"/> when the item is waiting again; <see langword="false"/> when the item is not held with
    /// the claim's fence, and nothing was written.
    /// </returns>
    /// <remarks>
    /// The item is due at the database's now plus <paramref name="delay"/> and keeps its attempts. A mark to run again
    /// stays for the next attempt.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: the connection of <paramref name="transaction"/> is not one of the provider's database, or
    /// the transaction has ended and its object shows that, as the remarks of <see cref="IWorkStore"/> say.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown by the call: the transaction was disposed, and its driver throws when its connection is read, as Npgsql
    /// does.
    /// </exception>
    Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken);

    /// <summary>
    /// Gives up a claimed item: it is dead, with its reason.
    /// </summary>
    /// <param name="transaction">
    /// A transaction that <see cref="BeginTransactionAsync"/> of this store began, which the write leaves uncommitted; or
    /// <see langword="null"/> for a transaction of the store's own, which it commits; as the remarks of
    /// <see cref="IWorkStore"/> say.
    /// </param>
    /// <param name="claim">The claim of the item.</param>
    /// <param name="reason">The reason kept with the item; at most 4000 characters.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see langword="true"/> when the item was given up; <see langword="false"/> when the item is not held with the
    /// claim's fence, and nothing was written.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A dead item is kept for the queue's <see cref="WorkQueue.DeadRetention"/>; a dead log or run item no longer holds
    /// its key. A coalescing item that an enqueue marked to run again while it was held is revived at once, as an
    /// enqueue of a dead item does: it is waiting at the mark's due time, with its attempts at zero and the reason
    /// kept.
    /// </para>
    /// <para>
    /// When the item becomes dead, the same statement adds its pending report, or replaces the stale one of an earlier
    /// death, due at the database's now, with the claim's fence; <see cref="TakeReportsAsync"/> takes it. A revived
    /// coalescing item gets none. It is one statement, with its report or without one.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: the connection of <paramref name="transaction"/> is not one of the provider's database, or
    /// the transaction has ended and its object shows that, as the remarks of <see cref="IWorkStore"/> say.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown by the call: the transaction was disposed, and its driver throws when its connection is read, as Npgsql
    /// does.
    /// </exception>
    Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// Releases a claimed item: it is waiting again, due <paramref name="delay"/> after the database's now, with the
    /// attempts it had before the claim.
    /// </summary>
    /// <param name="transaction">
    /// A transaction that <see cref="BeginTransactionAsync"/> of this store began, which the write leaves uncommitted; or
    /// <see langword="null"/> for a transaction of the store's own, which it commits; as the remarks of
    /// <see cref="IWorkStore"/> say.
    /// </param>
    /// <param name="claim">The claim of the item.</param>
    /// <param name="delay">
    /// How long after the database's now the item is due again. The worker passes zero when its stop ended the
    /// attempt, and the handler's delay for a <see cref="WorkHandlerResult.Defer"/>; the core passes zero to 3650 days.
    /// </param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see langword="true"/> when the item was released; <see langword="false"/> when the item is not held with the
    /// claim's fence, and nothing was written.
    /// </returns>
    /// <remarks>
    /// The attempt of the claim is given back, because the stop or the handler's defer, not a failure of the item,
    /// ended it. A mark to run again and the reason stay, and the lease and the hold of the item's scope end.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: the connection of <paramref name="transaction"/> is not one of the provider's database, or
    /// the transaction has ended and its object shows that, as the remarks of <see cref="IWorkStore"/> say.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown by the call: the transaction was disposed, and its driver throws when its connection is read, as Npgsql
    /// does.
    /// </exception>
    Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the outcomes of one batch in one command, in a transaction of the store's own: for each claim a
    /// completion, a retry, a give-up or a release, each with its claim's fence.
    /// </summary>
    /// <param name="outcomes">
    /// The outcomes, of claims of one queue, each claim once: at least 1 and at most 1,000, the most items of a claim.
    /// The core never passes an empty list, a claim twice or the claims of two queues.
    /// </param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// The next due time, whether a report is due and one flag per outcome, in the order of <paramref name="outcomes"/>: <see langword="true"/> where the outcome was
    /// written; <see langword="false"/> where the item is not held with the claim's fence, and nothing was written for
    /// it.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Each outcome has the effect of the single write of its <see cref="WorkOutcome.Kind"/>,
    /// <see cref="CompleteAsync"/>, <see cref="RetryAsync"/>, <see cref="GiveUpAsync"/> with its report or
    /// <see cref="ReleaseAsync"/>, with the same values, and ends the hold of the item's scope as that write does. Each is
    /// fenced on its own: a claim whose fence is no longer the item's current one is refused and changes nothing, and
    /// the others are written. Like those writes, it waits for a transaction that locks an item, such as a caller's
    /// enqueue of its key, and decides by the item as that transaction left it, so a claim with the current fence is
    /// never refused for a lock.
    /// </para>
    /// <para>
    /// It locks in an order of its own SQL, never in the order of <paramref name="outcomes"/>: first the items with a
    /// key, in key order, the order of the provider's index of the active keys under its binary collation, through the
    /// protocol by which the provider's single writes lock a key; then the items without a key, in the order of their
    /// ids; after every item, the scope rows and the reports of the items it wrote, in an order that no other statement
    /// of the library inverts. Two batch outcomes, or a batch outcome and the single writes, a claim, a heartbeat, a
    /// take of reports or a delete of expired items, thus never wait for each other in a cycle. A caller's transaction
    /// that locks several items of a held batch in another order, such as by enqueues of their keys out of key order,
    /// can deadlock with it. The database then ends one of the two: the caller's transaction, whose enqueue fails with
    /// the driver's deadlock error, or this command, which writes nothing.
    /// </para>
    /// <para>
    /// A failure leaves every item as it was: the command's transaction is rolled back, and the provider does not try
    /// it again, also not after a deadlock. The worker leaves the items of such a batch to their leases.
    /// </para>
    /// </remarks>
    Task<WorkOutcomeResult> WriteOutcomesAsync(IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken);

    /// <summary>
    /// Puts a dead item back: it is waiting at the database's now, with its attempts at zero.
    /// </summary>
    /// <param name="queue">The queue of the item.</param>
    /// <param name="itemId">The id of the dead item.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see cref="WorkRequeueStatusEnum.Requeued"/> when the item was dead and is waiting again;
    /// <see cref="WorkRequeueStatusEnum.NotDead"/> when the queue has no dead item with that id;
    /// <see cref="WorkRequeueStatusEnum.KeyActive"/> when the dead item is a log or run item whose key an active item
    /// has, also one enqueued at the same moment. Nothing is written but for <c>Requeued</c>.
    /// </returns>
    /// <remarks>
    /// The item keeps its last reason until its next failure. A refusal is reported by its status, never as the
    /// database's unique violation.
    /// </remarks>
    Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken);

    /// <summary>
    /// Says, as durations from the database's now, when the queue has an item to claim next, an item to delete next and
    /// a report of a dead item to take next, how many items wait and since when the oldest due one is due, and how many dead
    /// items the queue keeps.
    /// </summary>
    /// <param name="queue">The queue.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>The durations and the values of the gauges, as <see cref="WorkNextDue"/> describes them.</returns>
    /// <remarks>
    /// <para>
    /// The next item to claim is the waiting item due first; the duration is zero once a held item's lease has ended. In
    /// a scoped queue a waiting item whose scope is held is left out, so that it does not hide the later due times of
    /// the other scopes.
    /// </para>
    /// <para>
    /// The next item to delete is the finished run whose <see cref="WorkQueue.FinishedRetention"/>, or the dead item
    /// whose <see cref="WorkQueue.DeadRetention"/>, ends first.
    /// </para>
    /// <para>
    /// The next report to take is the queue's pending report due first, a stale one included: zero once one is due.
    /// </para>
    /// <para>
    /// The same statement counts the queue's waiting items, due or not, finds the due time of the earliest of them that
    /// is due, and counts the queue's dead items, at most <see cref="WorkNextDue.MaxDeadItems"/> of them, for the gauges
    /// of <see cref="WorkMetrics"/>: the count of the dead items is exact up to 10,000, and 10,001 means more than
    /// 10,000. Its cost grows with the number of waiting items, and with the number of dead items up to that bound.
    /// </para>
    /// </remarks>
    Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes at most <paramref name="count"/> of the queue's expired items, oldest first.
    /// </summary>
    /// <param name="queue">The queue whose expired items are deleted.</param>
    /// <param name="count">The most items to delete; at least 1.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>The number of items deleted.</returns>
    /// <remarks>
    /// <para>
    /// An item is expired when it is finished and ended at least the queue's
    /// <see cref="WorkQueue.FinishedRetention"/> ago, or dead and ended at least its
    /// <see cref="WorkQueue.DeadRetention"/> ago, by the database's clock. No item that waits or is held is ever deleted.
    /// The oldest are deleted first, by the time they ended, whichever their state.
    /// </para>
    /// <para>
    /// Like a heartbeat, it skips an item that another transaction locks, such as a requeue or an enqueue that revives
    /// the item, so that it neither waits for that transaction nor deletes what it may change: it deletes fewer, or
    /// none. It judges each item it locked by its state and the time it ended as they are then.
    /// </para>
    /// </remarks>
    Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken);

    /// <summary>
    /// Takes at most <paramref name="count"/> of the queue's due reports of dead items, due first, and leases each one
    /// to the caller for <paramref name="lease"/>.
    /// </summary>
    /// <param name="queue">The queue whose reports are taken.</param>
    /// <param name="count">The most reports to take; at least 1 and at most 1,000, as a claim's.</param>
    /// <param name="lease">The lease of each report taken, counted from the database's now.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// The reports taken, at most <paramref name="count"/>, each with its item as the item's last claim took it;
    /// empty when none was taken.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A pending report is due from the give-up that added it, and again once the lease of its last take has ended. The
    /// take skips a report that another transaction locks, and moves the due time of each one it takes to the
    /// database's now plus <paramref name="lease"/>, so that no other take returns it before then.
    /// </para>
    /// <para>
    /// A report whose item is not dead with the report's fence, because the item was requeued, revived, or deleted by
    /// retention, is stale: it is deleted in the same round trip and not returned, so the list may be shorter than
    /// <paramref name="count"/> while more are due.
    /// </para>
    /// <para>
    /// It is one round trip, by one lock order. A give-up locks the item, then its report. A take locks its due reports
    /// and no item row, and reads their items in a later statement of the same round trip; each statement reads anew,
    /// so a take never judges a report by an item older than the report it locked. A give-up that replaces a report
    /// that a take has locked waits for that take.
    /// </para>
    /// </remarks>
    Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken);

    /// <summary>
    /// Completes a report after <see cref="IWorkHandler.HandleDeadAsync"/>, or
    /// <see cref="IWorkBatchHandler.HandleDeadAsync"/>, succeeded: deletes the item's pending report when it still has
    /// the report's fence.
    /// </summary>
    /// <param name="report">The report, as <see cref="TakeReportsAsync"/> took it.</param>
    /// <param name="cancellationToken">Ends the wait for the database, as the remarks of <see cref="IWorkStore"/> say.</param>
    /// <returns>
    /// <see langword="true"/> when the pending report was deleted; <see langword="false"/> when the item has no pending
    /// report with the report's fence, because another taker completed it or the report of a later death of the item
    /// replaced it, and nothing was written.
    /// </returns>
    /// <remarks>
    /// One statement.
    /// </remarks>
    Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken);
}
