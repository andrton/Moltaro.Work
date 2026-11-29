namespace Moltaro.Work.Samples.Retries;

// The handler of invoice-exports, which exports the current state of the invoice its item's key names. The export
// target is busy at the first attempt, so the handler asks for a retry with its reason instead of failing: the item is
// due again after the queue's backoff, and the next attempt completes it. Invoice 43 of the sample was deleted and can
// never be exported, so the handler gives its item up at once, with the reason, instead of spending the queue's
// attempts on it.
internal sealed class InvoiceExportHandler : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        if (item.Key == "invoice-43")
        {
            Console.WriteLine($"Exporting {item.Key}: the invoice was deleted, so the handler gives the item up.");

            return Task.FromResult(WorkHandlerResult.GiveUp("Invoice 43 was deleted: there is nothing to export."));
        }

        if (item.Attempt == 1)
        {
            Console.WriteLine($"Exporting {item.Key}, attempt 1: the target is busy, so the handler asks for a retry.");

            return Task.FromResult(WorkHandlerResult.Retry("The export target is busy."));
        }

        Console.WriteLine($"Exporting {item.Key}, attempt {item.Attempt}: exported.");

        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
