namespace Moltaro.Work.Tests.Workers;

// The results a handler returns, as an application's tests of its own handlers read them, the rule of a reason, which
// the factories check, and the rule of a defer's delay, which is the rule of an enqueue's delay.
public sealed class WorkHandlerResultTests
{
    public static TheoryData<string> BrokenReasons =>
    [
        "",
        "\0",
        "locked\0",
        "high\uD800",
        "\uDC00low",
    ];

    [Fact]
    public void Completed_is_one_shared_result_without_a_reason()
    {
        WorkHandlerResult completed = WorkHandlerResult.Completed;

        Assert.Same(completed, WorkHandlerResult.Completed);
        Assert.Equal(WorkHandlerResultEnum.Completed, completed.Kind);
        Assert.Null(completed.Reason);
    }

    [Fact]
    public void A_retry_without_a_reason_has_none()
    {
        WorkHandlerResult retry = WorkHandlerResult.Retry();

        Assert.Equal(WorkHandlerResultEnum.Retry, retry.Kind);
        Assert.Null(retry.Reason);
    }

    [Fact]
    public void A_retry_keeps_its_reason()
    {
        WorkHandlerResult retry = WorkHandlerResult.Retry("The export target is busy.\nTry again later.");

        Assert.Equal(WorkHandlerResultEnum.Retry, retry.Kind);
        Assert.Equal("The export target is busy.\nTry again later.", retry.Reason);
    }

    [Fact]
    public void A_give_up_keeps_its_reason()
    {
        WorkHandlerResult giveUp = WorkHandlerResult.GiveUp("The invoice was deleted.");

        Assert.Equal(WorkHandlerResultEnum.GiveUp, giveUp.Kind);
        Assert.Equal("The invoice was deleted.", giveUp.Reason);
    }

    [Fact]
    public void A_give_up_without_a_reason_is_refused()
    {
        Assert.Throws<ArgumentNullException>("reason", () => WorkHandlerResult.GiveUp(null!));
    }

    [Theory]
    [MemberData(nameof(BrokenReasons))]
    public void A_retry_whose_reason_is_empty_or_breaks_the_rule_of_a_payload_is_refused(string reason)
    {
        Assert.Throws<ArgumentException>("reason", () => WorkHandlerResult.Retry(reason));
    }

    [Theory]
    [MemberData(nameof(BrokenReasons))]
    public void A_give_up_whose_reason_is_empty_or_breaks_the_rule_of_a_payload_is_refused(string reason)
    {
        Assert.Throws<ArgumentException>("reason", () => WorkHandlerResult.GiveUp(reason));
    }

    [Fact]
    public void A_defer_keeps_its_delay_and_has_no_reason()
    {
        WorkHandlerResult defer = WorkHandlerResult.Defer(TimeSpan.FromMinutes(5));

        Assert.Equal(WorkHandlerResultEnum.Defer, defer.Kind);
        Assert.Equal(TimeSpan.FromMinutes(5), defer.Delay);
        Assert.Null(defer.Reason);
    }

    // Zero makes the item due at once; 3650 days is the longest delay of an enqueue.
    [Fact]
    public void A_defer_of_zero_or_of_3650_days_is_accepted()
    {
        Assert.Equal(TimeSpan.Zero, WorkHandlerResult.Defer(TimeSpan.Zero).Delay);
        Assert.Equal(TimeSpan.FromDays(3650), WorkHandlerResult.Defer(TimeSpan.FromDays(3650)).Delay);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(3650L * TimeSpan.TicksPerDay + 1)]
    public void A_defer_whose_delay_is_negative_or_above_3650_days_is_refused(long ticks)
    {
        Assert.Throws<ArgumentOutOfRangeException>("delay", () => WorkHandlerResult.Defer(TimeSpan.FromTicks(ticks)));
    }

    [Fact]
    public void A_completion_a_retry_and_a_give_up_have_no_delay()
    {
        Assert.Null(WorkHandlerResult.Completed.Delay);
        Assert.Null(WorkHandlerResult.Retry().Delay);
        Assert.Null(WorkHandlerResult.Retry("The export target is busy.").Delay);
        Assert.Null(WorkHandlerResult.GiveUp("The invoice was deleted.").Delay);
    }

    // The worker cuts a reason to 4000 characters when it writes it; the result keeps what the handler gave.
    [Fact]
    public void A_reason_longer_than_4000_characters_is_kept_whole_by_the_result()
    {
        string reason = new('r', 4001);

        Assert.Equal(reason, WorkHandlerResult.Retry(reason).Reason);
        Assert.Equal(reason, WorkHandlerResult.GiveUp(reason).Reason);
    }
}
