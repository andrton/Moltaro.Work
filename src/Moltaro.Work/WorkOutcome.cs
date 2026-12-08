namespace Moltaro.Work;

/// <summary>
/// One outcome of a batch, which <see cref="IWorkStore.WriteOutcomesAsync"/> writes with the fence of its claim.
/// </summary>
/// <param name="Claim">The claim of the item; its fence guards the write.</param>
/// <param name="Kind">What is written, as the single fenced write of that kind writes it.</param>
/// <param name="Delay">
/// For <see cref="WorkOutcomeKindEnum.Retry"/> and <see cref="WorkOutcomeKindEnum.Release"/>, the delay counted from
/// the database's now, as <see cref="IWorkStore.RetryAsync"/> and <see cref="IWorkStore.ReleaseAsync"/> take it; zero
/// and not read for the other kinds.
/// </param>
/// <param name="Reason">
/// For <see cref="WorkOutcomeKindEnum.Retry"/> and <see cref="WorkOutcomeKindEnum.GiveUp"/>, the reason kept with the
/// item, at most 4000 characters, as <see cref="IWorkStore.RetryAsync"/> and <see cref="IWorkStore.GiveUpAsync"/> take
/// it; <see langword="null"/> and not read for the other kinds.
/// </param>
/// <remarks>
/// The core creates it with values it has checked, as it calls the single writes, so it checks nothing itself.
/// </remarks>
public sealed record WorkOutcome(WorkClaim Claim, WorkOutcomeKindEnum Kind, TimeSpan Delay = default, string? Reason = null);
