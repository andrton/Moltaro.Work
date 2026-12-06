namespace Moltaro.Work.Tests.Workers;

// The checks of WorkDeadReport, which a provider creates when it takes the report of a dead item.
public sealed class WorkDeadReportTests
{
    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    [Fact]
    public void A_report_keeps_its_item_its_reason_and_its_fence()
    {
        var item = new WorkItem(Mail, 1, null, null, null, 2);

        var report = new WorkDeadReport(item, "The partner rejects the format.", fence: 2);

        Assert.Same(item, report.Item);
        Assert.Equal("The partner rejects the format.", report.Reason);
        Assert.Equal(2, report.Fence);
    }

    [Fact]
    public void A_report_refuses_a_null_item()
    {
        Assert.Throws<ArgumentNullException>("item", () => new WorkDeadReport(null!, "A reason.", 1));
    }

    [Fact]
    public void A_report_refuses_a_null_reason()
    {
        var item = new WorkItem(Mail, 1, null, null, null, 1);

        Assert.Throws<ArgumentNullException>("reason", () => new WorkDeadReport(item, null!, 1));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void A_report_refuses_a_fence_below_1(long fence)
    {
        var item = new WorkItem(Mail, 1, null, null, null, 1);

        Assert.Throws<ArgumentOutOfRangeException>("fence", () => new WorkDeadReport(item, "A reason.", fence));
    }
}
