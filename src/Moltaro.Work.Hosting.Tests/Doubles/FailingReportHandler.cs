namespace Moltaro.Work.Hosting.Tests.Doubles;

// A handler that gives up every item, and whose every report of a dead item fails with Failure.
internal sealed class FailingReportHandler : IWorkHandler
{
    public static readonly InvalidOperationException Failure = new("The ledger of dead balances is locked.");

    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        return Task.FromResult(WorkHandlerResult.GiveUp("The balance is gone."));
    }

    public Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        throw Failure;
    }
}
