namespace Moltaro.Work;

/// <summary>
/// The application's code for the items of one queue, run by a <see cref="WorkWorker"/> for each item it claims.
/// </summary>
/// <remarks>
/// <para>
/// A handler may run more than once for an item, for example when the lease of its attempt was lost after its effect.
/// It is written to be idempotent: running it again for the same item does no harm. The library never lets two
/// holders complete the same item, but it does not make the handler's effects exactly-once.
/// </para>
/// <para>
/// The handler reports the outcome of its attempt as a <see cref="WorkHandlerResult"/>:
/// <see cref="WorkHandlerResult.Completed"/>; <see cref="WorkHandlerResult.Retry"/> to ask for another attempt, with a
/// reason or without one; or <see cref="WorkHandlerResult.GiveUp"/>, with a reason, when the item cannot succeed, so
/// that it is dead at once. An exception it throws is a failure, and so is a <see langword="null"/> result, which the
/// worker records as an <see cref="InvalidOperationException"/> saying that the handler returned no result. The
/// reason kept with a failed attempt is the <see cref="Exception.ToString"/> of its exception. Every reason is cut to
/// at most 4000 characters, never inside a surrogate pair. The worker writes the item's outcome after the handler returned; the
/// handler itself writes nothing of the item. Until the worker writes the outcomes other than
/// <see cref="WorkHandlerResult.Completed"/>, such an outcome leaves the item to its lease, as the "Not implemented
/// yet" remarks of <see cref="WorkWorker.RunAsync"/> say.
/// </para>
/// <para>
/// The worker may run several handlers at once, one per lane, so one handler object may be called from several
/// threads at once.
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
    /// lease was sent, whatever else the worker is doing then. The token is cancelled when the lease's end is reached
    /// by the worker's clock; a system timer can fire a few milliseconds late, so another worker may already hold the
    /// item, and the fence then refuses this holder's write. After a stop began, an attempt that ends with anything
    /// but <see cref="WorkHandlerResult.Completed"/> is released: the item is waiting again at once, with the attempts
    /// it had before this claim; until the worker writes that release, the "Not implemented yet" remarks of
    /// <see cref="WorkWorker.RunAsync"/> apply. What becomes of an attempt after its timeout, the remarks of
    /// <see cref="WorkWorker.RunAsync"/> say.
    /// When another claim took the item after the lease was lost, the worker's write of the outcome is refused, because
    /// the item has a new holder.
    /// </param>
    /// <returns>The outcome of the attempt.</returns>
    Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken);
}
