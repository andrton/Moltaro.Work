using System.Diagnostics.Metrics;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// The client's now from which a worker counts a due time that it learned without a look, and so the time of its
// hand-on (rule 3 of concept section 3, the remarks of WorkWorker.RunAsync): the due time of a retry counts from before
// the retries metric is measured, so that a slow collector does not move it; the next due time of a claim counts from
// after the claim's answer, so that a claim in flight makes a hand-on late by its round trip and never early. In each
// case the one lane is busy when the time is known, so the worker arms a hand-on, and its timer shows the time. The
// store is a double, and the worker's FakeClock moves only where a case moves it.
public sealed class DueTimeTests
{
    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    // One lane, a pending report, and item 7, which fails, and item 8: the claim of item 7 reports more claimable work.
    // The retry is written due 5 seconds after its write; a collector of moltaro.work.retries then takes 2 seconds of
    // the clock. The lane that the retry freed takes the report first, which holds the lane, so the claim after it
    // finds no lane free, and no claim and no look replaces the retry's due time. The hand-on comes at that time, not 2
    // seconds later.
    [Fact]
    public async Task A_busy_worker_hands_on_a_retry_at_its_delay_after_the_write_however_long_a_collector_of_the_retries_metric_takes()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var queue = new WorkQueue(
            "due-time-retried-invoices",
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { RetryDelay = TimeSpan.FromSeconds(5) });
        TimeSpan collecting = TimeSpan.FromSeconds(2);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        var store = new HandOutWorkStore { Clock = clock };
        store.HandOut(queue, itemId: 7);
        store.HandOut(queue, itemId: 8);
        store.AddReport(queue, itemId: 9, "The invoice is gone.");
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var reportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => throw new InvalidOperationException("The invoice is locked."),
            (_, _, _) =>
            {
                reportStarted.TrySetResult();

                return release.Task;
            });
        using MeterListener collector = StartSlowCollector(queue, clock, collecting);
        var worker = new WorkWorker(new WorkClient(store, signals, clock), queue, handler);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);

        try
        {
            await reportStarted.Task.WaitAsync(cancellationToken);

            // The hand-on is the only timer due this early: a right worker arms it at the retry's due time, a worker
            // that read its now after the collector 2 seconds later.
            await clock.WaitForTimerAsync(start + collecting + queue.RetryDelay, cancellationToken);
            Assert.True(clock.IsTimerDueBy(start + queue.RetryDelay));
        }
        finally
        {
            await stop.CancelAsync();
            release.TrySetResult();
            await run.WaitAsync(cancellationToken);
        }
    }

    // One lane and item 7, which holds it. The claim reads its now, its answer comes 1 second later by the clock, and
    // it says that the next waiting item falls due 2 seconds after the claim's now. The worker counts those 2 seconds
    // from the answer, so its hand-on comes at the claim's now plus 3 seconds; counted from the time it sent the claim,
    // it would come a second before the database's due time.
    [Fact]
    public async Task A_busy_worker_counts_the_next_due_time_of_its_claim_from_the_answer_and_not_from_the_time_it_sent_the_claim()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var queue = new WorkQueue("due-time-claimed-invoices", WorkShapeEnum.Coalescing);
        TimeSpan roundTrip = TimeSpan.FromSeconds(1);
        TimeSpan untilDue = TimeSpan.FromSeconds(2);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        var store = new HandOutWorkStore
        {
            Clock = clock,
            UntilDue = untilDue,
            DuringClaim = () => clock.Advance(roundTrip),
        };
        store.HandOut(queue, itemId: 7);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
        {
            started.TrySetResult();

            return release.Task;
        });
        var worker = new WorkWorker(new WorkClient(store, signals, clock), queue, handler);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);

        try
        {
            await started.Task.WaitAsync(cancellationToken);

            // The hand-on is the only timer due this early, the first heartbeat coming 10 seconds after the claim.
            DateTimeOffset handOn = start + roundTrip + untilDue;
            await clock.WaitForTimerAsync(handOn, cancellationToken);
            Assert.False(clock.IsTimerDueBy(handOn - TimeSpan.FromTicks(1)));
        }
        finally
        {
            await stop.CancelAsync();
            release.TrySetResult(WorkHandlerResult.Completed);
            await run.WaitAsync(cancellationToken);
        }
    }

    // A collector of the queue's measurements of moltaro.work.retries whose work takes "collecting" of the clock: it
    // advances the clock inside each measurement, on the worker's loop, as time passes while a slow collector runs. The
    // case disposes it.
    private static MeterListener StartSlowCollector(WorkQueue queue, FakeClock clock, TimeSpan collecting)
    {
        var collector = new MeterListener();
        collector.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == WorkMetrics.MeterName && instrument.Name == "moltaro.work.retries")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        collector.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "moltaro.work.queue" && Equals(tag.Value, queue.Name))
                {
                    clock.Advance(collecting);
                }
            }
        });

        collector.Start();

        return collector;
    }

    private static CancellationTokenSource StartDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }
}
