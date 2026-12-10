namespace Moltaro.Work;

/// <summary>
/// An item as one claim took it: what a handler gets for its attempt.
/// </summary>
/// <remarks>
/// A provider creates it from a row of its table; an application reads it. In a queue whose
/// <see cref="WorkQueue.HandleInTransaction"/> is on, the handler gets a copy that carries the attempt's
/// <see cref="Transaction"/>. It does not change after its constructor, and every member may be called from any thread
/// at any time.
/// </remarks>
public sealed class WorkItem
{
    /// <summary>
    /// Creates an item as a claim took it.
    /// </summary>
    /// <param name="queue">The queue of the item.</param>
    /// <param name="id">The id the database assigned to the item; at least 1.</param>
    /// <param name="key">The key of the item, or <see langword="null"/>.</param>
    /// <param name="scope">The scope of the item, or <see langword="null"/>.</param>
    /// <param name="payload">
    /// The payload of a log or run item, never <see langword="null"/> for one: an item without data has <c>""</c>.
    /// <see langword="null"/> for a coalescing item.
    /// </param>
    /// <param name="attempt">The number of this attempt; at least 1.</param>
    /// <param name="transaction">
    /// The attempt's transaction, which <see cref="Transaction"/> returns; <see langword="null"/> by default. A provider
    /// passes none, the worker passes the attempt's, and an application may pass one of its own to test its handler.
    /// Not checked.
    /// </param>
    /// <remarks>
    /// Nothing else is checked, because a provider creates it from a row that the enqueue checked.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="id"/> or <paramref name="attempt"/> is below 1.</exception>
    public WorkItem(
        WorkQueue queue,
        long id,
        string? key,
        string? scope,
        string? payload,
        int attempt,
        WorkTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(id, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        Queue = queue;
        Id = id;
        Key = key;
        Scope = scope;
        Payload = payload;
        Attempt = attempt;
        Transaction = transaction;
    }

    /// <summary>
    /// The queue of the item.
    /// </summary>
    public WorkQueue Queue { get; }

    /// <summary>
    /// The id of the item, assigned by the database when the item was added; the same in every attempt.
    /// </summary>
    public long Id { get; }

    /// <summary>
    /// The key of the item: always present for a coalescing item, where it names the object to look at;
    /// <see langword="null"/> for a log or run item enqueued without one.
    /// </summary>
    public string? Key { get; }

    /// <summary>
    /// The scope of the item, or <see langword="null"/> when it has none.
    /// </summary>
    public string? Scope { get; }

    /// <summary>
    /// The payload of a log or run item, as the application enqueued it, never <see langword="null"/> for one: an item
    /// without data has <c>""</c>. Always <see langword="null"/> for a coalescing item.
    /// </summary>
    public string? Payload { get; }

    /// <summary>
    /// The number of this attempt, 1 for the first. Every claim counts, also one whose lease was lost, except a claim
    /// that a worker gave back: by a release when it stopped, or when a heartbeat refused the claim of another item of
    /// the same batch of an <see cref="IWorkBatchHandler"/>, or by a <see cref="WorkHandlerResult.Defer"/> of the
    /// handler, so the claim after a defer has the number of the attempt that deferred. The count starts again from
    /// zero when the item is revived, requeued, or made waiting again by an enqueue while it was held.
    /// </summary>
    public int Attempt { get; }

    /// <summary>
    /// The transaction of this attempt, in a queue whose <see cref="WorkQueue.HandleInTransaction"/> is on: open, at
    /// READ COMMITTED, on a connection of the store's own. <see langword="null"/> in a queue without the option, and in
    /// an item that no handler got for an attempt, such as that of <see cref="WorkWorker.AttemptEnded"/>, of
    /// <see cref="IWorkHandler.HandleDeadAsync"/> or of <see cref="IWorkBatchHandler.HandleDeadAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler writes in it through <see cref="WorkTransaction.Connection"/> and
    /// <see cref="WorkTransaction.DbTransaction"/>, and enqueues through it, last. The worker writes the attempt's
    /// outcome in it after the handler returned, as its last statement, and commits it: the handler's writes in it
    /// commit only together with the outcome of its attempt.
    /// </para>
    /// <para>
    /// The handler never ends it: no commit, rollback or dispose, and, on MySQL, no statement that commits implicitly,
    /// such as DDL or <c>LOCK TABLES</c>; on SQL Server it sends no nested <c>BEGIN TRANSACTION</c> either. After a
    /// database error of its own statements, such as a deadlock, it throws and writes nothing more: once the
    /// transaction has ended, a later write would commit on its own, outside the fence. On PostgreSQL and SQL Server it
    /// may instead recover through a savepoint of its own from an error that left the transaction open, while a
    /// deadlock on MySQL, and on SQL Server a deadlock, an error that aborts the batch and rolls the transaction back,
    /// such as a conversion error, or any error under <c>SET XACT_ABORT ON</c>, has already rolled the whole
    /// transaction back, so that no savepoint recovers from it. It does not change its isolation, use it after its
    /// <see cref="IWorkHandler.HandleAsync"/> has returned, or call <see cref="WorkTransaction.WakeAsync"/>: the worker
    /// wakes the queues enqueued into after its commit.
    /// </para>
    /// </remarks>
    public WorkTransaction? Transaction { get; }
}
