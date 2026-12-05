using Moltaro.Work.Policy;

namespace Moltaro.Work.Tests.Policy;

// How each step of a worker's loop changes what its wait depends on (rules 3 and 11 of concept section 3 and the
// remarks of WorkWorker.RunAsync): a look sets the times it found from its own now; a delete that took fewer than its
// batch holds the next delete off until an idle bound after the look that followed it; a claim spends only a claimable
// time it reached; a claim that filled the lanes is followed by a look once the last look is an idle bound old; a retry
// or a defer makes its due time the claimable time when that is earlier; and a hand-on spends its time.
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

    // The state after a look at lookedAt, the first look of the passes, which began at Now.
    private static WaitState LookAt(
        DateTimeOffset lookedAt,
        TimeSpan? untilClaimable,
        TimeSpan? untilExpired = null,
        bool afterEmptyClaim = false)
    {
        return new WaitState(Now).Looked(
            lookedAt,
            untilClaimable,
            untilExpired,
            untilReport: null,
            afterEmptyClaim,
            afterEmptyTake: false);
    }
}
