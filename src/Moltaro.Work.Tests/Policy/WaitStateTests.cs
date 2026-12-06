using Moltaro.Work.Policy;

namespace Moltaro.Work.Tests.Policy;

// How each step of a worker's loop changes what its wait depends on (rules 3, 11 and 13 of concept section 3 and the
// remarks of WorkWorker.RunAsync): a look sets the times it found from its own now; a delete that took fewer than its
// batch holds the next delete off until an idle bound after the look that followed it; a claim spends only a claimable
// time it reached; a claim that filled the lanes is followed by a look once the last look is an idle bound old; a retry
// or a defer makes its due time the claimable time when that is earlier; a hand-on spends its time; a report that is
// due makes its time the report time when that is earlier; a take that took fewer than its free lanes spends only a
// report time it reached, and one that filled them leaves it; and reports and items take turns on a freed lane.
public sealed class WaitStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan IdleBound = TimeSpan.FromMinutes(1);

    // Rule 3: the heartbeats and the ends of attempts between looks do not move the idle bound; a look does.
    [Fact]
    public void A_look_sets_the_claimable_time_and_the_idle_bound_from_its_own_now()
    {
        DateTimeOffset lookedAt = Now + TimeSpan.FromSeconds(5);

        WaitDeadline? found = LookAt(lookedAt, TimeSpan.FromSeconds(30)).GetDeadline(IdleBound, laneFree: true);
        WaitDeadline? nothing = LookAt(lookedAt, untilClaimable: null).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(lookedAt + TimeSpan.FromSeconds(30), WaitDeadlineEnum.Claimable), found);
        Assert.Equal(new WaitDeadline(lookedAt + IdleBound, WaitDeadlineEnum.IdleBound), nothing);
    }

    // The claim at the deadline of a look that returned zero comes at once after that look; a claim at any other
    // claimable time does not.
    [Fact]
    public void A_look_that_returned_zero_is_told_apart_from_one_that_found_a_later_time()
    {
        Assert.True(LookAt(Now, TimeSpan.Zero).LookReturnedZero);
        Assert.False(LookAt(Now, TimeSpan.FromSeconds(1)).LookReturnedZero);
    }

    // A claim that took nothing at once after a look that returned zero, and a look that returns zero again, mean a
    // transaction locks the item, whose end wakes a worker; the idle bound covers a rollback.
    [Fact]
    public void A_look_that_returned_zero_again_after_an_empty_claim_waits_for_the_idle_bound()
    {
        WaitDeadline? deadline = LookAt(Now, TimeSpan.Zero, afterEmptyClaim: true).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // Rule 11: after a delete that took fewer than its batch the next delete comes an idle bound after the look that
    // followed it, and a later look does not move that instant.
    [Fact]
    public void After_a_delete_that_took_fewer_than_its_batch_the_next_waits_an_idle_bound_from_the_look_that_followed_it()
    {
        WaitState deleted = LookAt(Now, untilClaimable: null, TimeSpan.Zero).Deleted(tookFewer: true, IdleBound);
        WaitState lookedAgain = deleted.Looked(
            Now + TimeSpan.FromSeconds(20),
            untilClaimable: null,
            TimeSpan.Zero,
            untilReport: null,
            afterEmptyClaim: false,
            afterEmptyTake: false);

        var notBefore = new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.Expired);
        Assert.Equal(notBefore, deleted.GetDeadline(IdleBound, laneFree: false));
        Assert.Equal(notBefore, lookedAgain.GetDeadline(IdleBound, laneFree: false));
    }

    // Rule 11: a backlog drains batch after batch.
    [Fact]
    public void After_a_full_batch_the_next_delete_comes_at_the_expiry_its_look_found()
    {
        WaitState deleted = LookAt(Now, untilClaimable: null, TimeSpan.Zero).Deleted(tookFewer: false, IdleBound);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Expired), deleted.GetDeadline(IdleBound, laneFree: true));
    }

    // The claim took what was claimable when it was sent, so a free lane waits for the idle bound, not for that time; a
    // later time is still waited for.
    [Fact]
    public void A_claim_spends_a_claimable_time_it_reached_and_no_later_one()
    {
        WaitDeadline? reached = LookAt(Now, TimeSpan.Zero).Claimed(Now).GetDeadline(IdleBound, laneFree: true);
        WaitDeadline? later = LookAt(Now, TimeSpan.FromSeconds(30)).Claimed(Now).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), reached);
        Assert.Equal(new WaitDeadline(Now + TimeSpan.FromSeconds(30), WaitDeadlineEnum.Claimable), later);
    }

    // A worker whose claims keep finding more still looks, and so deletes and reports its gauges, once per idle
    // bound.
    [Fact]
    public void A_claim_that_filled_the_lanes_is_followed_by_a_look_once_the_last_look_is_an_idle_bound_old()
    {
        WaitState state = LookAt(Now, TimeSpan.Zero);

        Assert.False(state.IsLookIdleBoundOld(Now + IdleBound - TimeSpan.FromTicks(1), IdleBound));
        Assert.True(state.IsLookIdleBoundOld(Now + IdleBound, IdleBound));
    }

    // After a retry or a defer the next deadline is at most its delay, also when the freed lane claims without a look:
    // the due time moves the claimable time earlier, never later.
    [Fact]
    public void After_a_retry_or_a_defer_the_claimable_time_is_the_earlier_of_its_due_time_and_the_one_the_look_found()
    {
        DateTimeOffset dueAt = Now + TimeSpan.FromSeconds(10);

        WaitDeadline? deadline = LookAt(Now, untilClaimable: null)
            .DueAgain(dueAt)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(dueAt, WaitDeadlineEnum.Claimable), deadline);
        Assert.Equal(Now + TimeSpan.FromSeconds(5), LookAt(Now, TimeSpan.FromSeconds(5)).DueAgain(dueAt).ClaimableAt);
    }

    // The due time of a retry or a defer comes from no look, so the claim at it is not one at once after a look that
    // returned zero.
    [Fact]
    public void A_claim_at_the_due_time_of_a_retry_or_a_defer_does_not_follow_a_look_that_returned_zero()
    {
        DateTimeOffset dueAt = Now + TimeSpan.FromSeconds(10);
        WaitState spent = LookAt(Now, TimeSpan.Zero).Claimed(Now);

        WaitState dueAgain = spent.DueAgain(dueAt);

        Assert.True(spent.LookReturnedZero);
        Assert.False(dueAgain.LookReturnedZero);
        Assert.Equal(dueAt, dueAgain.ClaimableAt);
    }

    // While no lane is free the worker hands on once for a claimable time it knows, not again at each wait.
    [Fact]
    public void A_hand_on_spends_its_claimable_time()
    {
        DateTimeOffset claimableAt = Now + TimeSpan.FromSeconds(10);
        WaitState state = LookAt(Now, TimeSpan.FromSeconds(10));

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), state.GetDeadline(IdleBound, laneFree: false));
        Assert.Null(state.HandOnReached().GetDeadline(IdleBound, laneFree: false));
    }

    // Rule 13: the time at which the next report of a dead item may be taken counts from the look's own now.
    [Fact]
    public void A_look_sets_the_report_time_from_its_own_now()
    {
        DateTimeOffset lookedAt = Now + TimeSpan.FromSeconds(5);

        WaitState found = LookAt(lookedAt, untilClaimable: null, untilReport: TimeSpan.FromSeconds(30));
        WaitState nothing = LookAt(lookedAt, untilClaimable: null);

        Assert.Equal(lookedAt + TimeSpan.FromSeconds(30), found.ReportAt);
        Assert.Null(nothing.ReportAt);
    }

    // After a give-up of this worker the report is due at its now, and after a report that failed at the end of its
    // lease, also when the freed lane takes without a look: the time moves the report time earlier, never later.
    [Fact]
    public void A_due_report_makes_the_report_time_the_earlier_of_its_instant_and_the_one_the_look_found()
    {
        DateTimeOffset dueAt = Now + TimeSpan.FromSeconds(10);

        WaitState nothingFound = LookAt(Now, untilClaimable: null).ReportDue(dueAt);
        WaitState earlierFound = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.FromSeconds(5)).ReportDue(dueAt);

        Assert.Equal(dueAt, nothingFound.ReportAt);
        Assert.Equal(Now + TimeSpan.FromSeconds(5), earlierFound.ReportAt);
        Assert.Equal(new WaitDeadline(dueAt, WaitDeadlineEnum.Report), nothingFound.GetDeadline(IdleBound, laneFree: true));
    }

    // The report that a give-up of this worker made is not the one a transaction locks, so it is taken at once.
    [Fact]
    public void After_an_empty_take_a_due_report_counts_again_before_the_idle_bound()
    {
        WaitState afterEmptyTake = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero, afterEmptyTake: true);

        WaitState due = afterEmptyTake.ReportDue(Now);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), afterEmptyTake.GetDeadline(IdleBound, laneFree: true));
        Assert.False(due.AfterEmptyTake);
        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Report), due.GetDeadline(IdleBound, laneFree: true));
    }

    // A reached report time makes a report due for a lane that frees, but not the one a transaction locks after an empty
    // take behind a look that said zero, until a report of this worker is due again; a later time is not reached yet.
    [Fact]
    public void After_an_empty_take_behind_a_look_that_said_zero_a_freed_lane_takes_no_reached_report()
    {
        WaitState reached = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero);
        WaitState afterEmptyTake = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero, afterEmptyTake: true);
        WaitState later = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.FromSeconds(30));

        Assert.True(reached.IsReportDue(Now + TimeSpan.FromSeconds(1)));
        Assert.False(afterEmptyTake.IsReportDue(Now + TimeSpan.FromSeconds(1)));
        Assert.True(afterEmptyTake.ReportDue(Now + TimeSpan.FromSeconds(1)).IsReportDue(Now + TimeSpan.FromSeconds(1)));
        Assert.False(later.IsReportDue(Now + TimeSpan.FromSeconds(1)));
    }

    // The take took what was due when it was sent, so a free lane waits for the idle bound, not for that time; a later
    // time is still waited for.
    [Fact]
    public void A_take_spends_a_report_time_it_reached_and_no_later_one()
    {
        WaitDeadline? reached = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero)
            .ReportsTaken(Now, filledLanes: false)
            .GetDeadline(IdleBound, laneFree: true);
        WaitDeadline? later = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.FromSeconds(30))
            .ReportsTaken(Now, filledLanes: false)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), reached);
        Assert.Equal(new WaitDeadline(Now + TimeSpan.FromSeconds(30), WaitDeadlineEnum.Report), later);
    }

    // A take that filled the free lanes may have left more reports due, so the lane that frees next takes again before
    // it claims, as a claim that found more is followed by a claim; while no lane is free the time is no deadline.
    [Fact]
    public void A_take_that_filled_the_free_lanes_leaves_a_reached_report_time_for_the_next_lane_that_frees()
    {
        WaitState filled = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero)
            .ReportsTaken(Now, filledLanes: true);

        Assert.Equal(Now, filled.ReportAt);
        Assert.True(filled.IsReportDue(Now + TimeSpan.FromSeconds(1)));
        Assert.Null(filled.GetDeadline(IdleBound, laneFree: false));
    }

    // Reports and items take turns on a lane: one that an attempt freed takes a due report first, and one that a report
    // freed does not, so that an item the worker knows of, or its look finds, goes first.
    [Fact]
    public void A_lane_that_an_attempt_freed_takes_a_due_report_first_and_one_that_a_report_freed_gives_an_item_the_first_chance()
    {
        WaitState filled = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero)
            .ReportsTaken(Now, filledLanes: true);
        DateTimeOffset freedAt = Now + TimeSpan.FromSeconds(1);

        Assert.True(filled.TakesFirst(freedAt, freedByReport: false));
        Assert.False(filled.TakesFirst(freedAt, freedByReport: true));
    }

    // A report whose call ran to the end of its lease and failed is due again once its lane frees; that lane looks
    // before it takes, and a look that finds an item and a report due gives the item the lane.
    [Fact]
    public void After_a_report_that_failed_at_its_lease_end_its_lane_looks_and_a_due_item_goes_before_the_due_report()
    {
        TimeSpan lease = TimeSpan.FromSeconds(30);
        DateTimeOffset freedAt = Now + lease;
        WaitState failed = LookAt(Now, untilClaimable: null, untilReport: TimeSpan.Zero)
            .ReportsTaken(Now, filledLanes: true)
            .ReportDue(Now + lease);

        WaitState looked = failed.Looked(
            freedAt,
            untilClaimable: TimeSpan.Zero,
            untilExpired: null,
            untilReport: TimeSpan.Zero,
            afterEmptyClaim: false,
            afterEmptyTake: false);

        Assert.False(failed.TakesFirst(freedAt, freedByReport: true));
        Assert.Equal(new WaitDeadline(freedAt, WaitDeadlineEnum.Claimable), looked.GetDeadline(IdleBound, laneFree: true));
    }

    // The state after a look at lookedAt, the first look of the passes, which began at Now.
    private static WaitState LookAt(
        DateTimeOffset lookedAt,
        TimeSpan? untilClaimable,
        TimeSpan? untilExpired = null,
        bool afterEmptyClaim = false,
        TimeSpan? untilReport = null,
        bool afterEmptyTake = false)
    {
        return new WaitState(Now).Looked(
            lookedAt,
            untilClaimable,
            untilExpired,
            untilReport,
            afterEmptyClaim,
            afterEmptyTake);
    }
}
