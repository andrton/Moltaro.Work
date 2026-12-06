using System.Diagnostics;
using System.Threading.Channels;

namespace Moltaro.Work.Samples.WakeWithoutEnqueue;

// The handler of admin-jobs: the payload names a job that an administrator started with a command-line tool, and the
// handler runs it. It tells the sample when it started each run, so that the sample prints the time from the wake to
// the start of the tool's run. A run that an interrupted earlier run of the samples left waiting starts first.
internal sealed class AdminJobHandler : IWorkHandler
{
    // The id of each run that the handler started, with the Stopwatch timestamp of its start, in the order of the
    // starts.
    private readonly Channel<(long RunId, long StartedAt)> _starts = Channel.CreateUnbounded<(long RunId, long StartedAt)>();

    // Completes with the Stopwatch timestamp at which the handler started the run with the id runId.
    public async Task<long> StartedAsync(long runId, CancellationToken cancellationToken)
    {
        while (true)
        {
            (long id, long startedAt) = await _starts.Reader.ReadAsync(cancellationToken);

            if (id == runId)
            {
                return startedAt;
            }
        }
    }

    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        _starts.Writer.TryWrite((item.Id, Stopwatch.GetTimestamp()));

        Console.WriteLine($"The worker starts run {item.Id}: {item.Payload}.");

        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
