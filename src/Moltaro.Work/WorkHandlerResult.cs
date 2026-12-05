namespace Moltaro.Work;

/// <summary>
/// What a handler reports about the attempt it ran: the item is completed, retried, or given up, with a reason, or
/// deferred.
/// </summary>
/// <remarks>
/// <para>
/// A handler returns <see cref="Completed"/>, <see cref="Retry"/>, <see cref="GiveUp"/> or <see cref="Defer"/>. An
/// exception it throws is a failure, and so is a <see langword="null"/> result. <see cref="Kind"/>,
/// <see cref="Reason"/> and <see cref="Delay"/> are there so that an application can test its own handlers.
/// </para>
/// <para>
/// A reason is kept with the item, so that a dead item and the history of a run say why. It is not empty and contains
/// no U+0000 and no unpaired surrogate, the rule of a payload, so that every provider stores it. A reason longer than
/// 4000 characters is kept whole here: the worker cuts it to 4000 when it writes it, never inside a surrogate pair, as
/// it cuts the text of an exception.
/// </para>
/// <para>
/// A result does not change after it was created, and every member may be called from any thread at any time.
/// </para>
/// </remarks>
public sealed class WorkHandlerResult
{
    private WorkHandlerResult(WorkHandlerResultEnum kind, string? reason, TimeSpan? delay = null)
    {
        Kind = kind;
        Reason = reason;
        Delay = delay;
    }

    /// <summary>
    /// The work of the item is done: the worker completes the item, as the queue's <see cref="WorkShapeEnum"/> says for
    /// a success. One shared instance.
    /// </summary>
    public static WorkHandlerResult Completed { get; } = new(WorkHandlerResultEnum.Completed, reason: null);

    /// <summary>
    /// Whether the handler completed the item, asks for a retry, gives the item up or defers it.
    /// </summary>
    public WorkHandlerResultEnum Kind { get; }

    /// <summary>
    /// The reason of a retry or a give-up, as the handler gave it; <see langword="null"/> for <see cref="Completed"/>,
    /// for a <see cref="Defer"/> and for a <see cref="Retry"/> without a reason.
    /// </summary>
    public string? Reason { get; }

    /// <summary>
    /// The delay of a <see cref="Defer"/>; <see langword="null"/> for the other results.
    /// </summary>
    public TimeSpan? Delay { get; }

    /// <summary>
    /// Asks for another attempt. As a failure does, the attempt counts: the item is due again after the queue's
    /// backoff, or dead once the queue's attempt limit is reached, with the reason.
    /// </summary>
    /// <param name="reason">
    /// The reason kept with the item; <see langword="null"/> keeps a fixed sentence saying that the handler asked for a
    /// retry. The rule of the remarks of <see cref="WorkHandlerResult"/> applies.
    /// </param>
    /// <returns>A new result whose <see cref="Kind"/> is <see cref="WorkHandlerResultEnum.Retry"/>.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="reason"/> is empty, or contains U+0000 or an unpaired surrogate.
    /// </exception>
    public static WorkHandlerResult Retry(string? reason = null)
    {
        if (reason is not null)
        {
            WorkChecks.CheckReason(reason, nameof(reason));
        }

        return new WorkHandlerResult(WorkHandlerResultEnum.Retry, reason);
    }

    /// <summary>
    /// Gives the item up: it is dead at once, with the reason, whatever attempts are left. A requeue puts it back.
    /// </summary>
    /// <param name="reason">
    /// The reason kept with the item, by the rule of the remarks of <see cref="WorkHandlerResult"/>.
    /// </param>
    /// <returns>A new result whose <see cref="Kind"/> is <see cref="WorkHandlerResultEnum.GiveUp"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="reason"/> is empty, or contains U+0000 or an unpaired surrogate.
    /// </exception>
    public static WorkHandlerResult GiveUp(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        WorkChecks.CheckReason(reason, nameof(reason));

        return new WorkHandlerResult(WorkHandlerResultEnum.GiveUp, reason);
    }

    /// <summary>
    /// Puts the item back without counting the attempt: it is waiting again, due <paramref name="delay"/> after the
    /// database's now when the worker writes the defer, after the handler returned, with the attempts it had before
    /// this claim.
    /// </summary>
    /// <param name="delay">
    /// How long after the database's now at the write the item is due again, so a long handler defers from its end;
    /// zero makes it due at once.
    /// </param>
    /// <returns>A new result whose <see cref="Kind"/> is <see cref="WorkHandlerResultEnum.Defer"/>.</returns>
    /// <remarks>
    /// <para>
    /// The item's reason is unchanged, and the lease and the hold of the item's scope end with the write. A defer is
    /// not a failure: no reason is stored, no backoff applies and there is no limit to how often an item is deferred.
    /// It is written as a defer also at the queue's attempt limit and after the worker's stop began. A holder whose
    /// lease was reclaimed cannot defer: the fence refuses the write, and the attempt ends as
    /// <see cref="WorkAttemptOutcomeEnum.Refused"/>.
    /// </para>
    /// <para>
    /// While a coalescing item waits, an enqueue of its key moves its due time earlier only when the attempt that
    /// deferred was attempt 1, so the handler may run before its delay, and checks its condition again. A mark to run
    /// again, from an enqueue while the item was held, stays through the defer: the item still waits for its delay,
    /// and runs once more after the run that completes it.
    /// </para>
    /// <para>
    /// The key of a log or run item stays active while the item waits. A zero delay makes the item due at once, so a
    /// handler that keeps deferring by zero has its item claimed again and again.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="delay"/> is negative or above 3650 days, the rule of an enqueue's delay.
    /// </exception>
    public static WorkHandlerResult Defer(TimeSpan delay)
    {
        WorkChecks.CheckDelay(delay, nameof(delay));

        return new WorkHandlerResult(WorkHandlerResultEnum.Defer, reason: null, delay);
    }
}
