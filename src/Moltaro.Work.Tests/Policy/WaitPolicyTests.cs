using Moltaro.Work.Policy;
using Moltaro.Work.TestSupport;

namespace Moltaro.Work.Tests.Policy;

// How long a worker waits (rules 3 and 11 of concept section 3, W6, W7, W16): with a free lane, until the next
// claimable time or expiry its last look found, the claimable time at a tie, or its idle bound, whichever comes first;
// while no lane is free, until the claimable time, to hand the signal on, or the expiry, whichever comes first, however
// far. A reached claimable time after a claim that found nothing behind a look that returned zero counts as none, and
// so does a reached expiry after a delete that took nothing.
public sealed class WaitPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan IdleBound = TimeSpan.FromMinutes(1);

    [Fact]
    public void With_a_free_lane_and_nothing_claimable_the_worker_waits_its_idle_bound()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: null, expiredAt: null, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    [Fact]
    public void With_a_free_lane_the_worker_waits_until_a_claimable_time_that_is_its_idle_bound_away()
    {
        DateTimeOffset claimableAt = Now + IdleBound;

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt, expiredAt: null, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.Claimable), deadline);
    }

    [Fact]
    public void With_a_free_lane_a_claimable_time_beyond_the_idle_bound_waits_the_idle_bound()
    {
        DateTimeOffset claimableAt = Now + IdleBound + TimeSpan.FromTicks(1);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt, expiredAt: null, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // A look that returned zero: the deadline has come, so the worker claims at once.
    [Fact]
    public void With_a_free_lane_a_reached_claimable_time_is_a_deadline_that_has_come()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: Now, expiredAt: null, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Claimable), deadline);
    }

    // W7: a transaction locks the item, and its end wakes a worker; the idle bound covers a rollback.
    [Fact]
    public void After_an_empty_claim_behind_a_look_that_returned_zero_a_reached_claimable_time_counts_as_none()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: Now, expiredAt: null, IdleBound, laneFree: true, afterEmptyClaim: true, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // Q2: the item that could not be taken does not hide a later one, which starts at its own due time.
    [Fact]
    public void After_an_empty_claim_a_claimable_time_still_to_come_is_waited_for()
    {
        DateTimeOffset claimableAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt, expiredAt: null, IdleBound, laneFree: true, afterEmptyClaim: true, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.Claimable), deadline);
    }

    // W16: the idle bound does not apply, because a busy worker does not wait for its signal.
    [Fact]
    public void Without_a_free_lane_the_worker_hands_on_at_a_claimable_time_however_far_away()
    {
        DateTimeOffset claimableAt = Now + (IdleBound * 10);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt, expiredAt: null, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), deadline);
    }

    [Fact]
    public void Without_a_free_lane_a_reached_claimable_time_is_handed_on_at_once()
    {
        DateTimeOffset claimableAt = Now - TimeSpan.FromSeconds(1);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt, expiredAt: null, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), deadline);
    }

    [Fact]
    public void Without_a_free_lane_and_nothing_claimable_the_worker_has_no_deadline()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: null, expiredAt: null, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Null(deadline);
    }

    // Rule 11: the expiry comes before the claimable time, within the idle bound.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_an_expiry_before_the_claimable_time_is_the_deadline()
    {
        DateTimeOffset expiredAt = Now + TimeSpan.FromSeconds(10);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, expiredAt + TimeSpan.FromSeconds(10), expiredAt, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }

    // The claim that is due goes before the batch of the same instant, so that the deletes keep no item waiting.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_the_claimable_time_wins_a_tie_with_the_expiry()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: Now, expiredAt: Now, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.Claimable), deadline);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_an_expiry_beyond_the_idle_bound_waits_the_idle_bound()
    {
        DateTimeOffset expiredAt = Now + IdleBound + TimeSpan.FromTicks(1);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: null, expiredAt, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // A worker whose lanes are busy deletes as well: it waits for the expiry with a timer, however far, as for a hand-on.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void Without_a_free_lane_an_expiry_before_the_claimable_time_is_the_deadline_however_far_away()
    {
        DateTimeOffset expiredAt = Now + (IdleBound * 10);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, expiredAt + TimeSpan.FromTicks(1), expiredAt, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public void Without_a_free_lane_the_hand_on_wins_a_tie_with_the_expiry()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: Now, expiredAt: Now, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: false);

        Assert.Equal(new WaitDeadline(Now, WaitDeadlineEnum.HandOn), deadline);
    }

    // W7: a transaction locks the expired items, a requeue or an enqueue that revives one, whose end wakes a worker, or
    // another worker's delete, which deletes them or tries again; the idle bound covers a rollback.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void With_a_free_lane_after_an_empty_delete_a_reached_expiry_counts_as_none()
    {
        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: null, expiredAt: Now, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: true);

        Assert.Equal(new WaitDeadline(Now + IdleBound, WaitDeadlineEnum.IdleBound), deadline);
    }

    // W7: the next look comes at an attempt's end, or with the claim that fills the lanes once the last look is an idle
    // bound old (Q10); a claimable time is still handed on.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void Without_a_free_lane_after_an_empty_delete_a_reached_expiry_counts_as_none()
    {
        DateTimeOffset claimableAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? expiredOnly = WaitPolicy.GetDeadline(
            Now, claimableAt: null, expiredAt: Now, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: true);
        WaitDeadline? withClaimable = WaitPolicy.GetDeadline(
            Now, claimableAt, expiredAt: Now, IdleBound, laneFree: false, afterEmptyClaim: false, afterEmptyDelete: true);

        Assert.Null(expiredOnly);
        Assert.Equal(new WaitDeadline(claimableAt, WaitDeadlineEnum.HandOn), withClaimable);
    }

    // The items that expire later are not the ones a transaction locks.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void After_an_empty_delete_an_expiry_still_to_come_is_waited_for()
    {
        DateTimeOffset expiredAt = Now + TimeSpan.FromSeconds(30);

        WaitDeadline? deadline = WaitPolicy.GetDeadline(
            Now, claimableAt: null, expiredAt, IdleBound, laneFree: true, afterEmptyClaim: false, afterEmptyDelete: true);

        Assert.Equal(new WaitDeadline(expiredAt, WaitDeadlineEnum.Expired), deadline);
    }
}
