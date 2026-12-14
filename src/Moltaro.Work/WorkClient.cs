using System.Data.Common;
using Moltaro.Signals;

namespace Moltaro.Work;

/// <summary>
/// The library as an application uses it: joins the application's transactions to enqueue items in them, wakes the
/// workers of a queue, and puts dead items back.
/// </summary>
/// <remarks>
/// <para>
/// One client serves the whole application: it holds the provider's store and the <see cref="ISignals"/> through
/// which <see cref="WorkTransaction.WakeAsync"/> wakes the workers after a commit and <see cref="WakeAsync"/> wakes
/// them without an enqueue. It owns neither of them; whoever created them disposes them. The workers of the
/// application are created over the same client.
/// </para>
/// <para>
/// Every member may be called from any thread at any time. An argument error is thrown by the call, before anything
/// happens; a failure of the operation is reported by the returned task.
/// </para>
/// </remarks>
public sealed class WorkClient
{
    /// <summary>
    /// Creates a client over a store, a signals client or host, and the clock of its workers and delayed wakes.
    /// </summary>
    /// <param name="store">The store of the provider of the application's database.</param>
    /// <param name="signals">
    /// The Moltaro.Signals client or in-process host through which <see cref="WorkTransaction.WakeAsync"/> arranges
    /// wakes for the queues of a committed transaction, <see cref="RequeueAsync"/> the signal of a requeued item's
    /// queue and <see cref="WakeAsync"/> the signal of a queue without an enqueue, and workers wait for them.
    /// </param>
    /// <param name="timeProvider">
    /// The clock for delayed wakes and for the timers of the client's workers: their heartbeats, their failure delays and the deadlines of
    /// their waits. <see langword="null"/> means <see cref="TimeProvider.System"/>, which is also the default clock of
    /// <see cref="SignalHost"/> and <see cref="SignalClient"/>.
    /// </param>
    /// <remarks>
    /// The clock has to be the one of <paramref name="signals"/>. A worker passes the deadline of each wait to its
    /// subscription as an instant: it adds the durations that the database computed, from the database's now to the
    /// next claimable time and to the next expiry, to the now of this clock, and the subscription compares that
    /// instant with the clock of the object that created it. A duration compares no two clocks, so due times and lease
    /// ends stay the database's; the error is the drift of one clock during one wait. In production both are
    /// <see cref="TimeProvider.System"/>; tests give both the same fake clock. The client cannot check it, because an
    /// <see cref="ISignals"/> does not expose its clock. Every worker of the client uses this one clock.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="signals"/> is <see langword="null"/>.</exception>
    public WorkClient(IWorkStore store, ISignals signals, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(signals);

        Store = store;
        Signals = signals;
        TimeProvider = timeProvider ?? TimeProvider.System;
        DelayedWakes = new DelayedWakes(signals, TimeProvider);
    }

    internal DelayedWakes DelayedWakes { get; }

    // The store every enqueue, requeue and worker of this client goes through.
    internal IWorkStore Store { get; }

    // The signals that wakes and requeues set and that workers wait for.
    internal ISignals Signals { get; }

    // The clock of the timers of every worker of this client; the clock of Signals.
    internal TimeProvider TimeProvider { get; }

    /// <summary>
    /// Joins a transaction of the application, so that items are enqueued in it and, once the application committed
    /// it, a wake is arranged for each queue.
    /// </summary>
    /// <param name="transaction">
    /// The application's open transaction, on a connection of the store's database. It stays the application's: the
    /// application commits it or rolls it back, and disposes it; the library does neither.
    /// </param>
    /// <returns>A new <see cref="WorkTransaction"/> over <paramref name="transaction"/>, returned at once.</returns>
    /// <remarks>
    /// <para>
    /// It reads the transaction's <see cref="DbTransaction.Connection"/> once and remembers it, so that an enqueue
    /// after the transaction ended is refused, as
    /// <see cref="WorkTransaction.EnqueueAsync(WorkQueue, string, string, string, TimeSpan?, CancellationToken)"/> says;
    /// it changes nothing.
    /// Each call returns a new object.
    /// </para>
    /// <para>
    /// An application joins a transaction once, where it begins the transaction, and passes the
    /// <see cref="WorkTransaction"/> along with the <see cref="DbTransaction"/> to the code that writes and enqueues in
    /// it; where it commits the transaction, it calls <see cref="WorkTransaction.WakeAsync"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The <see cref="DbTransaction.Connection"/> of <paramref name="transaction"/> is <see langword="null"/>, because
    /// the transaction has ended.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// <paramref name="transaction"/> was disposed, and its driver throws when its connection is read, as Npgsql does.
    /// </exception>
    public WorkTransaction Join(DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        DbConnection? connection = transaction.Connection;

        if (connection is null)
        {
            throw new ArgumentException("The transaction has ended: it has no connection.", nameof(transaction));
        }

        return new WorkTransaction(this, transaction, connection);
    }

    /// <summary>
    /// Wakes the workers of a queue without an enqueue: sets the queue's signal, as
    /// <see cref="WorkTransaction.WakeAsync"/> does for immediate work.
    /// </summary>
    /// <param name="queue">The queue whose workers are woken.</param>
    /// <param name="cancellationToken">
    /// Ends the wait for the host's answer. A token that is already cancelled gives a cancelled task, and nothing is
    /// set; a token cancelled later may cancel the task after the set reached the host.
    /// </param>
    /// <returns>
    /// The <see cref="SignalSetResult"/> of the set: <see cref="SignalSetStatusEnum.Applied"/> with
    /// <see cref="SignalSetResult.Groups"/>, the number of live groups on the queue's key and its ancestors, 1 or more
    /// while a worker of the queue listens anywhere in the deployment, and 0 while none does, unless a member of the
    /// application's own is on the key or its ancestors; or
    /// <see cref="SignalSetStatusEnum.Unavailable"/> when the host did not confirm the set: the client was not
    /// connected, or its connection was lost before the host's answer, when the set may have taken effect.
    /// </returns>
    /// <remarks>
    /// <para>
    /// It sets the queue's signal on the key and in the group that <see cref="WorkTransaction.WakeAsync"/> sets for
    /// immediate work, as the remarks of <see cref="WorkQueue"/> say, so that one waiting worker of the queue, in any
    /// process that reaches the same signal host, takes what is claimable, or the signal stays pending for the next
    /// that waits.
    /// </para>
    /// <para>
    /// Idempotent: a set while the signal is pending does nothing, so a second call, or one for a queue without work,
    /// costs at most one claim of one worker. No transaction and no enqueue: it sends no statement to the
    /// database.
    /// </para>
    /// <para>
    /// It never waits for a connection: on a signal client that is not connected it completes at once with
    /// <see cref="SignalSetStatusEnum.Unavailable"/>, and the set never reaches the host later; on a connected client
    /// it waits for the host's answer, at most the client's <see cref="SignalClientOptions.DeadPeerTimeout"/>; on the
    /// in-process side of a host it completes at once.
    /// </para>
    /// <para>
    /// It is for work that a process which could not wake has committed, and to wake the queues again once the
    /// application's signal client is connected again.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown by the call: <paramref name="queue"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task: <paramref name="cancellationToken"/> was cancelled, a token already cancelled setting
    /// nothing and a later one perhaps after the set reached the host.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Reported by the task: the client's <see cref="ISignals"/> was disposed, before the set or while it waited for
    /// the host's answer.
    /// </exception>
    public Task<SignalSetResult> WakeAsync(WorkQueue queue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        return SetSignalAsync(queue, cancellationToken);
    }

    /// <summary>
    /// Puts a dead item back: it is waiting at once, with its attempts counted from zero.
    /// </summary>
    /// <param name="queue">The queue of the item.</param>
    /// <param name="itemId">The id of the dead item.</param>
    /// <param name="cancellationToken">
    /// Ends the wait for the database. A token that is already cancelled gives a cancelled task, and nothing is
    /// written. Once the requeue has committed, the task completes even if the token is cancelled.
    /// </param>
    /// <returns>
    /// <see cref="WorkRequeueStatusEnum.Requeued"/> when the item was dead and is waiting again;
    /// <see cref="WorkRequeueStatusEnum.NotDead"/> when the queue has no dead item with that id, and nothing was
    /// written; <see cref="WorkRequeueStatusEnum.KeyActive"/> when the dead item is a log or run item whose key now
    /// belongs to an active item, and nothing was written.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The item keeps its last reason until its next failure. The requeue runs on the store's own connection, in a
    /// transaction of its own, and only after that transaction committed it sets the queue's signal, so that a worker
    /// takes the item. A requeue is refused with a status of its own, never with the database's unique violation, also
    /// when an item with the same key is enqueued at the same moment.
    /// </para>
    /// <para>
    /// A set of the signal that is lost or fails is not reported: the workers' idle bound covers it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown by the call: <paramref name="queue"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown by the call: <paramref name="itemId"/> is below 1.</exception>
    /// <exception cref="DbException">Reported by the task: the database failed; the driver's exception.</exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task: <paramref name="cancellationToken"/> was cancelled before the requeue committed.
    /// </exception>
    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(itemId, 1);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WorkRequeueStatusEnum>(cancellationToken);
        }

        return RequeueAndWakeAsync(queue, itemId, cancellationToken);
    }

    // An async method, so that every failure of the set, ObjectDisposedException included, which the signals throw by
    // the call, is reported by the task. A token that is already cancelled gives a cancelled task of the signals, and
    // nothing is set.
    private async Task<SignalSetResult> SetSignalAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return await Signals.SetAsync(queue.SignalKey, cancellationToken).ConfigureAwait(false);
    }

    // The store's requeue completes with its status once its transaction committed, also when the token was cancelled
    // meanwhile; the set that follows takes no token, so that such a requeue completes too.
    private async Task<WorkRequeueStatusEnum> RequeueAndWakeAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        WorkRequeueStatusEnum status = await Store.RequeueAsync(queue, itemId, cancellationToken).ConfigureAwait(false);

        if (status != WorkRequeueStatusEnum.Requeued)
        {
            return status;
        }

        try
        {
            await Signals.SetAsync(queue.SignalKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The requeue has committed, so its status is the result; the workers' idle bound covers the set.
        }

        return status;
    }
}
