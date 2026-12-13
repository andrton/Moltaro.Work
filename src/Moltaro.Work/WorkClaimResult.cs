namespace Moltaro.Work;

/// <summary>
/// The outcome of a claim: the claims it took, whether it found more to claim, when the queue's next waiting item
/// falls due, and when the next report of a dead item is due.
/// </summary>
/// <param name="Claims">
/// The claims of the items it took, at most the count asked for; empty when nothing was claimable.
/// </param>
/// <param name="MoreClaimable">
/// Whether the claim found a claimable item beyond those it took, one that a larger count would have taken. It is
/// never <see langword="true"/> with fewer claims than the count asked for, and another claim may take that item
/// first.
/// </param>
/// <param name="UntilDue">
/// The time from the database's now of the claim until the earliest waiting item of the queue that was not due at that
/// now falls due, by the database's clock; <see langword="null"/> when the queue has no such item. Longer than zero,
/// and rounded up: never shorter than that time. It never counts an item that was due at that now: one that the claim
/// took, one beyond its count, which <paramref name="MoreClaimable"/> then says, or one that another transaction locks,
/// whose commit wakes a worker, the idle bound covering a rollback; nor the end of a lease. In a scoped queue it leaves
/// out a waiting item whose scope is held once the claim ended, the scopes that this claim took included, as
/// <see cref="WorkNextDue.UntilClaimable"/> does. An item that waits behind an earlier item of its scope is counted, so
/// the time may come before that item can be claimed. It is read without a lock and waits for no transaction, and
/// another claim or write may change the queue at once.
/// </param>
/// <param name="UntilReport">
/// Time until the earliest pending report, including stale or locked reports. Zero if due now and
/// null if none. The worker needs this deadline when another report overtakes a failed one.
/// </param>
/// <remarks>
/// A <see langword="default"/> value has no list, which no claim returns.
/// </remarks>
public readonly record struct WorkClaimResult(
    IReadOnlyList<WorkClaim> Claims,
    bool MoreClaimable,
    TimeSpan? UntilDue,
    TimeSpan? UntilReport)
{
    /// <summary>Whether a report was due on the database clock at the claim.</summary>
    public bool ReportDue => UntilReport == TimeSpan.Zero;
}
