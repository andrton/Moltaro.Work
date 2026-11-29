using Microsoft.Extensions.Hosting;

namespace Moltaro.Work.Samples.Deployment;

// The handler of shipping-labels in the worker service: the key names an order, and the handler prints the order's
// shipping label from its current state. Because the sample ends here, it then stops the worker service.
internal sealed class ShippingLabelHandler(IHostApplicationLifetime lifetime) : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Console.WriteLine($"The worker service prints the shipping label of {item.Key}, attempt {item.Attempt}.");

        lifetime.StopApplication();

        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
