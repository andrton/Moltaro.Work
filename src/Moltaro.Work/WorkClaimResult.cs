namespace Moltaro.Work;

/// <summary>
/// The outcome of a claim: the claims it took, and whether it found more to claim.
/// </summary>
/// <param name="Claims">
/// The claims of the items it took, at most the count asked for; empty when nothing was claimable.
/// </param>
/// <param name="MoreClaimable">
/// Whether the claim found a claimable item beyond those it took, one that a larger count would have taken. It is
/// never <see langword="true"/> with fewer claims than the count asked for, and another claim may take that item
/// first.
/// </param>
/// <remarks>
/// A <see langword="default"/> value has no list, which no claim returns.
/// </remarks>
public readonly record struct WorkClaimResult(IReadOnlyList<WorkClaim> Claims, bool MoreClaimable);
