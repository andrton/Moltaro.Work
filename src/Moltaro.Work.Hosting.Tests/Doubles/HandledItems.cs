using System.Threading.Channels;

namespace Moltaro.Work.Hosting.Tests.Doubles;

// What the handlers of one container saw, registered there as a singleton: every item a handler started, in order,
// the ids of those whose handler has ended, and every report of a dead item, in order. A test waits for the next
// started item or report; it never polls.
internal sealed class HandledItems
{
    private readonly Channel<HandledItem> _started = Channel.CreateUnbounded<HandledItem>();

    private readonly Channel<ReportedItem> _reported = Channel.CreateUnbounded<ReportedItem>();

    // Guards _ended, which the lanes of a worker and the test reach at once.
    private readonly Lock _lock = new();

    private readonly HashSet<long> _ended = [];

    public void Start(HandledItem item)
    {
        _started.Writer.TryWrite(item);
    }

    public void Report(ReportedItem item)
    {
        _reported.Writer.TryWrite(item);
    }

    public void End(long itemId)
    {
        lock (_lock)
        {
            _ended.Add(itemId);
        }
    }

    public ValueTask<HandledItem> NextStartedAsync(CancellationToken cancellationToken)
    {
        return _started.Reader.ReadAsync(cancellationToken);
    }

    public ValueTask<ReportedItem> NextReportedAsync(CancellationToken cancellationToken)
    {
        return _reported.Reader.ReadAsync(cancellationToken);
    }

    public bool HasEnded(long itemId)
    {
        lock (_lock)
        {
            return _ended.Contains(itemId);
        }
    }
}
