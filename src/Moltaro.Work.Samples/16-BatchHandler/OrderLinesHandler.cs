namespace Moltaro.Work.Samples.BatchHandler;

// A log item per change of an order line, {"order":17,"line":3,"quantity":2}: a coalescing key per order would lose
// the changes, since a coalescing item carries no payload. A batch applies each order's changes and totals it once.
// The handler is resolved from the container in a service scope of its own for every batch.
internal sealed class OrderLinesHandler(Orders orders) : IWorkBatchHandler
{
    public async Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(
        IReadOnlyList<WorkItem> items,
        CancellationToken cancellationToken)
    {
        LineChange[] changes = [.. items.Select(item => LineChange.Parse(item.Payload!))];
        var results = new WorkHandlerResult[items.Count];
        IGrouping<long, int>[] byOrder = [.. Enumerable.Range(0, items.Count).GroupBy(i => changes[i].Order)];

        Console.WriteLine($"One call with {items.Count} changes of {byOrder.Length} orders.");

        foreach (IGrouping<long, int> order in byOrder)
        {
            // An order that fails retries its own lines alone; a throw would fail the whole batch.
            bool applied = await orders.TryApplyAsync(order.Key, order.Select(i => changes[i]), cancellationToken);

            foreach (int i in order)
            {
                results[i] = applied ? WorkHandlerResult.Completed : WorkHandlerResult.Retry("Its order is locked.");
            }
        }

        return results;
    }
}
