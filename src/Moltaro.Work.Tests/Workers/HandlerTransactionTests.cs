using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// The handler's transaction (the remarks of WorkWorker.RunAsync and of WorkItem.Transaction), over the steps that
// HandOutWorkStore records: in a queue whose HandleInTransaction is on, the worker begins a transaction for each
// attempt that runs the handler, gives it to the handler, writes the outcome of a result in it with the arguments it
// would write without the option, commits it and then wakes the queues that the handler enqueued into. A write that the
// fence refuses rolls it back and wakes nothing. Whatever fails before the commit disposes the transaction before the
// failure is written in a transaction of the store's own; a commit that fails is a failure of the worker, which leaves
// the item to its lease. Every path disposes the transaction and then its connection.
public sealed class HandlerTransactionTests
{
    private static readonly WorkQueue Balances =
        new("balances", WorkShapeEnum.Coalescing, new WorkQueueOptions { HandleInTransaction = true });

    // The same queue without the option.
    private static readonly WorkQueue BalancesWithout = new("balances", WorkShapeEnum.Coalescing);

    // The queue that the handlers enqueue into, whose wake RecordingSignals adds to the steps.
    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    private const string MailWake = "wake moltaro.work.mail";

    private static readonly InvalidOperationException Failure = new("The balance is locked.");

    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task With_the_option_the_worker_begins_hands_the_transaction_to_the_handler_writes_in_it_commits_it_and_wakes_after_the_commit()
    {
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, Balances, async (item, token) =>
        {
            store.AddStep("handler");
            Assert.Same(Assert.Single(store.Begun), item.Transaction!.DbTransaction);
            await item.Transaction.EnqueueAsync(Mail, payload: "{}", cancellationToken: token);

            return WorkHandlerResult.Completed;
        });

        FakeDbTransaction begun = Assert.Single(store.Begun);
        Assert.Same(begun, Assert.Single(store.Enqueues));
        Assert.Same(begun, Assert.Single(store.Writes).Transaction);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, ended.Outcome);
        Assert.Null(ended.Item.Transaction);

        // The disposes follow the commit, the transaction's before its connection's, and the wake follows them, so that
        // the attempt's connection is free while the wake waits for the signal host's answer.
        Assert.Equal(["begin", "handler", "complete in the transaction", "commit", "dispose", "dispose connection", MailWake], store.Steps);
    }

    [Fact]
    public async Task Without_the_option_the_worker_begins_no_transaction_and_the_handler_gets_none()
    {
        var store = new HandOutWorkStore();
        store.HandOut(BalancesWithout, itemId: 7);
        WorkItem? handled = null;

        await RunOneAttemptAsync(store, BalancesWithout, (item, _) =>
        {
            handled = item;

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        Assert.Null(handled!.Transaction);
        Assert.Empty(store.Begun);
        Assert.Equal(["complete"], store.Steps);
    }

    // After the stop a retry and a give-up are written as a release, which commits the handler's writes as well.
    [Theory]
    [InlineData("completed", false)]
    [InlineData("retry", false)]
    [InlineData("give-up", false)]
    [InlineData("defer", false)]
    [InlineData("completed", true)]
    [InlineData("retry", true)]
    [InlineData("give-up", true)]
    [InlineData("defer", true)]
    public async Task A_result_makes_the_same_write_with_the_option_as_without_it_but_in_the_transaction(string result, bool afterTheStop)
    {
        WorkHandlerResult handlerResult = result switch
        {
            "completed" => WorkHandlerResult.Completed,
            "retry" => WorkHandlerResult.Retry("The balance is locked."),
            "give-up" => WorkHandlerResult.GiveUp("The balance is gone."),
            _ => WorkHandlerResult.Defer(TimeSpan.FromMinutes(5)),
        };
        var without = new HandOutWorkStore();
        without.HandOut(BalancesWithout, itemId: 7);
        var with = new HandOutWorkStore();
        with.HandOut(Balances, itemId: 7);

        await RunOneAttemptAsync(without, BalancesWithout, (_, _) => Task.FromResult(handlerResult), afterTheStop);
        await RunOneAttemptAsync(with, Balances, (_, _) => Task.FromResult(handlerResult), afterTheStop);

        FencedWrite off = Assert.Single(without.Writes);
        FencedWrite on = Assert.Single(with.Writes);
        Assert.Null(off.Transaction);
        Assert.Same(Assert.Single(with.Begun), on.Transaction);
        Assert.Equal(off with { Transaction = on.Transaction }, on);
        Assert.Contains("commit", with.Steps);
    }

    [Fact]
    public async Task A_write_that_the_fence_refused_disposes_the_transaction_uncommitted_and_wakes_nothing()
    {
        var store = new HandOutWorkStore { RefusesWrites = true };
        store.HandOut(Balances, itemId: 7);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, Balances, async (item, token) =>
        {
            store.AddStep("handler");
            await item.Transaction!.EnqueueAsync(Mail, payload: "{}", cancellationToken: token);

            return WorkHandlerResult.Completed;
        });

        Assert.Equal(WorkAttemptOutcomeEnum.Refused, ended.Outcome);
        Assert.Equal(["begin", "handler", "complete in the transaction", "dispose", "dispose connection"], store.Steps);
    }

    // A failure of the handler, of an enqueue in its transaction, of the begin or of the outcome's write in the
    // transaction: the transaction and its connection are disposed, and then the failure is written in a transaction of
    // the store's own, a retry before the attempt limit and a give-up at it, with the failure's exception.
    [Theory]
    [InlineData("throw", 3, "retry")]
    [InlineData("throw", 1, "give-up")]
    [InlineData("null", 3, "retry")]
    [InlineData("null", 1, "give-up")]
    [InlineData("enqueue", 3, "retry")]
    [InlineData("enqueue", 1, "give-up")]
    [InlineData("begin", 3, "retry")]
    [InlineData("begin", 1, "give-up")]
    [InlineData("write", 3, "retry")]
    [InlineData("write", 1, "give-up")]
    public async Task A_failure_before_the_commit_disposes_the_transaction_before_the_failure_is_written_in_a_transaction_of_the_store_s_own(
        string failure,
        int attemptLimit,
        string write)
    {
        var queue = new WorkQueue(
            "balances",
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { HandleInTransaction = true, AttemptLimit = attemptLimit });

        await AssertFailureWrittenAfterTheDisposeAsync(queue, failure, afterTheStop: false, write);
    }

    // Once the stop began, a failure is written as a release.
    [Theory]
    [InlineData("throw")]
    [InlineData("null")]
    [InlineData("enqueue")]
    [InlineData("write")]
    public async Task A_failure_before_the_commit_after_the_stop_disposes_the_transaction_before_the_release(string failure)
    {
        await AssertFailureWrittenAfterTheDisposeAsync(Balances, failure, afterTheStop: true, "release");
    }

    // After the server ended the session, the outcome's write fails, and Microsoft.Data.SqlClient's rollback at the
    // transaction's dispose may then throw too, finding the parser broken while the connection still reads Open, as the
    // double's does. Nothing of the transaction can commit, so the attempt is still written as a counted failure, and
    // the worker does not fail.
    [Fact]
    public async Task A_rollback_that_finds_the_connection_closed_after_the_outcome_s_write_failed_still_writes_the_counted_failure()
    {
        var store = new HandOutWorkStore
        {
            TransactionWriteException = Failure,
            DisposeException = new InvalidOperationException("Invalid operation. The connection is closed."),
        };
        store.HandOut(Balances, itemId: 7);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            Balances,
            (_, _) => Task.FromResult(WorkHandlerResult.Completed));

        Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
        Assert.Same(Failure, ended.Exception);
        Assert.Null(store.Writes[^1].Transaction);
        Assert.Equal(["begin", "complete in the transaction", "dispose", "dispose connection", "retry"], store.Steps);
    }

    // The double commits and then throws, as a commit whose result was lost.
    [Fact]
    public async Task A_commit_that_fails_raises_Failed_without_an_item_and_neither_AttemptEnded_nor_a_wake()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        var store = new HandOutWorkStore { CommitException = Failure };
        store.HandOut(Balances, itemId: 7);
        await using SignalHost host = LoopbackSignalHost.Create();
        var signals = new RecordingSignals(host, "moltaro.work.mail", store.AddStep);
        var handler = new DelegateHandler(async (item, token) =>
        {
            store.AddStep("handler");
            await item.Transaction!.EnqueueAsync(Mail, payload: "{}", cancellationToken: token);

            return WorkHandlerResult.Completed;
        });
        var worker = new WorkWorker(new WorkClient(store, signals), Balances, handler);
        var failed = new TaskCompletionSource<WorkWorkerFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attemptsEnded = 0;
        worker.Failed += (_, args) => failed.TrySetResult(args);
        worker.AttemptEnded += (_, _) => Interlocked.Increment(ref attemptsEnded);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkWorkerFailedEventArgs failure = await failed.Task.WaitAsync(deadline.Token);
        await stop.CancelAsync();
        await run.WaitAsync(deadline.Token);

        Assert.Same(Failure, failure.Exception);
        Assert.Null(failure.Item);
        Assert.Equal(0, Volatile.Read(ref attemptsEnded));
        Assert.Equal(["begin", "handler", "complete in the transaction", "commit", "dispose", "dispose connection"], store.Steps);
    }

    [Fact]
    public async Task A_claim_beyond_the_attempt_limit_begins_no_transaction()
    {
        var queue = new WorkQueue(
            "balances",
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { HandleInTransaction = true, AttemptLimit = 1 });
        var store = new HandOutWorkStore();
        store.HandOut(queue, itemId: 7, attempt: 2);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            queue,
            (_, _) => throw new InvalidOperationException("A claim beyond the limit runs no handler."));

        Assert.Equal(WorkAttemptOutcomeEnum.Dead, ended.Outcome);
        Assert.Empty(store.Begun);
        Assert.Equal(["give-up"], store.Steps);
    }

    // Runs one attempt of item 7 that fails as failure says, and checks that the transaction, where one was begun, was
    // disposed before the failure's write, which was written in a transaction of the store's own with the failure's
    // exception.
    private static async Task AssertFailureWrittenAfterTheDisposeAsync(WorkQueue queue, string failure, bool afterTheStop, string write)
    {
        var store = new HandOutWorkStore();
        store.HandOut(queue, itemId: 7);
        string[] handled = ["begin", "handler", "dispose", "dispose connection", write];
        string[] steps;

        switch (failure)
        {
            case "enqueue":
                store.EnqueueException = Failure;
                steps = handled;
                break;
            case "begin":
                store.BeginException = Failure;
                steps = ["begin", write];
                break;
            case "write":
                store.TransactionWriteException = Failure;
                steps = ["begin", "handler", "complete in the transaction", "dispose", "dispose connection", write];
                break;
            default:
                steps = handled;
                break;
        }

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, queue, async (item, token) =>
        {
            store.AddStep("handler");

            if (failure == "throw")
            {
                throw Failure;
            }

            if (failure == "null")
            {
                return null!;
            }

            if (failure == "enqueue")
            {
                // The handler catches the failed enqueue and returns a result, which the worker does not commit. The
                // enqueue takes no token, so that the store fails it also once the stop cancelled the handler's token.
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => item.Transaction!.EnqueueAsync(Mail, payload: "{}", cancellationToken: CancellationToken.None));
            }

            return WorkHandlerResult.Completed;
        }, afterTheStop);

        Assert.Equal(steps, store.Steps);
        Assert.Null(store.Writes[^1].Transaction);

        WorkAttemptOutcomeEnum outcome = write switch
        {
            "retry" => WorkAttemptOutcomeEnum.Retried,
            "give-up" => WorkAttemptOutcomeEnum.Dead,
            _ => WorkAttemptOutcomeEnum.Released,
        };
        Assert.Equal(outcome, ended.Outcome);

        if (failure == "null")
        {
            Assert.Equal("The handler returned no result.", Assert.IsType<InvalidOperationException>(ended.Exception).Message);
        }
        else if (failure == "enqueue")
        {
            Assert.Same(Failure, Assert.IsType<InvalidOperationException>(ended.Exception).InnerException);
        }
        else
        {
            Assert.Same(Failure, ended.Exception);
        }
    }

    // Runs a worker of queue over store until its first attempt ended, then stops it; the wakes of Mail go to the
    // store's steps, and a raise of Failed before the attempt ended fails the case with its exception. With afterTheStop
    // the handler first waits for its token, which the stop cancels once the handler started.
    private static async Task<WorkAttemptEndedEventArgs> RunOneAttemptAsync(
        HandOutWorkStore store,
        WorkQueue queue,
        Func<WorkItem, CancellationToken, Task<WorkHandlerResult>> handle,
        bool afterTheStop = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        await using SignalHost host = LoopbackSignalHost.Create();
        var signals = new RecordingSignals(host, "moltaro.work.mail", store.AddStep);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (item, token) =>
        {
            started.TrySetResult();

            if (afterTheStop)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            return await handle(item, token);
        });
        var worker = new WorkWorker(new WorkClient(store, signals), queue, handler);
        var ended = new TaskCompletionSource<WorkAttemptEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.AttemptEnded += (_, attempt) => ended.TrySetResult(attempt);
        worker.Failed += (_, failure) => ended.TrySetException(failure.Exception);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);

        if (afterTheStop)
        {
            await started.Task.WaitAsync(deadline.Token);
            await stop.CancelAsync();
        }

        WorkAttemptEndedEventArgs attempt = await ended.Task.WaitAsync(deadline.Token);
        await stop.CancelAsync();
        await run.WaitAsync(deadline.Token);

        return attempt;
    }
}
