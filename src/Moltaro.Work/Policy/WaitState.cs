namespace Moltaro.Work.Policy;

// What a worker's wait depends on, and how each step of its loop changes it (rules 3 and 11 of concept section 3, the
// remarks of WorkWorker.RunAsync and of the constructor of WorkClient). It decides from the time it is given and
// depends on nothing of the library. Every time is by the client's clock:
// - LookedAt is the now of the last look, from which the idle bound counts; the start of the passes before the first
//   look. A round that a heartbeat or an attempt's end ends does not move it.
// - ClaimableAt is LookedAt plus the look's UntilClaimable, or the claim's now plus its next due time, after a claim,
//   or the due time of a retry or a defer written since, when that is earlier. The next claim replaces it, and the
//   hand-on for it spends it.
// - ExpiredAt is LookedAt plus the look's UntilExpired.
// - ReportAt is LookedAt plus the look's UntilReport, or the earlier instant that ReportDue gave, or the now of a claim
//   that found a report due, unless one is reached: the time at which a report of a dead item may be taken. A take
//   sent at or after it that took fewer than its free lanes spends it; one that filled them leaves it, so that the next
//   lane that an attempt frees takes again before it claims.
// - DeleteNotBefore is the instant an idle bound after the look that followed a delete that took fewer than its batch,
//   before which no delete comes; null after a full batch, which the next batch follows at its look's expiry.
// - LookReturnedZero says whether the last look returned zero, so that a claim at the Claimable deadline it gave comes
//   at once after it; false once a claim or the due time of a retry or a defer gave the claimable time.
// - AfterEmptyClaim says whether the last look followed a claim that took nothing at once after a look that returned
//   zero: a reached claimable time then counts as none.
// - AfterEmptyTake says whether the last look followed a take that returned nothing at once after a look that said
//   zero: a reached ReportAt then counts as none until the idle bound, as AfterEmptyClaim does for a claim.
internal readonly record struct WaitState(
    DateTimeOffset LookedAt,
    DateTimeOffset? ClaimableAt = null,
    DateTimeOffset? ExpiredAt = null,
    DateTimeOffset? ReportAt = null,
    DateTimeOffset? DeleteNotBefore = null,
    bool LookReturnedZero = false,
    bool AfterEmptyClaim = false,
    bool AfterEmptyTake = false)
{
    // A look at now found the durations until its next claimable time, its next expiry and its next report.
    // afterEmptyClaim says whether it follows a claim that took nothing at once after a look that returned zero, and
    // afterEmptyTake whether it follows a take that returned nothing at once after a look that said zero for a report.
    // It leaves DeleteNotBefore, which a later look does not move.
    public WaitState Looked(
        DateTimeOffset now,
        TimeSpan? untilClaimable,
        TimeSpan? untilExpired,
        TimeSpan? untilReport,
        bool afterEmptyClaim,
        bool afterEmptyTake)
    {
        return this with
        {
            LookedAt = now,
            ClaimableAt = untilClaimable is { } claimable ? now + claimable : null,
            ExpiredAt = untilExpired is { } expired ? now + expired : null,
            ReportAt = untilReport is { } report ? now + report : null,
            LookReturnedZero = untilClaimable == TimeSpan.Zero,
            AfterEmptyClaim = afterEmptyClaim,
            AfterEmptyTake = afterEmptyTake,
        };
    }

    // A report is due at `at`: after a give-up of this worker, at its now; after a report that failed, at the client's
    // now after the take plus LeaseDuration. ReportAt becomes the earlier, and AfterEmptyTake is cleared, so that the
    // report counts before the idle bound.
    public WaitState ReportDue(DateTimeOffset at)
    {
        return this with
        {
            ReportAt = ReportAt <= at ? ReportAt : at,
            AfterEmptyTake = false,
        };
    }

    // A take sent at sentAt. One that took fewer than its free lanes took what was due then, so it spends a ReportAt it
    // reached and no later one. One that filled them may have left more due, so it leaves ReportAt, and the next lane
    // that an attempt frees takes again before it claims, as a claim that found more is followed by a claim.
    public WaitState ReportsTaken(DateTimeOffset sentAt, bool filledLanes)
    {
        return !filledLanes && ReportAt <= sentAt ? this with { ReportAt = null } : this;
    }

    // Whether a report is due at now for a lane that frees: ReportAt is reached, and is not a reached time that counts
    // as none after an empty take, as in GetDeadline.
    public bool IsReportDue(DateTimeOffset now)
    {
        return ReportAt <= now && !(AfterEmptyTake && ReportAt <= LookedAt);
    }

    // Whether a lane that frees at now takes reports first (rule 13). Reports and items take turns on a lane while both
    // are due and the worker knows of the report, so that neither waits for more than one call of the other per lane; a
    // report that no give-up of its own, no look and no claim told it of waits for its next claim or look. A lane that
    // an attempt freed takes first once a report is due. A lane that a report freed gives an item the first chance: it
    // claims when the last claim found more, and otherwise looks first, and after that look GetDeadline puts a reached
    // claimable time before a reached report time, both being the look's now; it takes once the claim left a lane free
    // or the look found nothing claimable.
    public bool TakesFirst(DateTimeOffset now, bool freedByReport)
    {
        return !freedByReport && IsReportDue(now);
    }

    // A delete, once the look that follows it was taken: after one that took fewer than its batch, none included, no
    // delete comes before an idle bound after that look; after a full batch the next comes at that look's expiry (rule
    // 11).
    public WaitState Deleted(bool tookFewer, TimeSpan idleBound)
    {
        return this with { DeleteNotBefore = tookFewer ? LookedAt + idleBound : null };
    }

    // A claim whose answer came at now, by the client's clock after the answer, found the time until the queue's next
    // waiting item falls due, or none, and whether a report was due. The claimable time becomes now plus untilDue, or
    // none, in place of the one known: the claim took that one, found it beyond its count, or found it gone. It comes
    // from no look, so LookReturnedZero is cleared. When reportDue, ReportAt becomes now unless it is reached already,
    // and AfterEmptyTake is cleared with it: a report time that is reached stays as it is, so a locked report that an
    // empty take made count as none still counts as none.
    public WaitState Claimed(DateTimeOffset now, TimeSpan? untilDue, bool reportDue)
    {
        WaitState claimed = this with
        {
            ClaimableAt = untilDue is { } due ? now + due : null,
            LookReturnedZero = false,
        };

        if (!reportDue || ReportAt <= now)
        {
            return claimed;
        }

        return claimed with { ReportAt = now, AfterEmptyTake = false };
    }

    // Whether the last look is an idle bound old at now, so that a claim that filled its free lanes is followed by a
    // look, and a worker whose claims keep finding more still deletes expired items and reports its gauges.
    public bool IsLookIdleBoundOld(DateTimeOffset now, TimeSpan idleBound)
    {
        return now - LookedAt >= idleBound;
    }

    // A retry or a defer was written, due at dueAt: the next claimable time is at most that, also when the freed lane
    // claims without a look. That due time comes from no look, so a claim at it does not follow a look that returned
    // zero.
    public WaitState DueAgain(DateTimeOffset dueAt)
    {
        return ClaimableAt <= dueAt ? this : this with { ClaimableAt = dueAt, LookReturnedZero = false };
    }

    // The claimable time was reached while no lane was free: the hand-on for it, or the claim of a lane freed meanwhile,
    // spends it, so that the worker hands on once for that time.
    public WaitState HandOnReached()
    {
        return this with { ClaimableAt = null };
    }

    // The deadline of the wait. A delete is due at ExpiredAt, or at DeleteNotBefore when that is later. With a free lane:
    // the earliest of Claimable at ClaimableAt, Report at ReportAt and Expired at that instant, in that order at a tie,
    // when the Claimable or the Report is at most idleBound after LookedAt and the Expired less, else IdleBound at
    // LookedAt plus idleBound. Without one: the earlier of HandOn at ClaimableAt and Expired at that instant, HandOn at
    // a tie, or null; a report needs a lane, so ReportAt counts for nothing. A ClaimableAt that the look found reached
    // counts as none with a free lane when AfterEmptyClaim, and so does a reached ReportAt when AfterEmptyTake.
    public WaitDeadline? GetDeadline(TimeSpan idleBound, bool laneFree)
    {
        DateTimeOffset? claimableAt = ClaimableAt;
        DateTimeOffset? reportAt = ReportAt;
        DateTimeOffset? expiredAt = ExpiredAt;

        // After a delete that took fewer than its batch the expired items left are locked, by a requeue or an enqueue
        // that revives one, whose end wakes a worker, or by another worker's delete; or they expire one at a time, as
        // finished runs and dead items do. Either way the next delete waits an idle bound, which retention, a lower
        // bound, allows.
        if (expiredAt < DeleteNotBefore)
        {
            expiredAt = DeleteNotBefore;
        }

        if (!laneFree)
        {
            return Earlier(claimableAt, WaitDeadlineEnum.HandOn, expiredAt);
        }

        // The reached time is that of an item a transaction locks, whose end wakes a worker; the idle bound covers a
        // rollback.
        if (AfterEmptyClaim && claimableAt <= LookedAt)
        {
            claimableAt = null;
        }

        // The reached report is one a transaction locks, and no wake comes at its end; the idle bound covers it.
        if (AfterEmptyTake && reportAt <= LookedAt)
        {
            reportAt = null;
        }

        // An item that is due goes before a report of the same instant, so that the look of a lane that a report freed
        // gives an item the first chance, and a report goes before a batch of deletes. The look at the idle bound goes
        // before a delete at the same instant, so that the claim at once after it is still told apart for idle_claims.
        WaitDeadline? next = Earlier(claimableAt, WaitDeadlineEnum.Claimable, expiredAt);

        if (reportAt is { } report && IsReportFirst(report, next))
        {
            next = new WaitDeadline(report, WaitDeadlineEnum.Report);
        }

        if (next is { Kind: WaitDeadlineEnum.Claimable or WaitDeadlineEnum.Report } taking && taking.At - LookedAt <= idleBound)
        {
            return taking;
        }

        if (next is { Kind: WaitDeadlineEnum.Expired } expired && expired.At - LookedAt < idleBound)
        {
            return expired;
        }

        return new WaitDeadline(LookedAt + idleBound, WaitDeadlineEnum.IdleBound);
    }

    // Whether a report at reportAt comes before next: when there is none, when it is earlier, or at the instant of a
    // batch of deletes; a claim of the same instant goes first.
    private static bool IsReportFirst(DateTimeOffset reportAt, WaitDeadline? next)
    {
        if (next is not { } other)
        {
            return true;
        }

        return reportAt < other.At || (reportAt == other.At && other.Kind == WaitDeadlineEnum.Expired);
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
