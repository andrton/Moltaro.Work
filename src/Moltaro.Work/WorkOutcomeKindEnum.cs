namespace Moltaro.Work;

/// <summary>
/// What <see cref="IWorkStore.WriteOutcomesAsync"/> writes for the claim of a <see cref="WorkOutcome"/>: the effect of
/// the single fenced write of the same kind. The value 0 is never passed.
/// </summary>
public enum WorkOutcomeKindEnum
{
    /// <summary>
    /// Completes the item, as <see cref="IWorkStore.CompleteAsync"/> does.
    /// </summary>
    Complete = 1,

    /// <summary>
    /// Makes the item waiting again after <see cref="WorkOutcome.Delay"/>, with <see cref="WorkOutcome.Reason"/>, as
    /// <see cref="IWorkStore.RetryAsync"/> does.
    /// </summary>
    Retry = 2,

    /// <summary>
    /// Gives the item up with <see cref="WorkOutcome.Reason"/>, its pending report included, as
    /// <see cref="IWorkStore.GiveUpAsync"/> does.
    /// </summary>
    GiveUp = 3,

    /// <summary>
    /// Releases the item: it is waiting again after <see cref="WorkOutcome.Delay"/>, with the attempts it had before
    /// the claim, as <see cref="IWorkStore.ReleaseAsync"/> does. The worker passes zero when its stop, or the refusal of
    /// another claim of the batch, ended the attempt, and the handler's delay for a
    /// <see cref="WorkHandlerResult.Defer"/>.
    /// </summary>
    Release = 4,
}
