namespace Moltaro.Work;

/// <summary>
/// The data of <see cref="WorkWorker.AttemptEnded"/>: one attempt of an item, and how it ended.
/// </summary>
/// <remarks>
/// It does not change after it was raised, and every member may be called from any thread at any time.
/// </remarks>
public sealed class WorkAttemptEndedEventArgs : EventArgs
{
    internal WorkAttemptEndedEventArgs(
        WorkItem item,
        WorkAttemptOutcomeEnum outcome,
        string? reason,
        Exception? exception,
        TimeSpan? delay)
    {
        Item = item;
        Outcome = outcome;
        Reason = reason;
        Exception = exception;
        Delay = delay;
    }

    /// <summary>
    /// The item as it was claimed for the attempt; its <see cref="WorkItem.Attempt"/> is the number of the attempt.
    /// </summary>
    public WorkItem Item { get; }

    /// <summary>
    /// How the attempt ended.
    /// </summary>
    public WorkAttemptOutcomeEnum Outcome { get; }

    /// <summary>
    /// The reason that the worker wrote with a retry or a give-up, as the item keeps it, at most 4000 characters;
    /// <see langword="null"/> for every other outcome, <see cref="WorkAttemptOutcomeEnum.Deferred"/> included, because
    /// a defer writes no reason.
    /// </summary>
    public string? Reason { get; }

    /// <summary>
    /// Why the attempt failed, or <see langword="null"/> when the handler returned a result: what the handler threw;
    /// for a <see langword="null"/> result, an <see cref="InvalidOperationException"/> saying that the handler returned
    /// no result; and for a failure after the attempt's timeout, a <see cref="TimeoutException"/> whose message names
    /// <c>AttemptTimeout</c>, as the remarks of <see cref="WorkWorker.RunAsync"/> say. In a queue whose
    /// <see cref="WorkQueue.HandleInTransaction"/> is on, it is also set though the handler returned a result: the
    /// exception of the outcome's write in the handler's transaction that failed, or an
    /// <see cref="InvalidOperationException"/> saying that an enqueue in that transaction failed, with the enqueue's
    /// exception as its inner one; and, before the handler ran, the exception of the transaction's begin that failed.
    /// It is <see langword="null"/> too for a claim beyond the queue's attempt limit, which the worker gives up
    /// without running the handler.
    /// </summary>
    public Exception? Exception { get; }

    // The delay that the attempt wrote, counted from the database's now: the backoff of a retry, the handler's delay of
    // a defer; null for every other outcome. The worker's wait reads it, so that the delay is computed once, by the
    // attempt that writes it.
    internal TimeSpan? Delay { get; }
}
