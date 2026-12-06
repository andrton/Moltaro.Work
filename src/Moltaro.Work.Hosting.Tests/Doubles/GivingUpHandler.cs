namespace Moltaro.Work.Hosting.Tests.Doubles;

// A handler that records each item with the provider of its scope and gives it up with Reason, and records each report
// of a dead item with the provider of its scope.
internal sealed class GivingUpHandler(IServiceProvider services, HandledItems handled) : IWorkHandler
{
    public const string Reason = "The balance is gone.";

    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        handled.Start(new HandledItem(item, services, cancellationToken));
        handled.End(item.Id);

        return Task.FromResult(WorkHandlerResult.GiveUp(Reason));
    }

    public Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        handled.Report(new ReportedItem(item, reason, services));

        return Task.CompletedTask;
    }
}
