namespace Moltaro.Work.TestSupport.Doubles;

// A handler whose attempts and whose reports of dead items run the functions a case gives it, so that each case states
// both where it uses them. DelegateHandler, which has no HandleDeadAsync of its own, stands for a handler that keeps the
// default.
public sealed class DelegateReportHandler(
    Func<WorkItem, CancellationToken, Task<WorkHandlerResult>> handle,
    Func<WorkItem, string, CancellationToken, Task> handleDead) : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        return handle(item, cancellationToken);
    }

    public Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        return handleDead(item, reason, cancellationToken);
    }
}
