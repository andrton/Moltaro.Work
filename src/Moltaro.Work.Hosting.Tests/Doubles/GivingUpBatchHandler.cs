namespace Moltaro.Work.Hosting.Tests.Doubles;

// A batch handler that records each item of its batch with the provider of its scope and gives them all up with
// Reason, and records each report of a dead item with the provider of its scope.
internal sealed class GivingUpBatchHandler(IServiceProvider services, HandledItems handled) : IWorkBatchHandler
{
    public const string Reason = "The balance is gone.";

    public Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(IReadOnlyList<WorkItem> items, CancellationToken cancellationToken)
    {
        foreach (WorkItem item in items)
        {
            handled.Start(new HandledItem(item, services, cancellationToken));
            handled.End(item.Id);
        }

        return Task.FromResult<IReadOnlyList<WorkHandlerResult>>([.. items.Select(_ => WorkHandlerResult.GiveUp(Reason))]);
    }

    public Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        handled.Report(new ReportedItem(item, reason, services));

        return Task.CompletedTask;
    }
}
