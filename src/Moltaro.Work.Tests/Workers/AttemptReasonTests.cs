using Moltaro.Signals;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Workers;

// The reason that the worker writes with a retry or a give-up (W13): the handler's own, the text of the exception of a
// failure, or a fixed sentence for a retry without a reason; U+0000 and each unpaired surrogate replaced with U+FFFD, so
// that every provider stores it, and at most 4000 characters, never cut inside a surrogate pair. AttemptEnded reports
// the reason as it was written.
public sealed class AttemptReasonTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    // The longest a case waits for what a right worker does at once, so that a wrong one fails the case instead of
    // holding the run.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reason_of_4001_characters_is_written_cut_to_4000(bool giveUp)
    {
        var store = new HandOutWorkStore();
        string reason = new('r', 4001);
        WorkHandlerResult result = giveUp ? WorkHandlerResult.GiveUp(reason) : WorkHandlerResult.Retry(reason);

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, (_, _) => Task.FromResult(result));

        Assert.Equal(reason[..4000], Assert.Single(store.Reasons));
        Assert.Equal(reason[..4000], ended.Reason);
    }

    // The 4000th character is the high half of a pair, so the 4000 characters would end inside it.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_reason_whose_4000th_character_begins_a_surrogate_pair_is_written_cut_to_3999()
    {
        var store = new HandOutWorkStore();
        string reason = new string('r', 3999) + "\U0001F600" + "s";

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(
            store,
            (_, _) => Task.FromResult(WorkHandlerResult.Retry(reason)));

        Assert.Equal(new string('r', 3999), Assert.Single(store.Reasons));
        Assert.Equal(new string('r', 3999), ended.Reason);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_null_result_is_written_as_the_failure_that_the_handler_returned_no_result()
    {
        var store = new HandOutWorkStore();

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, (_, _) => Task.FromResult<WorkHandlerResult>(null!));

        InvalidOperationException failure = Assert.IsType<InvalidOperationException>(ended.Exception);
        Assert.Equal("The handler returned no result.", failure.Message);
        Assert.Equal(WorkAttemptOutcomeEnum.Retried, ended.Outcome);
        Assert.Equal(failure.ToString(), Assert.Single(store.Reasons));
        Assert.Equal(failure.ToString(), ended.Reason);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_retry_without_a_reason_is_written_as_the_sentence_that_the_handler_asked_for_a_retry()
    {
        var store = new HandOutWorkStore();

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, (_, _) => Task.FromResult(WorkHandlerResult.Retry()));

        Assert.Equal("The handler asked for a retry.", Assert.Single(store.Reasons));
        Assert.Equal("The handler asked for a retry.", ended.Reason);
        Assert.Null(ended.Exception);
    }

    // An exception's text is the application's, and may hold what no provider stores.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task An_exception_text_with_U0000_and_an_unpaired_surrogate_is_written_with_U_FFFD_in_their_place()
    {
        var store = new HandOutWorkStore();
        var failure = new InvalidOperationException("The file a\0b.csv is locked by \uD800.");

        WorkAttemptEndedEventArgs ended = await RunOneAttemptAsync(store, (_, _) => throw failure);

        string written = failure.ToString().Replace('\0', '�').Replace('\uD800', '�');
        Assert.Contains("a�b.csv is locked by �.", written, StringComparison.Ordinal);
        Assert.Equal(written, Assert.Single(store.Reasons));
        Assert.Equal(written, ended.Reason);
        Assert.Same(failure, ended.Exception);
    }

    // Runs a worker of one item until the attempt of that item ended, then stops it.
    private static async Task<WorkAttemptEndedEventArgs> RunOneAttemptAsync(
        HandOutWorkStore store,
        Func<WorkItem, CancellationToken, Task<WorkHandlerResult>> handle)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        store.HandOut(Balances, itemId: 7);
        await using SignalHost signals = LoopbackSignalHost.Create();
        var worker = new WorkWorker(new WorkClient(store, signals), Balances, new DelegateHandler(handle));
        var ended = new TaskCompletionSource<WorkAttemptEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.AttemptEnded += (_, attempt) => ended.TrySetResult(attempt);
        using var stop = new CancellationTokenSource();

        Task run = worker.RunAsync(stop.Token);
        WorkAttemptEndedEventArgs attempt = await ended.Task.WaitAsync(deadline.Token);
        await stop.CancelAsync();
        await run.WaitAsync(deadline.Token);

        return attempt;
    }
}
