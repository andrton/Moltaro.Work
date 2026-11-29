namespace Moltaro.Work.TestSupport.Doubles;

// A handler whose attempts run the function a case gives it, so that each case states its handler where it uses it.
public sealed class DelegateHandler(Func<WorkItem, CancellationToken, Task<WorkHandlerResult>> handle) : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        return handle(item, cancellationToken);
    }
}
