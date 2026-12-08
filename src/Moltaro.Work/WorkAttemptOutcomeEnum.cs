namespace Moltaro.Work;

/// <summary>
/// How an attempt of an item ended, as <see cref="WorkWorker.AttemptEnded"/> reports it. The value 0 is never
/// reported.
/// </summary>
public enum WorkAttemptOutcomeEnum
{
    /// <summary>
    /// The worker completed the item, as the queue's <see cref="WorkShapeEnum"/> says for a success.
    /// </summary>
    Completed = 1,

    /// <summary>
    /// The attempt failed, or the handler asked for a retry, and the item is due again after the queue's backoff.
    /// </summary>
    Retried = 2,

    /// <summary>
    /// The item was given up and is dead, with its reason: the attempt failed, or asked for a retry, at the queue's
    /// attempt limit; the handler gave the item up; or the claim was beyond the attempt limit, because the lease of the
    /// attempt before it ended without an outcome, and the worker gave the item up without running the handler.
    /// </summary>
    /// <remarks>
    /// A coalescing item that an enqueue marked to run again while it was held is revived at once, as
    /// <see cref="IWorkStore.GiveUpAsync"/> says; its outcome is still <see cref="Dead"/>.
    /// </remarks>
    Dead = 3,

    /// <summary>
    /// A stop of the worker ended the attempt, or, in a batch of an <see cref="IWorkBatchHandler"/>, a heartbeat that
    /// refused the claim of another item of the batch before the attempt's timeout, and the worker released the item:
    /// it is waiting again at once, with the attempt given back.
    /// </summary>
    Released = 4,

    /// <summary>
    /// The fence refused the worker's write of the outcome: the lease of the attempt was lost, and the item has a new
    /// holder. Nothing was written.
    /// </summary>
    Refused = 5,

    /// <summary>
    /// The handler deferred the item: it is waiting again after its delay, with the attempt given back, as
    /// <see cref="WorkHandlerResult.Defer"/> says.
    /// </summary>
    Deferred = 6,
}
