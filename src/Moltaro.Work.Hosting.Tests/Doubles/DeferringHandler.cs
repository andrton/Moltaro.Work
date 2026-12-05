namespace Moltaro.Work.Hosting.Tests.Doubles;

// A handler that defers item 7 for an hour and fails every other item with ThrowingHandler.Failure.
internal sealed class DeferringHandler : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        if (item.Id == 7)
        {
            return Task.FromResult(WorkHandlerResult.Defer(TimeSpan.FromHours(1)));
        }

        throw ThrowingHandler.Failure;
    }
}
