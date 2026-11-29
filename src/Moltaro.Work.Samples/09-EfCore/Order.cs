namespace Moltaro.Work.Samples.EfCore;

// An order of the application, a row of the table sample_order.
internal sealed class Order
{
    public long Id { get; set; }

    public string Customer { get; set; } = "";

    public decimal Amount { get; set; }
}
