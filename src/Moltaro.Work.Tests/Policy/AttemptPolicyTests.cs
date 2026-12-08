using Moltaro.Work.Policy;
using Moltaro.Work.TestSupport;

namespace Moltaro.Work.Tests.Policy;

// What becomes of an attempt (rules 6 and 7 of concept section 3, the remarks of WorkWorker.RunAsync, of IWorkHandler
// and of WorkHandlerResult.Defer): a claim beyond the attempt limit is given up before its handler; after the handler a
// completion completes and a defer defers, also during a stop and at the limit, anything else is released while the
// worker is releasing, at the stop or, in a batch, after a refusal of another claim before the timeout, a give-up gives
// up, and a retry or a failure retries until the limit, where it gives up; the outcome is written
// in the handler's transaction only with the queue's option, after a result and while no enqueue in it failed; a retry
// waits the first delay doubled after each further attempt, up to the longest delay.
public sealed class AttemptPolicyTests
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    private static readonly TimeSpan LongestQueueTime = TimeSpan.FromDays(3650);

    [Fact]
    public void An_attempt_up_to_the_limit_is_not_beyond_it()
    {
        Assert.False(AttemptPolicy.IsBeyondLimit(attempt: 1, attemptLimit: 1));
        Assert.False(AttemptPolicy.IsBeyondLimit(attempt: 9, attemptLimit: 10));
        Assert.False(AttemptPolicy.IsBeyondLimit(attempt: 10, attemptLimit: 10));
    }

    // The attempt before it was the last one, and its lease ended without an outcome.
    [Fact]
    public void An_attempt_after_the_limit_is_beyond_it()
    {
        Assert.True(AttemptPolicy.IsBeyondLimit(attempt: 2, attemptLimit: 1));
        Assert.True(AttemptPolicy.IsBeyondLimit(attempt: 11, attemptLimit: 10));
    }

    // A completion is written whatever else happened, at the limit and during a stop alike.
    [Theory]
    [InlineData(1, false)]
    [InlineData(10, false)]
    [InlineData(1, true)]
    [InlineData(10, true)]
    public void A_completed_attempt_is_completed(int attempt, bool releasing)
    {
        Assert.Equal(AttemptWriteEnum.Complete, AttemptPolicy.GetWrite(AttemptEndEnum.Completed, attempt, 10, releasing));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void A_retry_below_the_limit_is_retried(int attempt)
    {
        Assert.Equal(AttemptWriteEnum.Retry, AttemptPolicy.GetWrite(AttemptEndEnum.Retry, attempt, 10, releasing: false));
    }

    [Fact]
    public void A_retry_at_the_limit_is_given_up()
    {
        Assert.Equal(AttemptWriteEnum.GiveUp, AttemptPolicy.GetWrite(AttemptEndEnum.Retry, 10, 10, releasing: false));
        Assert.Equal(AttemptWriteEnum.GiveUp, AttemptPolicy.GetWrite(AttemptEndEnum.Retry, 1, 1, releasing: false));
    }

    // Whatever attempts are left.
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void A_give_up_is_given_up(int attempt)
    {
        Assert.Equal(AttemptWriteEnum.GiveUp, AttemptPolicy.GetWrite(AttemptEndEnum.GiveUp, attempt, 10, releasing: false));
    }

    // A defer is not a failure: it has no limit, so a deferred item is never given up, and the stop does not change
    // it, so a defer during a stop keeps its delay.
    [Theory]
    [InlineData(1, false)]
    [InlineData(10, false)]
    [InlineData(1, true)]
    [InlineData(10, true)]
    public void A_defer_is_deferred_at_the_first_attempt_at_the_limit_and_once_the_stop_began(int attempt, bool releasing)
    {
        Assert.Equal(AttemptWriteEnum.Defer, AttemptPolicy.GetWrite(AttemptEndEnum.Defer, attempt, 10, releasing));
        Assert.Equal(AttemptWriteEnum.Defer, AttemptPolicy.GetWrite(AttemptEndEnum.Defer, 1, 1, releasing));
    }

    // The stop, not the item, ended the attempt, so a failure during a stop keeps neither its reason nor its backoff,
    // and a give-up or a retry at the limit is not written either.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 10)]
    [InlineData(true, 1)]
    [InlineData(true, 10)]
    public void Anything_but_a_completion_or_a_defer_once_the_stop_began_is_released(bool givenUp, int attempt)
    {
        AttemptEndEnum end = givenUp ? AttemptEndEnum.GiveUp : AttemptEndEnum.Retry;

        Assert.Equal(AttemptWriteEnum.Release, AttemptPolicy.GetWrite(end, attempt, 10, releasing: true));
    }

    // The stop, not the item, ended the attempt, also after the timeout, after a refusal of a claim of the batch and for
    // a claim whose own lease ended: every claim is releasing.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void At_the_stop_every_claim_is_releasing(bool refusedBeforeTimeout, bool leaseEnded)
    {
        Assert.True(AttemptPolicy.IsReleasing(stopping: true, refusedBeforeTimeout, leaseEnded));
    }

    // Another worker took a claim of the batch, so the batch is given up as at a stop: a claim whose lease holds was
    // ended by its batch-mate's refusal, not by its item.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void After_a_refusal_before_the_timeout_a_claim_whose_lease_holds_is_releasing()
    {
        Assert.True(AttemptPolicy.IsReleasing(stopping: false, refusedBeforeTimeout: true, leaseEnded: false));
    }

    // The refused claim itself, and any other whose own lease ended, may be held by another worker already: its result
    // counts, as for a single attempt whose claim was refused.
    [Fact(Skip = SkipReason.NotImplemented)]
    public void After_a_refusal_before_the_timeout_a_claim_whose_own_lease_ended_is_not_releasing()
    {
        Assert.False(AttemptPolicy.IsReleasing(stopping: false, refusedBeforeTimeout: true, leaseEnded: true));
    }

    // Without a stop or a refusal before the timeout, an ended lease or the timeout itself leaves every result counted.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_a_stop_or_a_refusal_before_the_timeout_no_claim_is_releasing(bool leaseEnded)
    {
        Assert.False(AttemptPolicy.IsReleasing(stopping: false, refusedBeforeTimeout: false, leaseEnded));
    }

    // A failure, a null result included, has no result, and a failed enqueue would commit the handler's writes without
    // its item: both are written in a transaction of the store's own, after the handler's is rolled back.
    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    public void The_outcome_is_written_in_the_handlers_transaction_only_with_the_option_a_result_and_no_failed_enqueue(
        bool handleInTransaction,
        bool returnedResult,
        bool enqueueFailed,
        bool inHandlerTransaction)
    {
        Assert.Equal(
            inHandlerTransaction,
            AttemptPolicy.WritesInHandlerTransaction(handleInTransaction, returnedResult, enqueueFailed));
    }

    [Fact]
    public void The_retry_of_the_first_attempt_waits_the_first_delay()
    {
        Assert.Equal(RetryDelay, AttemptPolicy.GetRetryDelay(1, RetryDelay, MaxRetryDelay));
    }

    [Fact]
    public void The_delay_doubles_after_each_further_attempt()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), AttemptPolicy.GetRetryDelay(2, RetryDelay, MaxRetryDelay));
        Assert.Equal(TimeSpan.FromSeconds(40), AttemptPolicy.GetRetryDelay(3, RetryDelay, MaxRetryDelay));
        Assert.Equal(TimeSpan.FromSeconds(2560), AttemptPolicy.GetRetryDelay(9, RetryDelay, MaxRetryDelay));
    }

    // 10 seconds doubled nine times is 5120 seconds, beyond the hour.
    [Fact]
    public void The_delay_stops_at_the_longest_delay()
    {
        Assert.Equal(MaxRetryDelay, AttemptPolicy.GetRetryDelay(10, RetryDelay, MaxRetryDelay));
        Assert.Equal(MaxRetryDelay, AttemptPolicy.GetRetryDelay(11, RetryDelay, MaxRetryDelay));
    }

    // The edges of the queue's options: 1000 attempts, and delays of 3650 days, which doubled without a bound would
    // overflow long before.
    [Fact]
    public void The_delay_of_attempt_1000_is_the_longest_delay_without_an_overflow()
    {
        Assert.Equal(MaxRetryDelay, AttemptPolicy.GetRetryDelay(1000, RetryDelay, MaxRetryDelay));
        Assert.Equal(LongestQueueTime, AttemptPolicy.GetRetryDelay(1000, RetryDelay, LongestQueueTime));
        Assert.Equal(LongestQueueTime, AttemptPolicy.GetRetryDelay(1000, LongestQueueTime, LongestQueueTime));
        Assert.Equal(LongestQueueTime, AttemptPolicy.GetRetryDelay(1, LongestQueueTime, LongestQueueTime));
    }

    // The smallest delay of the queue's options doubles as any other.
    [Fact]
    public void A_delay_of_one_tick_doubles_up_to_the_longest_delay()
    {
        TimeSpan tick = TimeSpan.FromTicks(1);

        Assert.Equal(TimeSpan.FromTicks(1L << 20), AttemptPolicy.GetRetryDelay(21, tick, LongestQueueTime));
        Assert.Equal(LongestQueueTime, AttemptPolicy.GetRetryDelay(1000, tick, LongestQueueTime));
    }
}
