namespace Moltaro.Work.Samples.Metrics;

// The handler of product-search: the key names a product, and the handler rebuilds its search entry from the product's
// current rows. The search index of product 2 is busy at the first attempt, so that item asks for a retry once.
internal sealed class SearchEntryHandler : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        if (item.Key == "product-2" && item.Attempt == 1)
        {
            Console.WriteLine($"The search index is busy for {item.Key}, attempt {item.Attempt}: a retry.");

            return Task.FromResult(WorkHandlerResult.Retry("The search index is busy."));
        }

        Console.WriteLine($"Rebuilding the search entry of {item.Key}, attempt {item.Attempt}.");

        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
