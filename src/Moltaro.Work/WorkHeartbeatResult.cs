namespace Moltaro.Work;

/// <summary>
/// The outcome of a heartbeat: the claims whose leases it renewed, and the claims it refused.
/// </summary>
/// <param name="Renewed">
/// The claims whose items are held with the claim's fence and not locked by another transaction: their leases end at
/// the database's now plus the lease.
/// </param>
/// <param name="Refused">
/// The claims whose items are not held with the claim's fence, or are gone, as for a holder whose lease was
/// reclaimed: their items are not changed.
/// </param>
/// <remarks>
/// <para>
/// Both lists hold objects of the claims the heartbeat was given. A claim in neither list has an item that another
/// transaction locks, usually a caller's enqueue of its key: the heartbeat skips it, so that it delays no other claim,
/// and neither renews its lease nor refuses it.
/// </para>
/// <para>
/// A <see langword="default"/> value has no lists, which no heartbeat returns.
/// </para>
/// </remarks>
public readonly record struct WorkHeartbeatResult(IReadOnlyList<WorkClaim> Renewed, IReadOnlyList<WorkClaim> Refused);
