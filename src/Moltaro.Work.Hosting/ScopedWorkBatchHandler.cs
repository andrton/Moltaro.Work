using Microsoft.Extensions.DependencyInjection;

namespace Moltaro.Work.Hosting;

// The batch handler of a worker that AddWorkBatchWorker registers: for every batch, and for every report of a dead item,
// it creates a scope of the container and runs the application's batch handler resolved in it, so that the handler and
// its scoped services serve that one call.
internal sealed class ScopedWorkBatchHandler<THandler>(IServiceScopeFactory scopes) : IWorkBatchHandler
    where THandler : class, IWorkBatchHandler
{
    public async Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(IReadOnlyList<WorkItem> items, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        THandler handler = scope.ServiceProvider.GetRequiredService<THandler>();

        return await handler.HandleAsync(items, cancellationToken).ConfigureAwait(false);
    }

    // Called through the interface, so that a handler without a HandleDeadAsync of its own runs the default, which does
    // nothing.
    public async Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IWorkBatchHandler handler = scope.ServiceProvider.GetRequiredService<THandler>();

        await handler.HandleDeadAsync(item, reason, cancellationToken).ConfigureAwait(false);
    }
}
