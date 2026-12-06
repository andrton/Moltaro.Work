namespace Moltaro.Work.Samples.HandlerTransaction;

// The total of a customer's orders, a row of the table sample_customer_total, which the handler of customer totals
// writes.
internal sealed class CustomerTotal
{
    public string Customer { get; set; } = "";

    public decimal Total { get; set; }
}
