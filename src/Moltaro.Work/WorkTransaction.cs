using System.Data.Common;

namespace Moltaro.Work;

/// <summary>
/// A transaction of the application joined by <see cref="WorkClient.Join"/>: items are enqueued in it, and once the
/// application has committed it, <see cref="WakeAsync"/> wakes the workers of its queues.
/// </summary>
/// <remarks>
/// <para>
/// An item enqueued here is written through the transaction's connection, inside the transaction, and exists only if
/// the transaction commits. The library opens no transaction of its own around it.
/// </para>
/// <para>
/// The <see cref="DbTransaction"/> is the application's, from its begin to its commit or rollback: the application
/// commits it or rolls it back, wakes the workers through <see cref="WakeAsync"/> after a commit, and disposes it. The
/// library never commits or rolls it back. ADO.NET reports no commit, so the library cannot wake the workers by
/// itself.
/// </para>
/// <para>
/// A <see cref="WorkTransaction"/> is used by one caller at a time, as its <see cref="DbTransaction"/> is: the caller
/// awaits each call before the next.
/// </para>
/// <para>
/// An argument error and <see cref="InvalidOperationException"/> for a misuse are thrown by the call, before anything
/// happens; a failure of the operation is reported by the returned task.
/// </para>
/// </remarks>
public sealed class WorkTransaction
{
    private readonly IWorkStore _store;

    private readonly DbTransaction _transaction;

    // The names of the queues that a successful enqueue of this transaction reached, whose signals WakeAsync sets once
    // each.
    private readonly HashSet<string> _enqueuedQueues = new(StringComparer.Ordinal);

    // Set once the task of an enqueue faulted or was cancelled: the database may have undone that statement alone, so a
    // commit of the application would keep its write without its item.
    private bool _enqueueFailed;

    internal WorkTransaction(IWorkStore store, DbTransaction transaction)
    {
        _store = store;
        _transaction = transaction;
    }

    /// <summary>
    /// Enqueues an item in the transaction: it exists only if the transaction commits.
    /// </summary>
    /// <param name="queue">The queue of the item.</param>
    /// <param name="key">
    /// The key of the item. Required for a coalescing queue, where it names the object that needs attention; optional
    /// for a log or run queue, where it makes the enqueue idempotent. 1 to 200 characters, no control character and no
    /// unpaired surrogate, not ending with a space; it compares exactly, case included.
    /// </param>
    /// <param name="scope">
    /// The scope of the item, only in a queue that is <see cref="WorkQueue.Scoped"/>: an item is not claimed while
    /// another item of its scope is held. The rule of a key applies.
    /// </param>
    /// <param name="payload">
    /// The data of a log or run item, a string that the application serializes, usually JSON, stored as text. A
    /// coalescing item has none. It contains no U+0000 and no unpaired surrogate, so that every provider stores it.
    /// </param>
    /// <param name="dueAt">
    /// The earliest time the item may be claimed, compared with the database's clock and stored in UTC to the
    /// microsecond, truncated. <see langword="null"/>, or an instant that the database's clock has already passed,
    /// means at once.
    /// </param>
    /// <param name="cancellationToken">
    /// Ends the wait for the database. A token that is already cancelled gives a cancelled task, and nothing is
    /// written.
    /// </param>
    /// <returns>
    /// <see cref="WorkEnqueueStatusEnum.Added"/> with the id of the item that became waiting, or
    /// <see cref="WorkEnqueueStatusEnum.Coalesced"/> with the id of the waiting or held item that absorbed the
    /// enqueue, as the queue's <see cref="WorkShapeEnum"/> says.
    /// </returns>
    /// <remarks>
    /// <para>
    /// After its checks the call hands its arguments unchanged to <see cref="IWorkStore.EnqueueAsync"/>, which runs on
    /// the transaction's connection at the transaction's isolation, and remembers the queue, so that
    /// <see cref="WakeAsync"/> sets its signal after the commit.
    /// </para>
    /// <para>
    /// The provider neither catches nor retries a database error here: the driver's <see cref="DbException"/>, a
    /// serialization failure or a deadlock for example, is reported by the task, and the transaction is as its
    /// database leaves it: rolled back, aborted, or with that statement alone undone. Each provider documents which
    /// errors its enqueue can raise at which isolation. The caller then rolls the transaction back and retries it, as
    /// for any write, and does not call <see cref="WakeAsync"/>. Because the database may have undone that statement
    /// alone, once an enqueue's task failed or was cancelled the transaction takes no more enqueues: a commit would
    /// keep the application's write without its item.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown by the call: <paramref name="queue"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call: the task of an earlier enqueue of this transaction faulted or was cancelled, or the
    /// transaction has ended, by a commit or a rollback, so that its connection is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the call, with the parameter's name: for a coalescing queue, <paramref name="key"/> is
    /// <see langword="null"/> or a <paramref name="payload"/> is given; <paramref name="key"/> or
    /// <paramref name="scope"/> breaks the rule of a key; a <paramref name="scope"/> is given for a queue that is not
    /// <see cref="WorkQueue.Scoped"/>; <paramref name="payload"/> breaks its rule. The checks run in this order. After
    /// them the provider refuses a transaction whose connection is not one of its database, with the
    /// <see cref="ArgumentException.ParamName"/> <c>transaction</c>. An argument error writes nothing and leaves the
    /// transaction open for further enqueues and for the application's commit.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown by the call, after the checks: the provider does not implement the enqueue yet. It writes nothing and
    /// leaves the transaction open.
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
        DateTimeOffset? dueAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        if (_enqueueFailed)
        {
            throw new InvalidOperationException(
                "An earlier enqueue of this transaction failed: roll the transaction back and retry it.");
        }

        if (_transaction.Connection is null)
        {
            throw new InvalidOperationException("The transaction has ended.");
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

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkEnqueueResult>(cancellationToken);
        }

        // What the store throws by the call wrote nothing: an argument error, such as its ArgumentException for a
        // connection of another database, or its NotSupportedException until the sprint that implements the enqueue.
        // Like the core's own argument errors it leaves the transaction open; only a task that faulted or was cancelled
        // closes it.
        Task<WorkEnqueueResult> enqueue = _store.EnqueueAsync(_transaction, queue, key, scope, payload, dueAt, cancellationToken);

        return RememberAsync(enqueue, queue);
    }

    /// <summary>
    /// Wakes the workers after the application committed the transaction: sets the signal of every queue that a
    /// successful enqueue of this transaction reached. Not implemented yet.
    /// </summary>
    /// <param name="cancellationToken">
    /// Ends the wait for the sets. A token that is already cancelled gives a cancelled task, and nothing is set.
    /// </param>
    /// <returns>A task that completes once the signals were set.</returns>
    /// <remarks>
    /// <para>
    /// The application calls it after it committed its <see cref="DbTransaction"/>. It sets the signal of each queue
    /// that a successful enqueue of this transaction reached, once each, on the queue's key in the group
    /// <c>moltaro.work</c>; a transaction with no successful enqueue sets nothing. Once its check passed it reports
    /// nothing about the sets: a set that is lost or fails is covered by the workers, which do a full pass after a
    /// reconnect, and by their idle bound.
    /// </para>
    /// <para>
    /// It is refused while the transaction is still open, so that a worker woken before the commit does not miss the
    /// item and wait out its idle bound. After a rollback the application does not call it, because it would wake the
    /// workers for nothing: once the transaction has ended, the library cannot tell a commit from a rollback. After a
    /// failed enqueue the application rolls the transaction back and retries it, as <see cref="EnqueueAsync"/> says,
    /// so it does not call it either; the call itself does not refuse that case.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call: the transaction is still open, so that its connection is not <see langword="null"/>; the
    /// application commits it first.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown by the call after its check: waking the workers is not implemented yet.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task: <paramref name="cancellationToken"/> was cancelled.
    /// </exception>
    public Task WakeAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction.Connection is not null)
        {
            throw new InvalidOperationException("The transaction is still open: commit it first, then wake the workers.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        throw new NotSupportedException("Waking the workers after a commit is not implemented yet.");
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
        catch
        {
            _enqueueFailed = true;
            throw;
        }

        _enqueuedQueues.Add(queue.Name);

        return result;
    }
}
