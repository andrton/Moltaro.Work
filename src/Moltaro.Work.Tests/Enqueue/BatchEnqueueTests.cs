using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// The batch enqueue, WorkTransaction.EnqueueAsync of a list (the guide's A batch enqueue): the checks of the list, of the transaction
// and of each request, in that order, each request checked as a single enqueue checks its arguments and named by its
// index, so that an invalid request writes nothing; the requests in one call of the store, their results in their
// order; and the wake after the commit, once per queue. As in EnqueueTests, a test of a check breaks the check it names
// and every later one, and the store shows that nothing reached it.
public sealed class BatchEnqueueTests : IAsyncDisposable
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    private static readonly WorkQueue Imports = new("imports", WorkShapeEnum.Run, new WorkQueueOptions { Scoped = true });

    private static readonly CancellationToken Cancelled = new(canceled: true);

    // The shortest delay above the longest.
    private static readonly TimeSpan TooLong = TimeSpan.FromDays(3650) + TimeSpan.FromTicks(1);

    // A request that breaks the check of its key, which no case before that check reaches.
    private static readonly WorkEnqueueRequest BrokenKey = new(Mail, Key: "space ", Payload: "");

    private readonly SignalHost _signals = LoopbackSignalHost.Create();

    private readonly RecordingWorkStore _store = new();

    private readonly FakeDbTransaction _dbTransaction = new(new FakeDbConnection());

    private readonly WorkTransaction _transaction;

    public BatchEnqueueTests()
    {
        _transaction = new WorkClient(_store, _signals).Join(_dbTransaction);
    }

    // Each case names a check of the single enqueue and the argument whose name its message carries: a request that
    // breaks that check and passes every earlier one.
    public static TheoryData<string> BrokenRequests =>
    [
        "coalescing item without a key",
        "coalescing item with a payload",
        "log item without a payload",
        "key that breaks the rule",
        "scope that breaks the rule of a key",
        "scope for a queue that is not scoped",
        "payload that breaks its rule",
        "negative delay",
        "delay above 3650 days",
    ];

    public ValueTask DisposeAsync()
    {
        return _signals.DisposeAsync();
    }

    [Fact]
    public void A_null_list_is_refused_first()
    {
        _dbTransaction.Commit();

        Assert.Throws<ArgumentNullException>(
            "requests",
            () => { _ = _transaction.EnqueueAsync(null!, Cancelled); });

        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public void A_list_of_more_than_1000_requests_is_refused_before_the_transaction_and_the_requests_are_checked()
    {
        _dbTransaction.Commit();
        WorkEnqueueRequest[] requests = [.. Enumerable.Repeat(BrokenKey, 1001)];

        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(
            "requests",
            () => { _ = _transaction.EnqueueAsync(requests, Cancelled); });

        Assert.Equal(1001, refused.ActualValue);
        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_after_an_enqueue_whose_task_faulted_or_was_cancelled_is_refused_before_the_requests_are_checked(
        bool cancelled)
    {
        await FailOneBatchAsync(cancelled);

        Assert.Throws<InvalidOperationException>(() => { _ = _transaction.EnqueueAsync([BrokenKey], Cancelled); });

        Assert.Single(_store.EnqueueManyCalls);
    }

    [Fact]
    public void A_batch_in_a_transaction_that_has_ended_is_refused_before_the_requests_are_checked()
    {
        _dbTransaction.Rollback();

        Assert.Throws<InvalidOperationException>(() => { _ = _transaction.EnqueueAsync([BrokenKey], Cancelled); });

        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public void A_batch_in_a_transaction_recycled_for_another_connection_is_refused_before_the_requests_are_checked()
    {
        _dbTransaction.Recycle(new FakeDbConnection());

        Assert.Throws<InvalidOperationException>(() => { _ = _transaction.EnqueueAsync([BrokenKey], Cancelled); });

        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public void A_null_request_is_refused_with_the_name_of_the_list_and_a_message_that_names_its_index()
    {
        WorkEnqueueRequest[] requests = [new(Balances, Key: "invoice-7"), null!, BrokenKey];

        ArgumentNullException refused = Assert.Throws<ArgumentNullException>(
            "requests",
            () => { _ = _transaction.EnqueueAsync(requests, Cancelled); });

        Assert.Contains("Request 1 ", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public void A_request_without_a_queue_is_refused_with_the_name_of_the_list_and_a_message_that_names_its_index()
    {
        WorkEnqueueRequest[] requests = [new(Balances, Key: "invoice-7"), new(null!, Key: "space "), BrokenKey];

        ArgumentNullException refused = Assert.Throws<ArgumentNullException>(
            "requests",
            () => { _ = _transaction.EnqueueAsync(requests, Cancelled); });

        Assert.Contains("Request 1 ", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_store.EnqueueManyCalls);
    }

    // The broken request is the third, after two valid ones and before another broken one: the exception is the one
    // that a single enqueue of its arguments throws, with the name of the list, and its message names the request and
    // the argument.
    [Theory]
    [MemberData(nameof(BrokenRequests))]
    public void A_request_that_breaks_a_check_of_the_single_enqueue_is_refused_as_the_single_enqueue_refuses_it(string check)
    {
        WorkEnqueueRequest broken = BrokenRequest(check);
        Exception single = Assert.ThrowsAny<ArgumentException>(
            () => { _ = _transaction.EnqueueAsync(broken.Queue, broken.Key, broken.Scope, broken.Payload, broken.Delay, Cancelled); });
        WorkEnqueueRequest[] requests = [new(Balances, Key: "invoice-7"), new(Mail, Payload: "{}"), broken, BrokenKey];

        ArgumentException refused = Assert.ThrowsAny<ArgumentException>(
            () => { _ = _transaction.EnqueueAsync(requests, Cancelled); });

        Assert.IsType(single.GetType(), refused);
        Assert.Equal("requests", refused.ParamName);
        Assert.Contains($"Request 2, its {((ArgumentException)single).ParamName}: ", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_store.EnqueueCalls);
        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public void A_request_with_a_delay_out_of_range_keeps_the_delay_as_the_actual_value()
    {
        WorkEnqueueRequest[] requests = [new(Balances, Key: "invoice-7", Delay: TooLong)];

        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(
            "requests",
            () => { _ = _transaction.EnqueueAsync(requests, Cancelled); });

        Assert.Equal(TooLong, refused.ActualValue);
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task_and_the_store_is_not_called()
    {
        Task<IReadOnlyList<WorkEnqueueResult>> enqueue = _transaction.EnqueueAsync([new(Balances, Key: "invoice-7")], Cancelled);

        Assert.True(enqueue.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enqueue);
        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public async Task An_empty_list_sends_nothing_and_returns_an_empty_list()
    {
        IReadOnlyList<WorkEnqueueResult> results = await _transaction.EnqueueAsync([], TestContext.Current.CancellationToken);

        Assert.Empty(results);
        Assert.Empty(_store.EnqueueManyCalls);
    }

    [Fact]
    public async Task Valid_requests_reach_the_store_unchanged_in_one_call_and_its_results_are_returned_in_their_order()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkEnqueueRequest[] requests =
        [
            new(Balances, Key: "invoice-7", Delay: TimeSpan.FromMinutes(5)),
            new(Mail, Payload: "{\"to\":\"customer\"}"),
            new(Imports, Key: "import-7", Scope: "customer-7", Payload: ""),
            new(Balances, Key: "invoice-7"),
        ];
        WorkEnqueueResult[] stored =
        [
            new(WorkEnqueueStatusEnum.Added, 12),
            new(WorkEnqueueStatusEnum.Added, 10),
            new(WorkEnqueueStatusEnum.Added, 11),
            new(WorkEnqueueStatusEnum.Coalesced, 12),
        ];
        _store.EnqueueManyResult = Task.FromResult<IReadOnlyList<WorkEnqueueResult>>(stored);

        IReadOnlyList<WorkEnqueueResult> results = await _transaction.EnqueueAsync(requests, cancellationToken);

        Assert.Equal(stored, results);
        EnqueueManyCall call = Assert.Single(_store.EnqueueManyCalls);
        Assert.Same(_dbTransaction, call.Transaction);
        Assert.Equal(requests, call.Requests);
        Assert.Equal(cancellationToken, call.CancellationToken);
        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public async Task A_list_of_1000_requests_reaches_the_store_with_one_result_per_request()
    {
        WorkEnqueueRequest[] requests = [.. Enumerable.Range(1, 1000).Select(line => new WorkEnqueueRequest(Mail, Payload: $"{line}"))];

        IReadOnlyList<WorkEnqueueResult> results = await _transaction.EnqueueAsync(requests, TestContext.Current.CancellationToken);

        Assert.Equal(1000, results.Count);
        Assert.Equal(requests, Assert.Single(_store.EnqueueManyCalls).Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_whose_task_faulted_or_was_cancelled_closes_the_transaction_to_further_enqueues(bool cancelled)
    {
        await FailOneBatchAsync(cancelled);

        Assert.Throws<InvalidOperationException>(
            () => { _ = _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: TestContext.Current.CancellationToken); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public async Task A_batch_refused_by_a_check_of_a_request_leaves_the_transaction_open_for_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentException>(
            "requests",
            () => { _ = _transaction.EnqueueAsync([new(Balances, Key: "invoice-7"), BrokenKey], cancellationToken); });

        await _transaction.EnqueueAsync([new(Balances, Key: "invoice-7")], cancellationToken);

        Assert.Single(_store.EnqueueManyCalls);
    }

    // A provider refuses a connection of another database by the call, as the core's own argument checks do.
    [Fact]
    public async Task A_batch_whose_store_throws_by_the_call_leaves_the_transaction_open_for_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        _store.EnqueueException = new ArgumentException("The connection is not one of the store's database.", "transaction");

        Assert.Throws<ArgumentException>(
            "transaction",
            () => { _ = _transaction.EnqueueAsync([new(Balances, Key: "invoice-7")], cancellationToken); });

        _store.EnqueueException = null;
        await _transaction.EnqueueAsync([new(Balances, Key: "invoice-7")], cancellationToken);

        Assert.Equal(2, _store.EnqueueManyCalls.Count);
    }

    // Each queue has a member, as a worker of it joins its signal. The batch enqueues twice into each queue: the wake
    // sets each queue's key once.
    [Fact]
    public async Task A_wake_after_a_batch_sets_the_signal_of_each_of_its_queues_once()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using var sets = new SignalSetCount(_signals);
        using ISignalSubscription balancesMember = _signals.Subscribe("moltaro.work.balances", "moltaro.work");
        using ISignalSubscription mailMember = _signals.Subscribe("moltaro.work.mail", "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await balancesMember.WaitAsync(null, cancellationToken));
        Assert.Equal(SignalWaitResultEnum.Joined, await mailMember.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> balancesSignal = balancesMember.WaitAsync(null, cancellationToken).AsTask();
        Task<SignalWaitResultEnum> mailSignal = mailMember.WaitAsync(null, cancellationToken).AsTask();

        await _transaction.EnqueueAsync(
            [
                new(Balances, Key: "invoice-7"),
                new(Mail, Payload: "{}"),
                new(Balances, Key: "invoice-8"),
                new(Mail, Payload: "{}"),
            ],
            cancellationToken);
        Assert.Equal(0, sets.Value);

        await _transaction.WakeAsync(cancellationToken);

        Assert.Equal(SignalWaitResultEnum.Signaled, await balancesSignal);
        Assert.Equal(SignalWaitResultEnum.Signaled, await mailSignal);
        Assert.Equal(2, sets.Value);
    }

    // The batch reached the store, but its task faulted: its items may not exist, so its queues are not woken.
    [Fact]
    public async Task A_wake_after_a_batch_whose_task_faulted_sets_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using var sets = new SignalSetCount(_signals);
        await FailOneBatchAsync(cancelled: false);

        await _transaction.WakeAsync(cancellationToken);

        Assert.Equal(0, sets.Value);
    }

    // The request of a case of BrokenRequests.
    private static WorkEnqueueRequest BrokenRequest(string check)
    {
        return check switch
        {
            "coalescing item without a key" => new(Balances, Key: null, Scope: "", Payload: "{}", Delay: TooLong),
            "coalescing item with a payload" => new(Balances, Key: "", Scope: "", Payload: "{}", Delay: TooLong),
            "log item without a payload" => new(Mail, Key: "", Scope: "", Payload: null, Delay: TooLong),
            "key that breaks the rule" => new(Mail, Key: "line\nbreak", Scope: "", Payload: "\0", Delay: TooLong),
            "scope that breaks the rule of a key" => new(Imports, Scope: "space ", Payload: "\0", Delay: TooLong),
            "scope for a queue that is not scoped" => new(Mail, Scope: "customer-7", Payload: "\0", Delay: TooLong),
            "payload that breaks its rule" => new(Mail, Payload: "high\uD800", Delay: TooLong),
            "negative delay" => new(Balances, Key: "invoice-7", Delay: -TimeSpan.FromTicks(1)),
            "delay above 3650 days" => new(Balances, Key: "invoice-7", Delay: TooLong),
            _ => throw new ArgumentOutOfRangeException(nameof(check), check, "No such check."),
        };
    }

    // A batch whose task the store faulted or cancelled.
    private async Task FailOneBatchAsync(bool cancelled)
    {
        _store.EnqueueManyResult = cancelled
            ? Task.FromCanceled<IReadOnlyList<WorkEnqueueResult>>(Cancelled)
            : Task.FromException<IReadOnlyList<WorkEnqueueResult>>(new TimeoutException("The database did not answer."));

        Task<IReadOnlyList<WorkEnqueueResult>> enqueue = _transaction.EnqueueAsync(
            [new(Balances, Key: "invoice-7"), new(Mail, Payload: "{}")],
            TestContext.Current.CancellationToken);

        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enqueue);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(() => enqueue);
        }
    }
}
