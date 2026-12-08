namespace Moltaro.Work;

/// <summary>
/// The application's code for the items of one queue, run by a <see cref="WorkWorker"/> for a batch of the items it
/// claims at a time, and for each of its items that becomes dead.
/// </summary>
/// <remarks>
/// <para>
/// A batch is up to <see cref="WorkWorkerOptions.BatchSize"/> items of one claim, in the claim's order, handed to one
/// call. The worker never waits to fill a batch: a batch holds what was claimable together, so it is full only when
/// that many items were due at once, as in a backlog, after one transaction enqueued them, or when their enqueues
/// delayed them to one instant. Each item keeps its own lease, fence and result, and the worker writes the outcomes of
/// a batch in one command, each with its claim's fence, so that a holder whose lease of one item was reclaimed
/// changes nothing of that item and still writes the others. The worker may run several batches at once, one per
/// lane, so one handler object may be called from several threads at once.
/// </para>
/// <para>
/// The handler returns one <see cref="WorkHandlerResult"/> per item, in the items' order, and each is written as it
/// would be for the item alone: <see cref="WorkHandlerResult.Completed"/>, <see cref="WorkHandlerResult.Retry"/>,
/// <see cref="WorkHandlerResult.GiveUp"/> or <see cref="WorkHandlerResult.Defer"/>, as <see cref="IWorkHandler"/>
/// describes them. An exception it throws, a <see langword="null"/> list, a list of another length than the batch, and
/// a <see langword="null"/> element fail every item of the batch, each as the failure of a single attempt: a retry
/// after the queue's backoff for its own attempt, or a give-up at the attempt limit. The library cannot tell which item
/// a throw belongs to. Items that fail together share a backoff where their attempts match and may die together, so a
/// handler isolates a bad item by returning a result for each item, such as a retry for the bad one and a completion
/// for the others.
/// </para>
/// <para>
/// A handler may run more than once for an item, for example when a lease was lost after its effect, so it is written
/// to be idempotent, as <see cref="IWorkHandler"/> says. A worker that dies holding a batch leaves each of its items to
/// its lease, and each item's attempt counts. An item claimed beyond the queue's attempt limit, after an attempt whose
/// lease ended without an outcome, is given up without the handler, in the outcome command of its batch; a batch with
/// no other item calls no handler.
/// </para>
/// <para>
/// A queue whose <see cref="WorkQueue.HandleInTransaction"/> is on has no batch handler: the constructor of
/// <see cref="WorkWorker"/> refuses it, because the outcome of each item of such a queue commits with the writes of its
/// own transaction.
/// </para>
/// <para>
/// An item that becomes dead is reported to <see cref="HandleDeadAsync"/>, one item at a time and at least once,
/// whether its handler gave it up or the worker did without running the handler.
/// </para>
/// </remarks>
public interface IWorkBatchHandler
{
    /// <summary>
    /// Runs one attempt of each item of a batch.
    /// </summary>
    /// <param name="items">
    /// The items of the batch, as they were claimed for this attempt, in the claim's order: at least 1 and at most
    /// <see cref="WorkWorkerOptions.BatchSize"/>. Each has its own <see cref="WorkItem.Attempt"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancelled when the worker's stop begins, at the attempt's timeout, <see cref="WorkWorkerOptions.AttemptTimeout"/>,
    /// which bounds the whole call, and when the lease of any item of the batch ends: when the fence refuses its
    /// heartbeat, or once <see cref="WorkWorkerOptions.LeaseDuration"/> has passed, by the worker's clock, since the last
    /// renewal of that lease was sent, whatever else the worker is doing then. The fence, not the token, decides who may
    /// write: it refuses the write of an item that another claim took, and the other items are still written. After a
    /// stop began, and after a heartbeat refused the claim of an item of the batch before the timeout, a result other
    /// than <see cref="WorkHandlerResult.Completed"/> or <see cref="WorkHandlerResult.Defer"/> is released: the item is
    /// waiting again at once, with the attempts it had before this claim, except, after a refusal, an item whose own
    /// lease had ended, whose result counts. What becomes of a batch after its timeout or after a lease of one of its
    /// items ended, the remarks of <see cref="WorkWorker.RunAsync"/> say.
    /// </param>
    /// <returns>
    /// One result per item of <paramref name="items"/>, in its order. A <see langword="null"/> list, a list of another
    /// length or a <see langword="null"/> element fails every item, as a throw does.
    /// </returns>
    Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(IReadOnlyList<WorkItem> items, CancellationToken cancellationToken);

    /// <summary>
    /// Reports a dead item: called for every item of the queue that becomes dead, given up by the handler, at the
    /// attempt limit, or at a claim beyond it after a lost lease, without the handler.
    /// </summary>
    /// <param name="item">
    /// The item as its last claim took it. For an item dead at a claim beyond the attempt limit, its
    /// <see cref="WorkItem.Attempt"/> is that claim's number, the attempt limit plus one, and the handler did not run
    /// for it.
    /// </param>
    /// <param name="reason">The reason the item was given up with, as the item keeps it.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the worker's stop begins, and when the report's lease, <see cref="WorkWorkerOptions.LeaseDuration"/>
    /// from its take, ends, as for <see cref="IWorkHandler.HandleDeadAsync"/>.
    /// </param>
    /// <returns>A task that completes when the report is done.</returns>
    /// <remarks>
    /// <para>
    /// It is called as <see cref="IWorkHandler.HandleDeadAsync"/> is, with the same guarantees: one dead item at a time,
    /// on a lane of the worker of its own, at least once, and followed by the completion of the report after a call
    /// that completes successfully. An exception or a <see langword="null"/> task is a failure, raised as
    /// <see cref="WorkWorker.Failed"/> with the item.
    /// </para>
    /// <para>
    /// The default does nothing, so every dead item's report completes at once.
    /// </para>
    /// </remarks>
    Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
}
