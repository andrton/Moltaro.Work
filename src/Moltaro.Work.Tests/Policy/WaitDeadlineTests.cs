using Moltaro.Work.Policy;
using Moltaro.Work.TestSupport;

namespace Moltaro.Work.Tests.Policy;

// How long a worker waits (rules 3, 11 and 13 of concept section 3 and the remarks of WorkWorker.RunAsync): with a free
// lane, until the next claimable time, report or expiry its last look found, in that order at a tie, or its idle
// bound, whichever comes first; while no lane is free, until the claimable time, to hand the signal on, or the expiry,
// whichever comes first, however far, and never for a report, which needs a lane. A reached claimable time after a
// claim that found nothing behind a look that returned zero counts as none, and so does a reached report time after a
// take that returned nothing behind a look that said zero; a delete after one that took fewer than its batch waits
// until an idle bound after the look that followed it.
public sealed class WaitDeadlineTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan IdleBound = TimeSpan.FromMinutes(1);

    [Fact]
    public void With_a_free_lane_and_nothing_claimable_the_worker_waits_its_idle_bound()
    {
        WaitDeadline? deadline = new WaitState(Now).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    [Fact]
    public void With_a_free_lane_the_worker_waits_until_a_claimable_time_that_is_its_idle_bound_away()
    {
        DateTimeOffset claimableAt = Now + IdleBound;

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: claimableAt).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.Claimable), deadline);
    }

    [Fact]
    public void With_a_free_lane_a_claimable_time_beyond_the_idle_bound_waits_the_idle_bound()
    {
        DateTimeOffset claimableAt = Now + IdleBound + TimeSpan.FromTicks(1);

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: claimableAt).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // A look that returned zero: the deadline has come, so the worker claims at once.
    [Fact]
    public void With_a_free_lane_a_reached_claimable_time_is_a_deadline_that_has_come()
    {
        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: Now).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Claimable), deadline);
    }

    // A transaction locks the item, and its end wakes a worker; the idle bound covers a rollback.
    [Fact]
    public void After_an_empty_claim_behind_a_look_that_returned_zero_a_reached_claimable_time_counts_as_none()
    {
        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: Now, AfterEmptyClaim: true)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // The item that could not be taken does not hide a later one, which starts at its own due time.
    [Fact]
    public void After_an_empty_claim_a_claimable_time_still_to_come_is_waited_for()
    {
        DateTimeOffset claimableAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: claimableAt, AfterEmptyClaim: true)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.Claimable), deadline);
    }

    // The idle bound does not apply, because a busy worker does not wait for its signal.
    [Fact]
    public void Without_a_free_lane_the_worker_hands_on_at_a_claimable_time_however_far_away()
    {
        DateTimeOffset claimableAt = Now + (IdleBound * 10);

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: claimableAt).GetDeadline(IdleBound, laneFree: false);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), deadline);
    }

    [Fact]
    public void Without_a_free_lane_a_reached_claimable_time_is_handed_on_at_once()
    {
        DateTimeOffset claimableAt = Now - TimeSpan.FromSeconds(1);

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: claimableAt).GetDeadline(IdleBound, laneFree: false);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), deadline);
    }

    [Fact]
    public void Without_a_free_lane_and_nothing_claimable_the_worker_has_no_deadline()
    {
        WaitDeadline? deadline = new WaitState(Now).GetDeadline(IdleBound, laneFree: false);

        Assert.Null(deadline);
    }

    // Rule 11: the expiry comes before the claimable time, within the idle bound.
    [Fact]
    public void With_a_free_lane_an_expiry_before_the_claimable_time_is_the_deadline()
    {
        DateTimeOffset expiredAt = Now + TimeSpan.FromSeconds(10);

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: expiredAt + TimeSpan.FromSeconds(10), ExpiredAt: expiredAt)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }

    // The claim that is due goes before the batch of the same instant, so that the deletes keep no item waiting.
    [Fact]
    public void With_a_free_lane_the_claimable_time_wins_a_tie_with_the_expiry()
    {
        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: Now, ExpiredAt: Now)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Claimable), deadline);
    }

    [Fact]
    public void With_a_free_lane_an_expiry_beyond_the_idle_bound_waits_the_idle_bound()
    {
        DateTimeOffset expiredAt = Now + IdleBound + TimeSpan.FromTicks(1);

        WaitDeadline? deadline = new WaitState(Now, ExpiredAt: expiredAt).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // A worker whose lanes are busy deletes as well: it waits for the expiry with a timer, however far, as for a hand-on.
    [Fact]
    public void Without_a_free_lane_an_expiry_before_the_claimable_time_is_the_deadline_however_far_away()
    {
        DateTimeOffset expiredAt = Now + (IdleBound * 10);

        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: expiredAt + TimeSpan.FromTicks(1), ExpiredAt: expiredAt)
            .GetDeadline(IdleBound, laneFree: false);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }

    [Fact]
    public void Without_a_free_lane_the_hand_on_wins_a_tie_with_the_expiry()
    {
        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: Now, ExpiredAt: Now)
            .GetDeadline(IdleBound, laneFree: false);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.HandOn), deadline);
    }

    // After a delete that took fewer than its batch, the items left are locked or expire one at a time, so the next
    // delete waits until an idle bound after the look that followed it, which a later look does not move.
    [Fact]
    public void With_a_free_lane_a_reached_expiry_waits_until_the_instant_before_which_no_delete_is_due()
    {
        DateTimeOffset deleteNotBefore = Now + TimeSpan.FromSeconds(20);

        WaitDeadline? deadline = new WaitState(Now, ExpiredAt: Now, DeleteNotBefore: deleteNotBefore)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(deleteNotBefore, WaitDeadlineEnum.Expired), deadline);
    }

    // The look after the delete that took fewer is the last look: the look at the idle bound comes first, so that the
    // claim at once after it is still told apart for idle_claims, and the delete follows that look.
    [Fact]
    public void With_a_free_lane_a_delete_not_due_before_the_idle_bound_waits_for_the_look_at_the_idle_bound()
    {
        WaitDeadline? deadline = new WaitState(Now, ExpiredAt: Now, DeleteNotBefore: Now + IdleBound)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // A worker whose lanes are busy waits for that instant with a timer, and a claimable time before it is still
    // handed on.
    [Fact]
    public void Without_a_free_lane_a_reached_expiry_waits_until_the_instant_before_which_no_delete_is_due()
    {
        DateTimeOffset deleteNotBefore = Now + IdleBound;
        DateTimeOffset claimableAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? expiredOnly = new WaitState(Now, ExpiredAt: Now, DeleteNotBefore: deleteNotBefore)
            .GetDeadline(IdleBound, laneFree: false);
        WaitDeadline? withClaimable = new WaitState(Now, ClaimableAt: claimableAt, ExpiredAt: Now, DeleteNotBefore: deleteNotBefore)
            .GetDeadline(IdleBound, laneFree: false);

        Assert.Equal(new WaitDeadline(deleteNotBefore, WaitDeadlineEnum.Expired), expiredOnly);
        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), withClaimable);
    }

    // Rule 13: a report of a dead item that may be taken within the idle bound is waited for, as a claimable time is.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_the_worker_waits_until_a_report_time_that_is_its_idle_bound_away()
    {
        DateTimeOffset reportAt = Now + IdleBound;

        WaitDeadline? deadline = new WaitState(Now, ReportAt: reportAt).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(reportAt, WaitDeadlineEnum.Report), deadline);
    }

    [Fact]
    public void With_a_free_lane_a_report_time_beyond_the_idle_bound_waits_the_idle_bound()
    {
        DateTimeOffset reportAt = Now + IdleBound + TimeSpan.FromTicks(1);

        WaitDeadline? deadline = new WaitState(Now, ReportAt: reportAt).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // A look that said zero for a report, or a give-up of this worker: the deadline has come, so the worker takes at
    // once.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_a_reached_report_time_is_a_deadline_that_has_come()
    {
        WaitDeadline? deadline = new WaitState(Now, ReportAt: Now).GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Report), deadline);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_a_report_time_before_the_claimable_time_and_the_expiry_is_the_deadline()
    {
        DateTimeOffset reportAt = Now + TimeSpan.FromSeconds(10);

        WaitDeadline? deadline = new WaitState(
                Now,
                ClaimableAt: reportAt + TimeSpan.FromSeconds(10),
                ExpiredAt: reportAt + TimeSpan.FromSeconds(10),
                ReportAt: reportAt)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(reportAt, WaitDeadlineEnum.Report), deadline);
    }

    // The item that is due goes before the report of the same instant, as before a batch of deletes.
    [Fact]
    public void With_a_free_lane_the_claimable_time_wins_a_tie_with_the_report_time()
    {
        WaitDeadline? deadline = new WaitState(Now, ClaimableAt: Now, ReportAt: Now)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Claimable), deadline);
    }

    // The report goes before the batch of deletes of the same instant, which it does not keep waiting.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_the_report_time_wins_a_tie_with_the_expiry()
    {
        WaitDeadline? deadline = new WaitState(Now, ExpiredAt: Now, ReportAt: Now)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Report), deadline);
    }

    [Fact]
    public void With_a_free_lane_an_expiry_before_the_report_time_is_the_deadline()
    {
        DateTimeOffset expiredAt = Now + TimeSpan.FromSeconds(10);

        WaitDeadline? deadline = new WaitState(Now, ExpiredAt: expiredAt, ReportAt: expiredAt + TimeSpan.FromSeconds(10))
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }

    // A report runs on a lane, so a worker whose lanes are busy waits for none; a lane that frees takes it.
    [Fact]
    public void Without_a_free_lane_a_report_time_is_no_deadline()
    {
        DateTimeOffset claimableAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? reportOnly = new WaitState(Now, ReportAt: Now).GetDeadline(IdleBound, laneFree: false);
        WaitDeadline? withClaimable = new WaitState(Now, ClaimableAt: claimableAt, ReportAt: Now)
            .GetDeadline(IdleBound, laneFree: false);

        Assert.Null(reportOnly);
        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), withClaimable);
    }

    // Another transaction locks the report, and no wake comes at its end; the idle bound covers it.
    [Fact]
    public void After_an_empty_take_behind_a_look_that_said_zero_a_reached_report_time_counts_as_none()
    {
        WaitDeadline? deadline = new WaitState(Now, ReportAt: Now, AfterEmptyTake: true)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // The report that could not be taken does not hide a later one, which is taken at its own time.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void After_an_empty_take_a_report_time_still_to_come_is_waited_for()
    {
        DateTimeOffset reportAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? deadline = new WaitState(Now, ReportAt: reportAt, AfterEmptyTake: true)
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(reportAt, WaitDeadlineEnum.Report), deadline);
    }

    // An item that expires after that instant is deleted at its own expiry.
    [Fact]
    public void An_expiry_after_the_instant_before_which_no_delete_is_due_is_waited_for()
    {
        DateTimeOffset expiredAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? deadline = new WaitState(Now, ExpiredAt: expiredAt, DeleteNotBefore: Now + TimeSpan.FromSeconds(10))
            .GetDeadline(IdleBound, laneFree: true);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }
}
