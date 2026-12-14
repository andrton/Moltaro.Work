using System.Data.Common;

namespace Moltaro.Work;

/// <summary>
/// A transaction joined by <see cref="WorkClient.Join"/>: items are enqueued in it, and once it has committed,
/// <see cref="WakeAsync"/> arranges a wake for each queue.
/// </summary>
/// <remarks>
/// <para>
/// An item enqueued here is written through the transaction's connection, inside the transaction, and exists only if
/// the transaction commits. The library opens no transaction of its own around it.
/// </para>
/// <para>
/// A transaction that the application joined is the application's, from its begin to its commit or rollback: the
/// application commits it or rolls it back, calls <see cref="WakeAsync"/> after a commit, and
/// disposes it. The library never commits or rolls back a transaction that the application began. ADO.NET reports no
/// commit, so the library cannot wake the workers by itself. The application joins an ADO.NET
/// <see cref="System.Data.Common.DbTransaction"/>; an ambient <see cref="System.Transactions.TransactionScope"/> is not
/// supported.
/// </para>
/// <para>
/// The transaction of an attempt is the library's: <see cref="WorkItem.Transaction"/> gives it to the handler in a
/// queue whose <see cref="WorkQueue.HandleInTransaction"/> is on. The worker begins and joins it, commits it with the
/// outcome of the attempt or rolls it back, and after its commit arranges wakes for the queues that the handler
/// enqueued into. The handler writes and enqueues in it, and does nothing more with it, as
/// <see cref="WorkItem.Transaction"/> says.
/// </para>
/// <para>
/// A <see cref="WorkTransaction"/> belongs to one unit of work of the application: the application joins its
/// transaction once, where it begins it, passes the <see cref="WorkTransaction"/> to the code that writes and enqueues
/// in it, which reaches the transaction through <see cref="DbTransaction"/> and <see cref="Connection"/>, and calls
/// <see cref="WakeAsync"/> where it commits it.
/// </para>
/// <para>
/// A <see cref="WorkTransaction"/> is used by one caller at a time, as its transaction is: the caller awaits each call
/// before the next.
/// </para>
/// <para>
/// An argument error and <see cref="InvalidOperationException"/> for a misuse are thrown by the call, before anything
/// happens, except a transaction that has ended and that only its driver refuses, as
/// <see cref="EnqueueAsync(WorkQueue, string, string, string, TimeSpan?, CancellationToken)"/> says;
/// a failure of the operation is reported by the returned task.
/// </para>
/// </remarks>
public sealed class WorkTransaction
{
    // The most requests of one batch enqueue: one command's size, and the locks that one statement takes in the
    // caller's transaction. A constant that no column fixes, recorded as X6 in docs/work/exceptions.md.
    private const int MaxRequests = 1000;

    // The client that joined the transaction: its store enqueues, its signals wake the workers.
    private readonly WorkClient _client;

    // The earliest requested wake per queue. An immediate wake wins over every delay.
    private readonly Dictionary<string, DateTimeOffset> _wakes = new(StringComparer.Ordinal);

    internal WorkTransaction(WorkClient client, DbTransaction transaction, DbConnection connection)
    {
        _client = client;
        DbTransaction = transaction;
        Connection = connection;
    }

    /// <summary>
    /// The joined transaction, so that code that gets this object writes in the same transaction.
    /// </summary>
    public DbTransaction DbTransaction { get; }

    /// <summary>
    /// The transaction's connection, as <see cref="WorkClient.Join"/> read it; unlike
    /// <see cref="System.Data.Common.DbTransaction.Connection"/>, never <see langword="null"/>.
    /// </summary>
    public DbConnection Connection { get; }

    // The exception of the first enqueue whose task faulted or was cancelled; null while none did. The database may have
    // undone that statement alone, so a commit would keep the transaction's other writes without its item.
    internal Exception? EnqueueFailure { get; private set; }

    /// <summary>
    /// Enqueues an item in the transaction: it exists only if the transaction commits.
    /// </summary>
    /// <param name="queue">The queue of the item.</param>
    /// <param name="key">
    /// The key of the item. Required for a coalescing queue, where it names the object that needs attention; optional
    /// for a log or run queue, where it keeps a second item of that key out while one waits or is held, as
    /// <see cref="WorkShapeEnum"/> says. 1 to 200 characters, no control character and no unpaired surrogate, not
    /// ending with a space; it compares exactly, case included.
    /// </param>
    /// <param name="scope">
    /// The scope of the item, only in a queue that is <see cref="WorkQueue.Scoped"/>: an item is not claimed while
    /// another item of its scope is held. The rule of a key applies.
    /// </param>
    /// <param name="payload">
    /// The data of a log or run item, a string that the application serializes, usually JSON, stored as text.
    /// Required for a log or run queue: <c>""</c> is an item without data. A coalescing item has none. It contains no
    /// U+0000 and no unpaired surrogate, so that every provider stores it.
    /// </param>
    /// <param name="delay">
    /// How long after the database's now the item may first be claimed, counted on the database's clock; the due time
    /// is stored in UTC to the microsecond, truncated. <see langword="null"/> or zero means at once. Zero to 3650 days.
    /// An application that schedules at an instant of its own passes the time from its own now to that instant, which
    /// carries the error of the application's clock, as a due time from that clock would.
    /// </param>
    /// <param name="cancellationToken">
    /// Ends the wait for the database. A token that is already cancelled gives a cancelled task, and nothing is
    /// written.
    /// </param>
    /// <returns>
    /// <see cref="WorkEnqueueStatusEnum.Added"/> with the id of the item that became waiting;
    /// <see cref="WorkEnqueueStatusEnum.Coalesced"/> with the id of the waiting or held coalescing item that absorbed
    /// the enqueue; or <see cref="WorkEnqueueStatusEnum.KeyActive"/> with the id of the active log or run item that has
    /// the key, when nothing was written. The queue's <see cref="WorkShapeEnum"/> says which.
    /// </returns>
    /// <remarks>
    /// <para>
    /// After its checks the call hands its arguments unchanged to <see cref="IWorkStore.EnqueueAsync"/>, which runs on
    /// the transaction's connection at the transaction's isolation, and remembers the queue, so that
    /// <see cref="WakeAsync"/> can arrange its wake after the commit.
    /// </para>
    /// <para>
    /// The call refuses a transaction that has ended: one whose
    /// <see cref="System.Data.Common.DbTransaction.Connection"/> is no longer the connection that
    /// <see cref="WorkClient.Join"/> remembered. Microsoft.Data.SqlClient and MySqlConnector set it to
    /// <see langword="null"/> when the transaction ends; Npgsql keeps it, so that Npgsql itself refuses the enqueue,
    /// through the task, and it may hand a recycled transaction object to a transaction of another connection, which
    /// the call refuses. The call cannot tell a new transaction begun on the same <c>NpgsqlConnection</c> object, which
    /// Npgsql may give the same transaction object.
    /// </para>
    /// <para>
    /// A database error that ends the enqueue reaches the caller through the task, as the driver's
    /// <see cref="DbException"/>, and the transaction is as its database leaves it: rolled back, aborted, or with that
    /// statement alone undone. The provider retries neither that statement nor the transaction. Inside its statement
    /// it may handle one error itself: the duplicate key that a concurrent enqueue of the same key causes once that
    /// enqueue committed, which it takes as an enqueue into that item. Each provider documents which errors its enqueue
    /// can raise at which isolation. The caller then rolls the transaction back and retries it, as for any write, and
    /// does not call <see cref="WakeAsync"/>. Because the database may have undone that statement alone, once an
    /// enqueue's task failed or was cancelled the transaction takes no more enqueues: a commit would keep the
    /// application's write without its item.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown by the call: <paramref name="queue"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call: the task of an earlier enqueue of this transaction faulted or was cancelled, or the
    /// transaction's connection is no longer the one it was joined with, because the transaction has ended. Reported
    /// by the task: the driver refused a transaction that has ended and that the call could not tell from its
    /// connection, as Npgsql does after a commit or a rollback; that faulted task closes the transaction to further
    /// enqueues, as any faulted enqueue does.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown by the call: the transaction was disposed, and its driver throws when its connection is read, as Npgsql
    /// does.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the call, with the parameter's name: for a coalescing queue, <paramref name="key"/> is
    /// <see langword="null"/> or a <paramref name="payload"/> is given; for a log or run queue,
    /// <paramref name="payload"/> is <see langword="null"/>; <paramref name="key"/> or <paramref name="scope"/> breaks
    /// the rule of a key; a <paramref name="scope"/> is given for a queue that is not <see cref="WorkQueue.Scoped"/>;
    /// <paramref name="payload"/> breaks its rule. The checks run in this order, after the checks of the transaction
    /// and before the check of <paramref name="delay"/>. After the check of <paramref name="delay"/>, the provider
    /// refuses a transaction whose connection is not one of its database, with the
    /// <see cref="ArgumentException.ParamName"/> <c>transaction</c>. An argument error writes nothing and leaves the
    /// transaction open for further enqueues and for the application's commit.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown by the call: <paramref name="delay"/> is negative or above 3650 days. It writes nothing and leaves the
    /// transaction open.
    /// </exception>
    /// <exception cref="DbException">Reported by the task: the database failed; the driver's exception.</exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task: <paramref name="cancellationToken"/> was cancelled.
    /// </exception>
    public Task<WorkEnqueueResult> EnqueueAsync(
        WorkQueue queue,
        string? key = null,
        string? scope = null,
        string? payload = null,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        CheckTransaction();

        CheckItem(queue, key, scope, payload, delay, index: null);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkEnqueueResult>(cancellationToken);
        }

        // What the store throws by the call wrote nothing: an argument error, such as its ArgumentException for a
        // connection of another database.
        // Like the core's own argument errors it leaves the transaction open; only a task that faulted or was cancelled
        // closes it.
        Task<WorkEnqueueResult> enqueue = _client.Store.EnqueueAsync(
            DbTransaction,
            queue,
            key,
            scope,
            payload,
            delay,
            cancellationToken);

        return RememberAsync(enqueue, queue, delay);
    }

    /// <summary>
    /// Enqueues a batch of items in the transaction, in one command: each exists only if the transaction commits.
    /// </summary>
    /// <param name="requests">
    /// The items, of any queues and shapes, each with the arguments of a single enqueue,
    /// <see cref="EnqueueAsync(WorkQueue, string, string, string, TimeSpan?, CancellationToken)"/>, and checked as it
    /// checks them. At most 1,000; an empty list sends nothing and returns an empty list.
    /// </param>
    /// <param name="cancellationToken">
    /// Ends the wait for the database. A token that is already cancelled gives a cancelled task, and nothing is
    /// written.
    /// </param>
    /// <returns>
    /// One result per request, in the order of <paramref name="requests"/>: the result that its single enqueue would
    /// give if the requests were enqueued one after another in that order, as the single enqueue describes its results.
    /// </returns>
    /// <remarks>
    /// <para>
    /// After its checks the call hands the requests to <see cref="IWorkStore.EnqueueManyAsync"/>, which writes them in
    /// one command on the transaction's connection at the transaction's isolation, and remembers each of their queues,
    /// so that <see cref="WakeAsync"/> arranges one wake per queue after the commit.
    /// </para>
    /// <para>
    /// The effects are those of the single enqueues of the requests in request order: a later request of a coalescing
    /// key changes the item of an earlier one as a second single enqueue would; a log or run key whose item an earlier
    /// request added gives <see cref="WorkEnqueueStatusEnum.KeyActive"/>, and that request's payload is dropped; an item
    /// keeps the scope of the request that added it; a dead coalescing item is revived as a single enqueue revives it.
    /// The ids of new items, and so the order in which they are claimed, need not follow the request order: the
    /// provider writes the rows that may be locked in the order of their queues and keys, among the requests of one
    /// call, so that two batch enqueues of shared keys never wait for each other in a cycle, though on MySQL at
    /// REPEATABLE READ or SERIALIZABLE gap locks can still end one of them as a deadlock victim, which the caller
    /// retries.
    /// </para>
    /// <para>
    /// Every request is checked before anything is written: an invalid request writes nothing and leaves the
    /// transaction open, as an invalid single enqueue does. A database error reaches the caller through the task, as
    /// for a single enqueue, and the transaction is as its database leaves it: rolled back, aborted, or with the failed
    /// statement alone undone, so that the call's other writes stand until the caller rolls the transaction back.
    /// Once the task failed or was cancelled, the transaction takes no more enqueues, and the caller rolls it back and
    /// retries it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown by the call: <paramref name="requests"/> is <see langword="null"/>; or a request, or its queue, is
    /// <see langword="null"/>, with the <see cref="ArgumentException.ParamName"/> <c>requests</c> and a message that
    /// names the request's index.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call, or reported by the task, as by the single enqueue.
    /// </exception>
    /// <exception cref="ObjectDisposedException">Thrown by the call, as by the single enqueue.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: a request breaks a check of the single enqueue, with the
    /// <see cref="ArgumentException.ParamName"/> <c>requests</c> and a message that names the request's index and its
    /// argument. The requests are checked in their order, each by the single enqueue's checks in its order, after the
    /// checks of the list and of the transaction. After the checks of every request, the provider refuses a transaction
    /// whose connection is not one of its database, with the <see cref="ArgumentException.ParamName"/>
    /// <c>transaction</c>. An argument error writes nothing and leaves the transaction open.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown by the call: <paramref name="requests"/> holds more than 1,000 requests; or a request's delay is negative
    /// or above 3650 days, with the <see cref="ArgumentException.ParamName"/> <c>requests</c> and a message that names
    /// the request's index. It writes nothing and leaves the transaction open.
    /// </exception>
    /// <exception cref="DbException">Reported by the task: the database failed; the driver's exception.</exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task: <paramref name="cancellationToken"/> was cancelled.
    /// </exception>
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueAsync(
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);

        if (requests.Count > MaxRequests)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requests),
                requests.Count,
                $"A batch enqueue takes at most {MaxRequests} requests: split a longer list.");
        }

        CheckTransaction();

        // A copy, so that the store gets the requests that were checked even if the caller's list changes later.
        WorkEnqueueRequest[] batch = [.. requests];

        for (int index = 0; index < batch.Length; index++)
        {
            WorkEnqueueRequest? request = batch[index];

            if (request is null)
            {
                throw new ArgumentNullException(nameof(requests), $"Request {index} is null.");
            }

            if (request.Queue is null)
            {
                throw new ArgumentNullException(nameof(requests), $"Request {index} has no queue.");
            }

            CheckItem(request.Queue, request.Key, request.Scope, request.Payload, request.Delay, index);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<WorkEnqueueResult>>(cancellationToken);
        }

        if (batch.Length == 0)
        {
            return Task.FromResult<IReadOnlyList<WorkEnqueueResult>>([]);
        }

        // As for a single enqueue, what the store throws by the call wrote nothing and leaves the transaction open.
        Task<IReadOnlyList<WorkEnqueueResult>> enqueue = _client.Store.EnqueueManyAsync(
            DbTransaction,
            batch,
            cancellationToken);

        return RememberAsync(enqueue, batch);
    }

    /// <summary>
    /// Arranges a wake per queue after the application commits the transaction.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the call. A token already cancelled leaves all queues untouched. A scheduled wake outlives the call.
    /// </param>
    /// <returns>Completes without waiting for future due times. Completion does not confirm delivery of a signal.</returns>
    /// <remarks>
    /// <para>
    /// Call this after committing <see cref="DbTransaction"/>. A queue with an immediate enqueue, a zero delay or
    /// an elapsed delay gets one signal now. For a queue with only future enqueues the client keeps the earliest
    /// wake, without signalling now. A worker that reads the queue can learn the next due time itself.
    /// </para>
    /// <para>
    /// The client estimates a wake from the delay and its clock. Only the database decides when work is due.
    /// If this process exits or a signal is lost, workers rediscover the item at their idle bound.
    /// </para>
    /// <para>
    /// The library cannot tell from the transaction whether it was committed. A call before the commit wakes workers
    /// that do not see the item yet, and the item then waits at most their idle bound. After a rollback the application
    /// does not call it, because it would wake the workers for nothing. After a failed enqueue the application rolls
    /// the transaction back and retries it, as
    /// <see cref="EnqueueAsync(WorkQueue, string, string, string, TimeSpan?, CancellationToken)"/> says, so it does not
    /// call it either.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    /// An immediate signal could not be sent because the client's <see cref="Moltaro.Signals.ISignals"/> was disposed.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task: <paramref name="cancellationToken"/> was cancelled.
    /// </exception>
    public Task WakeAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return SetSignalsAsync(cancellationToken);
    }

    // The checks of the transaction that both enqueues make before the checks of their arguments.
    private void CheckTransaction()
    {
        if (EnqueueFailure is not null)
        {
            throw new InvalidOperationException(
                "An earlier enqueue of this transaction failed: roll the transaction back and retry it.");
        }

        // Another connection than the joined one means that the transaction has ended: Microsoft.Data.SqlClient and
        // MySqlConnector set it to null, and Npgsql may hand a recycled transaction object to a transaction of another
        // connection. Reading the connection of a disposed transaction may throw ObjectDisposedException, as Npgsql
        // does: that is the call's own exception.
        if (!ReferenceEquals(DbTransaction.Connection, Connection))
        {
            throw new InvalidOperationException("The transaction has ended: its connection is not the one it was joined with.");
        }
    }

    // The checks of one item's arguments, in the single enqueue's order. The single enqueue passes no index, and each
    // exception names the argument; the batch enqueue passes the request's index, and each exception names the list,
    // its message the request and the argument.
    private static void CheckItem(WorkQueue queue, string? key, string? scope, string? payload, TimeSpan? delay, int? index)
    {
        if (queue.Shape == WorkShapeEnum.Coalescing)
        {
            if (key is null)
            {
                throw new ArgumentException(
                    MessageStart(index, nameof(key)) + "An item of a coalescing queue has a key.",
                    ParamName(index, nameof(key)));
            }

            if (payload is not null)
            {
                throw new ArgumentException(
                    MessageStart(index, nameof(payload)) + "An item of a coalescing queue carries no payload.",
                    ParamName(index, nameof(payload)));
            }
        }
        else if (payload is null)
        {
            throw new ArgumentException(
                MessageStart(index, nameof(payload))
                + "An item of a log or run queue carries a payload: pass \"\" for an item without data.",
                ParamName(index, nameof(payload)));
        }

        if (key is not null)
        {
            WorkChecks.CheckKeyOrScope(key, ParamName(index, nameof(key)), MessageStart(index, nameof(key)));
        }

        if (scope is not null)
        {
            WorkChecks.CheckKeyOrScope(scope, ParamName(index, nameof(scope)), MessageStart(index, nameof(scope)));

            if (!queue.Scoped)
            {
                throw new ArgumentException(
                    MessageStart(index, nameof(scope)) + $"The queue {queue.Name} is not scoped: its items carry no scope.",
                    ParamName(index, nameof(scope)));
            }
        }

        if (payload is not null)
        {
            WorkChecks.CheckPayload(payload, ParamName(index, nameof(payload)), MessageStart(index, nameof(payload)));
        }

        if (delay is { } wait)
        {
            WorkChecks.CheckDelay(wait, ParamName(index, nameof(delay)), MessageStart(index, nameof(delay)));
        }
    }

    // The ParamName of a check of an item's argument: the argument's own in a single enqueue, the list's in a batch.
    private static string ParamName(int? index, string argument)
    {
        return index is null ? argument : "requests";
    }

    // The start of the message of a check of an item's argument: nothing in a single enqueue, the request and the
    // argument in a batch.
    private static string MessageStart(int? index, string argument)
    {
        return index is null ? "" : $"Request {index}, its {argument}: ";
    }

    // Awaits the store's enqueue; a success remembers the queue for WakeAsync, a failure or a cancellation closes the
    // transaction to further enqueues.
    private async Task<WorkEnqueueResult> RememberAsync(Task<WorkEnqueueResult> enqueue, WorkQueue queue, TimeSpan? delay)
    {
        WorkEnqueueResult result;

        try
        {
            result = await enqueue.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            EnqueueFailure = exception;
            throw;
        }

        Remember(queue, delay, result);

        return result;
    }

    // Awaits the store's batch enqueue, as RememberAsync awaits a single one: a success remembers every queue of the
    // batch.
    private async Task<IReadOnlyList<WorkEnqueueResult>> RememberAsync(
        Task<IReadOnlyList<WorkEnqueueResult>> enqueue,
        WorkEnqueueRequest[] batch)
    {
        IReadOnlyList<WorkEnqueueResult> results;

        try
        {
            results = await enqueue.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            EnqueueFailure = exception;
            throw;
        }

        for (int index = 0; index < batch.Length; index++)
        {
            Remember(batch[index].Queue, batch[index].Delay, results[index]);
        }

        return results;
    }

    // Estimate from the store's answer so the timer does not run ahead of the database.
    // Time spent waiting for the caller to commit counts towards the delay.
    private void Remember(WorkQueue queue, TimeSpan? delay, WorkEnqueueResult result)
    {
        DateTimeOffset at = DateTimeOffset.MinValue;
        if (delay > TimeSpan.Zero)
        {
            TimeSpan remaining = result.UntilDue ?? delay.Value;
            at = _client.TimeProvider.GetUtcNow() + remaining;
        }

        if (!_wakes.TryGetValue(queue.SignalKey, out DateTimeOffset first) || at < first)
        {
            _wakes[queue.SignalKey] = at;
        }
    }

    private async Task SetSignalsAsync(CancellationToken cancellationToken)
    {
        foreach ((string key, DateTimeOffset at) in _wakes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (at == DateTimeOffset.MinValue || !_client.DelayedWakes.Schedule(key, at))
            {
                await _client.Signals.SetAsync(key, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
