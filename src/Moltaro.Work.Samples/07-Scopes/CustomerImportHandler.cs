namespace Moltaro.Work.Samples.Scopes;

// The handler of customer-imports: the payload names the file to import, the scope the customer. To show what runs
// beside what, the first import of customer-1 to start waits until the import of customer-2 has started: that can only
// happen beside it, because the worker never claims the other import of customer-1 while one is held.
internal sealed class CustomerImportHandler(int importCount) : IWorkHandler
{
    private readonly TaskCompletionSource _otherCustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _allImported = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Changed only by Interlocked, from both lanes.
    private int _imported;

    // Completes once every import the sample enqueued has run.
    public Task AllImported => _allImported.Task;

    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Started importing {item.Payload} of {item.Scope}, item {item.Id}.");

        if (item.Scope == "customer-2")
        {
            _otherCustomerStarted.TrySetResult();
        }
        else if (!_otherCustomerStarted.Task.IsCompleted)
        {
            await _otherCustomerStarted.Task.WaitAsync(cancellationToken);
        }

        Console.WriteLine($"Imported {item.Payload} of {item.Scope}, item {item.Id}.");

        if (Interlocked.Increment(ref _imported) == importCount)
        {
            _allImported.TrySetResult();
        }

        return WorkHandlerResult.Completed;
    }
}
