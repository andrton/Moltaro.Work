namespace Moltaro.Work.Samples.Retries;

// The handler of webhook-deliveries, which sends the current state of the order its item's key names to a partner's
// webhook. While the receiver is down, every attempt throws: an exception is a failure, kept as the item's reason, and
// after the queue's attempt limit the item is dead. Once the receiver is up, a delivery completes.
internal sealed class WebhookHandler : IWorkHandler
{
    private readonly TaskCompletionSource<WorkItem> _delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Set by the sample once the receiver is fixed, while the item is dead: a dead item is never claimed, so no handler
    // runs then.
    public bool ReceiverIsUp { get; set; }

    // Completes with the item once a delivery completed it.
    public Task<WorkItem> Delivered => _delivered.Task;

    public Task<WorkHandlerResultEnum> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        if (!ReceiverIsUp)
        {
            Console.WriteLine($"Delivering {item.Key}, attempt {item.Attempt} of {item.Queue.AttemptLimit}: the receiver is down.");

            throw new HttpRequestException("The receiver answered 503 Service Unavailable.");
        }

        Console.WriteLine($"Delivering {item.Key}, attempt {item.Attempt}: delivered.");

        _delivered.TrySetResult(item);

        return Task.FromResult(WorkHandlerResultEnum.Completed);
    }
}
