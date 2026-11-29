namespace Moltaro.Work.Policy;

// How long a worker waits between its passes (rule 3 of concept section 3, W6, W7, W16). It decides from the time it
// is given and depends on nothing of the library.
internal static class WaitPolicy
{
    // By the client's clock; lookedAt is the now of the last look, from which the idle bound counts, so that a round that
    // a heartbeat ends does not move it, and claimableAt is lookedAt plus the look's UntilClaimable. With a free lane:
    // Claimable at claimableAt when it is at most idleBound after lookedAt, else IdleBound at lookedAt plus idleBound; a
    // claimableAt that the look found reached counts as none when afterEmptyClaim, the look after a claim that took
    // nothing at once after a look that returned zero (W7). Without one: HandOn at claimableAt (W16), or null.
    public static WaitDeadline? GetDeadline(
        DateTimeOffset lookedAt,
        DateTimeOffset? claimableAt,
        TimeSpan idleBound,
        bool laneFree,
        bool afterEmptyClaim)
    {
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
