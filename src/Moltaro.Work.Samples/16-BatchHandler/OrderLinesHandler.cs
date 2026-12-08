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
        var results = new WorkHandlerResult[items.Count];
        var changes = new LineChange?[items.Count];

        for (int i = 0; i < items.Count; i++)
        {
            // An item that fails gets a result of its own; a throw would fail the whole batch.
            changes[i] = LineChange.TryParse(items[i].Payload);

            if (changes[i] is null)
            {
                results[i] = WorkHandlerResult.GiveUp("The payload is not a line change.");
            }
        }

        IGrouping<long, int>[] byOrder =
            [.. Enumerable.Range(0, items.Count).Where(i => changes[i] is not null).GroupBy(i => changes[i]!.Order)];

        Console.WriteLine($"One call with {items.Count} changes of {byOrder.Length} orders.");

        foreach (IGrouping<long, int> order in byOrder)
        {
            // An order that fails retries its own lines alone.
            bool applied = await orders.TryApplyAsync(order.Key, order.Select(i => changes[i]!), cancellationToken);

            foreach (int i in order)
            {
                results[i] = applied ? WorkHandlerResult.Completed : WorkHandlerResult.Retry("Its order is locked.");
            }
        }

        return results;
    }
}
