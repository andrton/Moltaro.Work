namespace Moltaro.Work.Policy;

// How long a worker waits between its passes (rules 3 and 11 of concept section 3, W6, W7, W16). It decides from the
// time it is given and depends on nothing of the library.
internal static class WaitPolicy
{
    // By the client's clock; lookedAt is the now of the last look, from which the idle bound counts, so that a round that
    // a heartbeat ends does not move it; claimableAt is lookedAt plus the look's UntilClaimable, and expiredAt lookedAt
    // plus its UntilExpired. A delete is due at expiredAt, or at deleteNotBefore when that is later: the instant an idle
    // bound after the look that followed a delete that took fewer than its batch, null otherwise. With a free lane: the
    // earlier of Claimable at claimableAt and Expired at that instant, Claimable at a tie, when the Claimable is at most
    // idleBound after lookedAt and the Expired less, else IdleBound at lookedAt plus idleBound. Without one: the earlier
    // of HandOn at claimableAt (W16) and Expired at that instant, HandOn at a tie, or null. A claimableAt that the look
    // found reached counts as none with a free lane when afterEmptyClaim, the look after a claim that took nothing at
    // once after a look that returned zero (W7).
    public static WaitDeadline? GetDeadline(
        DateTimeOffset lookedAt,
        DateTimeOffset? claimableAt,
        DateTimeOffset? expiredAt,
        TimeSpan idleBound,
        bool laneFree,
        bool afterEmptyClaim,
        DateTimeOffset? deleteNotBefore)
    {
        // After a delete that took fewer than its batch the expired items left are locked, by a requeue or an enqueue
        // that revives one, whose end wakes a worker, or by another worker's delete; or they expire one at a time, as
        // finished runs and dead items do. Either way the next delete waits an idle bound, which retention, a lower
        // bound, allows, so that no look brings a delete that takes nothing.
        if (expiredAt < deleteNotBefore)
        {
            expiredAt = deleteNotBefore;
        }

        if (!laneFree)
        {
            return Earlier(claimableAt, WaitDeadlineEnum.HandOn, expiredAt);
        }

        // The reached time is that of an item a transaction locks, whose end wakes a worker; the idle bound covers a
        // rollback.
        if (afterEmptyClaim && claimableAt <= lookedAt)
        {
            claimableAt = null;
        }

        // The look at the idle bound goes before a delete at the same instant, so that the claim at once after it is
        // still told apart for idle_claims.
        WaitDeadline? next = Earlier(claimableAt, WaitDeadlineEnum.Claimable, expiredAt);

        if (next is { Kind: WaitDeadlineEnum.Claimable } claimable && claimable.At - lookedAt <= idleBound)
        {
            return claimable;
        }

        if (next is { Kind: WaitDeadlineEnum.Expired } expired && expired.At - lookedAt < idleBound)
        {
            return expired;
        }

        return new WaitDeadline(lookedAt + idleBound, WaitDeadlineEnum.IdleBound);
    }

    // The earlier of claimableAt, as kind, and Expired at expiredAt; claimableAt at a tie, so that a claim that is due
    // comes before a batch of deletes; null when there is neither.
    private static WaitDeadline? Earlier(DateTimeOffset? claimableAt, WaitDeadlineEnum kind, DateTimeOffset? expiredAt)
    {
        if (expiredAt is { } expired && !(claimableAt <= expired))
        {
            return new WaitDeadline(expired, WaitDeadlineEnum.Expired);
        }

        return claimableAt is { } at ? new WaitDeadline(at, kind) : null;
    }
}
