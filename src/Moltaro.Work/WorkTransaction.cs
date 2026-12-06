using System.Data.Common;

namespace Moltaro.Work;

/// <summary>
/// A transaction joined by <see cref="WorkClient.Join"/>: items are enqueued in it, and once it has committed,
/// <see cref="WakeAsync"/> wakes the workers of its queues.
/// </summary>
/// <remarks>
/// <para>
/// An item enqueued here is written through the transaction's connection, inside the transaction, and exists only if
/// the transaction commits. The library opens no transaction of its own around it.
/// </para>
/// <para>
/// A transaction that the application joined is the application's, from its begin to its commit or rollback: the
/// application commits it or rolls it back, wakes the workers through <see cref="WakeAsync"/> after a commit, and
/// disposes it. The library never commits or rolls back a transaction that the application began. ADO.NET reports no
/// commit, so the library cannot wake the workers by itself. The application joins an ADO.NET
/// <see cref="System.Data.Common.DbTransaction"/>; an ambient <see cref="System.Transactions.TransactionScope"/> is not
/// supported.
/// </para>
/// <para>
/// The transaction of an attempt is the library's: <see cref="WorkItem.Transaction"/> gives it to the handler in a
/// queue whose <see cref="WorkQueue.HandleInTransaction"/> is on. The worker begins and joins it, commits it with the
/// outcome of the attempt or rolls it back, and after its commit wakes the workers of the queues that the handler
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
/// happens, except a transaction that has ended and that only its driver refuses, as <see cref="EnqueueAsync"/> says;
/// a failure of the operation is reported by the returned task.
/// </para>
/// </remarks>
public sealed class WorkTransaction
{
    // The client that joined the transaction: its store enqueues, its signals wake the workers.
    private readonly WorkClient _client;

    // The signal keys of the queues that a successful enqueue of this transaction reached, which WakeAsync sets once
    // each.
    private readonly HashSet<string> _signalKeys = new(StringComparer.Ordinal);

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
    /// <see cref="WakeAsync"/> sets its signal after the commit.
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

        if (queue.Shape == WorkShapeEnum.Coalescing)
        {
            if (key is null)
            {
                throw new ArgumentException("An item of a coalescing queue has a key.", nameof(key));
            }

            if (payload is not null)
            {
                throw new ArgumentException("An item of a coalescing queue carries no payload.", nameof(payload));
            }
        }
        else if (payload is null)
        {
            throw new ArgumentException(
                "An item of a log or run queue carries a payload: pass \"\" for an item without data.",
                nameof(payload));
        }

        if (key is not null)
        {
            WorkChecks.CheckKeyOrScope(key, nameof(key));
        }

        if (scope is not null)
        {
            WorkChecks.CheckKeyOrScope(scope, nameof(scope));

            if (!queue.Scoped)
            {
                throw new ArgumentException($"The queue {queue.Name} is not scoped: its items carry no scope.", nameof(scope));
            }
        }

        if (payload is not null)
        {
            WorkChecks.CheckPayload(payload, nameof(payload));
        }

        if (delay is { } wait)
        {
            WorkChecks.CheckDelay(wait, nameof(delay));
        }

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

        return RememberAsync(enqueue, queue);
    }

    /// <summary>
    /// Wakes the workers after the application committed the transaction: sets the signal of every queue that a
    /// successful enqueue of this transaction reached.
    /// </summary>
    /// <param name="cancellationToken">
    /// Ends the wait for the sets. A token that is already cancelled gives a cancelled task, and nothing is set.
    /// </param>
    /// <returns>A task that completes once the sets were made.</returns>
    /// <remarks>
    /// <para>
    /// The application calls it after it committed its <see cref="DbTransaction"/>. It sets the signal of each queue
    /// that a successful enqueue of this transaction reached, once each, on the queue's key in the group
    /// <c>moltaro.work</c>; a transaction with no successful enqueue sets nothing. It reports nothing about the sets: a
    /// set that is lost or fails is covered by the workers, which do a full pass after a reconnect, and by their idle
    /// bound.
    /// </para>
    /// <para>
    /// The library cannot tell from the transaction whether it was committed. A call before the commit wakes workers
    /// that do not see the item yet, and the item then waits at most their idle bound. After a rollback the application
    /// does not call it, because it would wake the workers for nothing. After a failed enqueue the application rolls
    /// the transaction back and retries it, as <see cref="EnqueueAsync"/> says, so it does not call it either.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    /// Reported by the task: the <see cref="Moltaro.Signals.ISignals"/> of the client was disposed; the keys not set yet
    /// are not set.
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

    // Awaits the store's enqueue; a success remembers the queue for WakeAsync, a failure or a cancellation closes the
    // transaction to further enqueues.
    private async Task<WorkEnqueueResult> RememberAsync(Task<WorkEnqueueResult> enqueue, WorkQueue queue)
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

        _signalKeys.Add(queue.SignalKey);

        return result;
    }

    // Sets each queue's key once, one after the other. The result of a set is not read: a set that the host did not
    // confirm is covered by the workers' pass after a reconnect and by their idle bound.
    private async Task SetSignalsAsync(CancellationToken cancellationToken)
    {
        foreach (string signalKey in _signalKeys)
        {
            await _client.Signals.SetAsync(signalKey, cancellationToken).ConfigureAwait(false);
        }
    }
}
