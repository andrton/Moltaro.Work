namespace Moltaro.Work.Hosting.Tests.Doubles;

// A batch handler that records each item of its batch with the provider of its scope, and completes them all.
internal sealed class CompletingBatchHandler(IServiceProvider services, HandledItems handled) : IWorkBatchHandler
{
    public Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(IReadOnlyList<WorkItem> items, CancellationToken cancellationToken)
    {
        foreach (WorkItem item in items)
        {
            handled.Start(new HandledItem(item, services, cancellationToken));
            handled.End(item.Id);
        }

        return Task.FromResult<IReadOnlyList<WorkHandlerResult>>([.. items.Select(_ => WorkHandlerResult.Completed)]);
    }
}
