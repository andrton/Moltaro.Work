namespace Moltaro.Work;

/// <summary>
/// The application's code for the items of one queue, run by a <see cref="WorkWorker"/> for each item it claims, and
/// for each of its items that becomes dead.
/// </summary>
/// <remarks>
/// <para>
/// A handler may run more than once for an item, for example when the lease of its attempt was lost after its effect.
/// It is written to be idempotent: running it again for the same item does no harm. The library never lets two
/// holders complete the same item, but it does not make the handler's effects exactly-once. In a queue whose
/// <see cref="WorkQueue.HandleInTransaction"/> is on, its writes in <see cref="WorkItem.Transaction"/> commit only
/// together with the outcome of its attempt; its other effects, such as a mail it sends, may happen more than once.
/// </para>
/// <para>
/// The handler reports the outcome of its attempt as a <see cref="WorkHandlerResult"/>:
/// <see cref="WorkHandlerResult.Completed"/>; <see cref="WorkHandlerResult.Retry"/> to ask for another attempt, with a
/// reason or without one; <see cref="WorkHandlerResult.GiveUp"/>, with a reason, when the item cannot succeed, so that
/// it is dead at once; or <see cref="WorkHandlerResult.Defer"/>, with a delay, when the item cannot run yet, so that it
/// is due again after the delay with the attempt given back. An exception it throws is a failure, and so is a
/// <see langword="null"/> result, which the worker records as an <see cref="InvalidOperationException"/> saying that
/// the handler returned no result. The reason kept with a failed attempt is the <see cref="Exception.ToString"/> of
/// its exception. Every reason is written with U+0000 and each unpaired surrogate replaced with U+FFFD, so that every
/// provider stores it, and cut to at most 4000 characters, never inside a surrogate pair. The worker writes the item's
/// outcome after the handler returned; the handler itself writes nothing of the item.
/// </para>
/// <para>
/// Without <see cref="WorkQueue.HandleInTransaction"/> the outcome is written in a transaction of the store's own, and
/// the handler's writes are its own business. With it, the handler writes in the attempt's transaction,
/// <see cref="WorkItem.Transaction"/>, and the worker writes the outcome of a result as that transaction's last
/// statement and commits it, so that the handler's writes in it and the outcome commit together or not at all. A
/// failure, and a write of the outcome that fails, roll the transaction back first, and the failure is written in a
/// transaction of the store's own.
/// </para>
/// <para>
/// The worker may run several handlers at once, one per lane, so one handler object may be called from several
/// threads at once.
/// </para>
/// <para>
/// An item that becomes dead is reported to <see cref="HandleDeadAsync"/>, at least once, whether its handler gave it
/// up or the worker did without running the handler.
/// </para>
/// </remarks>
public interface IWorkHandler
{
    /// <summary>
    /// Runs one attempt of an item.
    /// </summary>
    /// <param name="item">The item, as it was claimed for this attempt.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the worker's stop begins, at the attempt's timeout, <see cref="WorkWorkerOptions.AttemptTimeout"/>,
    /// and when the lease of this attempt is lost: when the fence refuses its heartbeat, or once
    /// <see cref="WorkWorkerOptions.LeaseDuration"/> has passed, by the worker's clock, since the last renewal of the
    /// lease was sent, whatever else the worker is doing then. The token is cancelled at the lease's end by the
    /// worker's clock, as a system timer fires: up to one tick of it early, or a few milliseconds late, when another
    /// worker may already hold the item. The fence, not the token, decides who may write: it refuses this holder's
    /// write once another claim took the item. After a stop began, an attempt that ends with anything but
    /// <see cref="WorkHandlerResult.Completed"/> or <see cref="WorkHandlerResult.Defer"/> is released: the item is
    /// waiting again at once, with the attempts it had before this claim. What becomes of an attempt after its timeout,
    /// the remarks of <see cref="WorkWorker.RunAsync"/> say.
    /// </param>
    /// <returns>The outcome of the attempt.</returns>
    Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken);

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
    /// from its take, ends: a call that stops at its token and runs longer than the lease never completes, and one that
    /// ignores its token may run beside the next taker's call for the same item.
    /// </param>
    /// <returns>A task that completes when the report is done.</returns>
    /// <remarks>
    /// <para>
    /// At least once: it is called again, after the report's lease, until a call completes successfully, also after a
    /// crash of the worker. It is written to be idempotent, like <see cref="HandleAsync"/>. It may come after a requeue
    /// that came meanwhile. It never comes for a coalescing item that its give-up revived, and does not come once the
    /// item was requeued or revived before its report, or deleted by retention.
    /// </para>
    /// <para>
    /// A call that completes successfully is followed by the completion of the report, also one that completes after
    /// the report's lease or after the worker's stop began. The completion deletes the report while it has the fence of
    /// the death it reports, and is refused, writing nothing, when another taker has completed the report already or a
    /// later death of the item replaced it.
    /// </para>
    /// <para>
    /// It runs on a lane of the worker, beside attempts, and may run on several threads at once. An exception or a
    /// <see langword="null"/> task is a failure, raised as <see cref="WorkWorker.Failed"/> with the item.
    /// </para>
    /// <para>
    /// The default does nothing, so every dead item's report completes at once.
    /// </para>
    /// </remarks>
    Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
}
