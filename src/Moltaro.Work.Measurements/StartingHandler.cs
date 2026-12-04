using System.Diagnostics;
using System.Threading.Channels;

namespace Moltaro.Work.Measurements;

// The handler of the measured times: it notes when each attempt starts, as a timestamp of Stopwatch, and completes at
// once. The worker runs it on its lanes while the measurement reads, so both may happen on any thread.
internal sealed class StartingHandler : IWorkHandler
{
    private readonly Channel<long> _starts = Channel.CreateUnbounded<long>();

    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        _starts.Writer.TryWrite(Stopwatch.GetTimestamp());

        return Task.FromResult(WorkHandlerResult.Completed);
    }

    // The timestamp of the next attempt's start, in the order the attempts started.
    public ValueTask<long> NextStartAsync(CancellationToken cancellationToken)
    {
        return _starts.Reader.ReadAsync(cancellationToken);
    }
}
