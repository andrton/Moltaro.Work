using System.Collections.Concurrent;

namespace Moltaro.Work.Tests.Doubles;

// A handler that tells a test when the attempt of an item started, with its token, and when that token was cancelled.
// It waits until its token is cancelled and then completes, as a handler does that stops its work when asked to; the
// items it is given complete at once instead.
internal sealed class CancellableHandler(params long[] completingAtOnce) : IWorkHandler
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<CancellationToken>> _started = new();

    private readonly ConcurrentDictionary<long, TaskCompletionSource> _cancelled = new();

    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Started(item.Id).TrySetResult(cancellationToken);
        cancellationToken.Register(() => Cancelled(item.Id).TrySetResult());

        if (completingAtOnce.Contains(item.Id))
        {
            return WorkHandlerResult.Completed;
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        return WorkHandlerResult.Completed;
    }

    // The token of the attempt of the item, once it started.
    public Task<CancellationToken> StartedAsync(long itemId, CancellationToken cancellationToken)
    {
        return Started(itemId).Task.WaitAsync(cancellationToken);
    }

    // Completes once the token of the attempt of the item was cancelled.
    public Task CancelledAsync(long itemId, CancellationToken cancellationToken)
    {
        return Cancelled(itemId).Task.WaitAsync(cancellationToken);
    }

    private TaskCompletionSource<CancellationToken> Started(long itemId)
    {
        return _started.GetOrAdd(itemId, _ => new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private TaskCompletionSource Cancelled(long itemId)
    {
        return _cancelled.GetOrAdd(itemId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
