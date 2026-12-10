namespace Moltaro.Work.Measurements;

// The batch handler of the drains of a batch handler: it completes every item of its batch at once, so that a drain
// measures the library and its database, as CompletingHandler does for one item.
internal sealed class CompletingBatchHandler : IWorkBatchHandler
{
    public Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(IReadOnlyList<WorkItem> items, CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkHandlerResult> results = Enumerable.Repeat(WorkHandlerResult.Completed, items.Count).ToArray();

        return Task.FromResult(results);
    }
}
