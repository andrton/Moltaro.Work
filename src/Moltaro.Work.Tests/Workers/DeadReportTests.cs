using System.Collections.Concurrent;
using Moltaro.Signals;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// The report of a dead item in the worker's loop (rule 13 of concept section 3, IWorkHandler.HandleDeadAsync and the
// remarks of WorkWorker.RunAsync): a due report goes before a claim on a lane that frees; its token is cancelled at the
// end of its lease, as LeasePolicy gives it from the take; a report that failed raises Failed with its item and delays
// no pass, and none after the stop began, when no report is taken; and a give-up whose result was lost, or a completion
// of a report that failed, leaves the report to be taken again. The store is a double whose reports fall due by the
// worker's FakeClock, so a case moves one clock.
public sealed class DeadReportTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    private static readonly InvalidOperationException Failure = new("The ledger of dead balances is locked.");

    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    // One lane: the claim of item 7 reports more claimable work, so the lane that its give-up frees would claim item 8;
    // the report of item 7, due at that give-up, goes first.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_due_report_goes_before_a_claim_on_the_lane_that_its_give_up_freed()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.HandOut(Balances, itemId: 7);
        store.HandOut(Balances, itemId: 8);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var calls = new ConcurrentQueue<string>();
        var claimedLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (item, _) =>
            {
                calls.Enqueue($"attempt {item.Id}");

                if (item.Id == 7)
                {
                    return Task.FromResult(WorkHandlerResult.GiveUp("The balance is gone."));
                }

                claimedLast.TrySetResult();

                return Task.FromResult(WorkHandlerResult.Completed);
            },
            (item, _, _) =>
            {
                calls.Enqueue($"report {item.Id}");

                return Task.CompletedTask;
            });
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        await claimedLast.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(["attempt 7", "report 7", "attempt 8"], calls);
    }

    // The report was pending before the worker started, so its take is sent while the clock still shows the start.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_reports_token_is_cancelled_at_the_end_of_its_lease_from_its_take()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        var store = new HandOutWorkStore { Clock = clock };
        store.AddReport(Balances, itemId: 7, "The balance is gone.");
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            async (_, _, token) =>
            {
                started.TrySetResult(token);
                token.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var options = new WorkWorkerOptions();
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        CancellationToken token = await started.Task.WaitAsync(cancellationToken);

        DateTimeOffset leaseEnd = start + options.LeaseDuration;
        await clock.WaitForTimerAsync(leaseEnd, cancellationToken);
        clock.Advance(leaseEnd - TimeSpan.FromTicks(1) - clock.GetUtcNow());
        Assert.False(token.IsCancellationRequested);

        clock.Advance(TimeSpan.FromTicks(1));
        await cancelled.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);
    }

    // One lane: after the give-up of item 7 its report takes the lane and fails. The worker raises Failed with the item
    // and claims item 8 at once on the lane that the report freed, while the clock stays where it was: no failure delay
    // holds the claim back.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_report_that_threw_raises_Failed_with_its_item_and_delays_no_pass()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.HandOut(Balances, itemId: 7);
        store.HandOut(Balances, itemId: 8);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var claimedLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (item, _) =>
            {
                if (item.Id == 7)
                {
                    return Task.FromResult(WorkHandlerResult.GiveUp("The balance is gone."));
                }

                claimedLast.TrySetResult();

                return Task.FromResult(WorkHandlerResult.Completed);
            },
            (_, _, _) => throw Failure);
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler);
        var failed = new TaskCompletionSource<WorkWorkerFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Failed += (_, args) => failed.TrySetResult(args);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkWorkerFailedEventArgs failure = await failed.Task.WaitAsync(cancellationToken);
        await claimedLast.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Same(Failure, failure.Exception);
        Assert.NotNull(failure.Item);
        Assert.Equal(7, failure.Item.Id);
        Assert.Equal([7L], store.PendingReports);
    }

    // One lane and two pending reports: the worker takes one, whose call stops when its token is cancelled. The stop
    // cancels it; the call then fails, which raises nothing, and the report stays pending. The lane it freed takes
    // nothing, because no take comes after the stop began.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_report_that_the_stop_cancelled_raises_no_Failed_stays_pending_and_no_report_is_taken_after_the_stop_began()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        var store = new HandOutWorkStore { Clock = clock };
        store.AddReport(Balances, itemId: 7, "The balance is gone.");
        store.AddReport(Balances, itemId: 8, "The balance is gone.");
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            async (item, _, token) =>
            {
                started.TrySetResult(item.Id);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler);
        int failures = 0;
        worker.Failed += (_, _) => Interlocked.Increment(ref failures);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        Assert.Equal(7, await started.Task.WaitAsync(cancellationToken));
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(0, Volatile.Read(ref failures));
        Assert.Equal(1, store.Takes);
        Assert.Equal([7L, 8L], store.PendingReports);
    }

    // The give-up of item 7 committed, with its report, and then failed, as when the connection broke before the
    // result came back. The worker raises Failed without an item, and its look after the failure delay finds the report
    // due and takes it.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_give_up_whose_result_was_lost_leaves_its_report_to_be_taken_after_the_failure_delay()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        var store = new HandOutWorkStore { Clock = clock, GiveUpException = new UnreachableDatabaseException() };
        store.HandOut(Balances, itemId: 7);
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var reported = new TaskCompletionSource<(WorkItem Item, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.GiveUp("The balance is gone.")),
            (item, reason, _) =>
            {
                reported.TrySetResult((item, reason));

                return Task.CompletedTask;
            });
        var options = new WorkWorkerOptions();
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        var failed = new TaskCompletionSource<WorkWorkerFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Failed += (_, args) => failed.TrySetResult(args);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkWorkerFailedEventArgs failure = await failed.Task.WaitAsync(cancellationToken);
        Assert.Same(store.GiveUpException, failure.Exception);
        Assert.Null(failure.Item);

        await clock.WaitForTimersAsync(1, start + options.FailureDelay, cancellationToken);
        clock.Advance(options.FailureDelay);
        (WorkItem item, string reason) = await reported.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Equal(7, item.Id);
        Assert.Equal("The balance is gone.", reason);
        Assert.Empty(store.PendingReports);
    }

    // The call succeeds, and the completion of the report fails and writes nothing. The worker raises Failed without an
    // item, as for a write that failed, and the report, leased at its take, is taken again at the end of that lease and
    // called again; that completion succeeds.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_completion_of_a_report_that_failed_leaves_the_report_to_be_taken_again_after_its_lease()
    {
        using CancellationTokenSource deadline = StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        var store = new HandOutWorkStore { Clock = clock, CompleteReportException = new UnreachableDatabaseException() };
        store.AddReport(Balances, itemId: 7, "The balance is gone.");
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        int calls = 0;
        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    secondCall.TrySetResult();
                }

                return Task.CompletedTask;
            });
        var options = new WorkWorkerOptions();
        var worker = new WorkWorker(new WorkClient(store, signals, clock), Balances, handler, options);
        var failed = new TaskCompletionSource<WorkWorkerFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Failed += (_, args) => failed.TrySetResult(args);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkWorkerFailedEventArgs failure = await failed.Task.WaitAsync(cancellationToken);
        Assert.Same(store.CompleteReportException, failure.Exception);
        Assert.Null(failure.Item);
        Assert.Equal([7L], store.PendingReports);
        store.CompleteReportException = null;

        // The look after the failure delay finds the report leased until the end of its lease, and waits for that.
        await clock.WaitForTimersAsync(1, start + options.FailureDelay, cancellationToken);
        clock.Advance(options.FailureDelay);
        await clock.WaitForTimersAsync(1, start + options.LeaseDuration, cancellationToken);
        Assert.Equal(1, Volatile.Read(ref calls));

        clock.Advance(options.LeaseDuration - options.FailureDelay);
        await secondCall.Task.WaitAsync(cancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(cancellationToken);

        Assert.Empty(store.PendingReports);
    }

    private static CancellationTokenSource StartDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }
}
