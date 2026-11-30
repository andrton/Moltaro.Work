namespace Moltaro.Work.Policy;

// How long a worker waits between its passes (rules 3 and 11 of concept section 3, W6, W7, W16). It decides from the
// time it is given and depends on nothing of the library.
internal static class WaitPolicy
{
    // By the client's clock; lookedAt is the now of the last look, from which the idle bound counts, so that a round that
    // a heartbeat ends does not move it; claimableAt is lookedAt plus the look's UntilClaimable, and expiredAt lookedAt
    // plus its UntilExpired. With a free lane: the earlier of Claimable at claimableAt and Expired at expiredAt,
    // Claimable at a tie, when it is at most idleBound after lookedAt, else IdleBound at lookedAt plus idleBound.
    // Without one: the earlier of HandOn at claimableAt (W16) and Expired at expiredAt, HandOn at a tie, or null. A
    // claimableAt that the look found reached counts as none with a free lane when afterEmptyClaim, the look after a
    // claim that took nothing at once after a look that returned zero, and a reached expiredAt, in both branches, when
    // afterEmptyDelete, the look after a delete that took nothing (W7).
    public static WaitDeadline? GetDeadline(
        DateTimeOffset lookedAt,
        DateTimeOffset? claimableAt,
        DateTimeOffset? expiredAt,
        TimeSpan idleBound,
        bool laneFree,
        bool afterEmptyClaim,
        bool afterEmptyDelete)
    {
        if (expiredAt is not null || afterEmptyDelete)
        {
            throw new NotSupportedException("The wait for an expiry is not implemented yet.");
        }

        if (!laneFree)
        {
            return claimableAt is { } handOnAt ? new WaitDeadline(handOnAt, WaitDeadlineEnum.HandOn) : null;
        }

        // The reached time is that of an item a transaction locks, whose end wakes a worker; the idle bound covers a
        // rollback.
        if (afterEmptyClaim && claimableAt <= lookedAt)
        {
            claimableAt = null;
        }

        if (claimableAt is { } at && at - lookedAt <= idleBound)
        {
            return new WaitDeadline(at, WaitDeadlineEnum.Claimable);
        }

        return new WaitDeadline(lookedAt + idleBound, WaitDeadlineEnum.IdleBound);
    }
}
