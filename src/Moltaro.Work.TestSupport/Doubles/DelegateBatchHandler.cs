namespace Moltaro.Work.TestSupport.Doubles;

// A batch handler whose calls run the function a case gives it, so that each case states its handler where it uses it,
// and whose reports of dead items run the second function, or do nothing, as the default does, when the case gives
// none.
public sealed class DelegateBatchHandler(
    Func<IReadOnlyList<WorkItem>, CancellationToken, Task<IReadOnlyList<WorkHandlerResult>>> handle,
    Func<WorkItem, string, CancellationToken, Task>? handleDead = null) : IWorkBatchHandler
{
    public Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(IReadOnlyList<WorkItem> items, CancellationToken cancellationToken)
    {
        return handle(items, cancellationToken);
    }

    public Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        return handleDead is null ? Task.CompletedTask : handleDead(item, reason, cancellationToken);
    }
}
