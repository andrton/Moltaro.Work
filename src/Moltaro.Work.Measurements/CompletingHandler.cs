namespace Moltaro.Work.Measurements;

// The handler of the drains: it completes each item at once, so that a drain measures the library and its database.
internal sealed class CompletingHandler : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
