using Microsoft.Extensions.DependencyInjection;

namespace Moltaro.Work.Hosting;

// The handler of a worker that AddWorkWorker registers: for every item it creates a scope of the container and runs the
// application's handler resolved in it, so that the handler and its scoped services serve that one item.
internal sealed class ScopedWorkHandler<THandler>(IServiceScopeFactory scopes) : IWorkHandler
    where THandler : class, IWorkHandler
{
    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        THandler handler = scope.ServiceProvider.GetRequiredService<THandler>();

        return await handler.HandleAsync(item, cancellationToken).ConfigureAwait(false);
    }
}
