using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

// The checks of WorkTransaction.EnqueueAsync, in their order: each test breaks the check it names and every later
// one, so the exception shows that its check ran first, and the store shows that nothing reached it.
public sealed class EnqueueTests : IAsyncDisposable
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    private static readonly WorkQueue Imports = new("imports", WorkShapeEnum.Run, new WorkQueueOptions { Scoped = true });

    private static readonly CancellationToken Cancelled = new(canceled: true);

    // The shortest delay above the longest, which breaks the last check of an argument.
    private static readonly TimeSpan TooLong = TimeSpan.FromDays(3650) + TimeSpan.FromTicks(1);

    private readonly SignalHost _signals = LoopbackSignalHost.Create();

    private readonly RecordingWorkStore _store = new();

    private readonly FakeDbTransaction _dbTransaction = new(new FakeDbConnection());

    private readonly WorkTransaction _transaction;

    public EnqueueTests()
    {
        _transaction = new WorkClient(_store, _signals).Join(_dbTransaction);
    }

    public static TheoryData<string> BrokenKeys =>
    [
        "",
        new string('k', 201),
        "line\nbreak",
        "delete\u007F",
        "next\u0085line",
        "high\uD800",
        "\uDC00low",
        "space ",
    ];

    public static TheoryData<string> GoodKeys =>
    [
        "k",
        new string('k', 200),
        " leading",
        "two words",
        "Größe",
        "pair😀",
    ];

    public static TheoryData<string> BrokenPayloads =>
    [
        "\0",
        "{\"text\":\"a\0b\"}",
        "high\uD800",
        "\uDC00low",
    ];

    public static TheoryData<string> GoodPayloads =>
    [
        "",
        "{\"text\":\"hello\"}",
        "pair😀",
        "line\nbreak\t\u007F",
    ];

    public static TheoryData<TimeSpan> DelaysOutOfRange =>
    [
        -TimeSpan.FromTicks(1),
        TooLong,
    ];

    public static TheoryData<TimeSpan> DelaysInRange =>
    [
        TimeSpan.Zero,
        TimeSpan.FromTicks(1),
        TimeSpan.FromDays(3650),
    ];

    public ValueTask DisposeAsync()
    {
        return _signals.DisposeAsync();
    }

    [Fact]
    public void A_null_queue_is_refused_first()
    {
        _dbTransaction.Commit();

        Assert.Throws<ArgumentNullException>(
            "queue",
            () => { _ = _transaction.EnqueueAsync(null!, key: "", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_enqueue_after_one_whose_task_faulted_or_was_cancelled_is_refused_before_the_arguments_are_checked(
        bool cancelled)
    {
        await FailOneEnqueueAsync(cancelled);

        Assert.Throws<InvalidOperationException>(
            () => { _ = _transaction.EnqueueAsync(Balances, key: null, payload: "{}", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Single(_store.EnqueueCalls);
    }

    [Fact]
    public void An_enqueue_in_a_transaction_that_has_ended_is_refused_before_the_arguments_are_checked()
    {
        _dbTransaction.Rollback();

        Assert.Throws<InvalidOperationException>(
            () => { _ = _transaction.EnqueueAsync(Balances, key: null, payload: "{}", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    // Npgsql keeps the connection of an ended transaction, and may recycle the transaction object for a transaction of
    // another connection.
    [Fact]
    public void An_enqueue_in_a_transaction_recycled_for_another_connection_is_refused_before_the_arguments_are_checked()
    {
        _dbTransaction.Recycle(new FakeDbConnection());

        Assert.Throws<InvalidOperationException>(
            () => { _ = _transaction.EnqueueAsync(Balances, key: null, payload: "{}", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public void A_coalescing_item_without_a_key_is_refused()
    {
        Assert.Throws<ArgumentException>(
            "key",
            () => { _ = _transaction.EnqueueAsync(Balances, key: null, scope: "", payload: "{}", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public void A_coalescing_item_with_a_payload_is_refused()
    {
        Assert.Throws<ArgumentException>(
            "payload",
            () => { _ = _transaction.EnqueueAsync(Balances, key: "", scope: "", payload: "{}", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public void A_log_or_run_item_without_a_payload_is_refused_with_a_message_that_names_the_empty_payload(WorkShapeEnum shape)
    {
        var queue = new WorkQueue("events", shape);

        ArgumentException refused = Assert.Throws<ArgumentException>(
            "payload",
            () => { _ = _transaction.EnqueueAsync(queue, key: "", scope: "", payload: null, delay: TooLong, cancellationToken: Cancelled); });

        Assert.Contains("\"\"", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_store.EnqueueCalls);
    }

    [Theory]
    [MemberData(nameof(BrokenKeys))]
    public void A_key_that_breaks_the_rule_is_refused(string key)
    {
        Assert.Throws<ArgumentException>(
            "key",
            () => { _ = _transaction.EnqueueAsync(Mail, key: key, scope: "", payload: "\0", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Theory]
    [MemberData(nameof(BrokenKeys))]
    public void A_scope_that_breaks_the_rule_of_a_key_is_refused(string scope)
    {
        Assert.Throws<ArgumentException>(
            "scope",
            () => { _ = _transaction.EnqueueAsync(Imports, scope: scope, payload: "\0", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public void A_scope_for_a_queue_that_is_not_scoped_is_refused()
    {
        Assert.Throws<ArgumentException>(
            "scope",
            () => { _ = _transaction.EnqueueAsync(Mail, scope: "customer-7", payload: "\0", delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Theory]
    [MemberData(nameof(BrokenPayloads))]
    public void A_payload_that_breaks_its_rule_is_refused(string payload)
    {
        Assert.Throws<ArgumentException>(
            "payload",
            () => { _ = _transaction.EnqueueAsync(Mail, payload: payload, delay: TooLong, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Theory]
    [MemberData(nameof(DelaysOutOfRange))]
    public void A_delay_that_is_negative_or_above_3650_days_is_refused(TimeSpan delay)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            "delay",
            () => { _ = _transaction.EnqueueAsync(Balances, key: "invoice-7", delay: delay, cancellationToken: Cancelled); });

        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task_and_the_store_is_not_called()
    {
        Task<WorkEnqueueResult> enqueue = _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: Cancelled);

        Assert.True(enqueue.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enqueue);
        Assert.Empty(_store.EnqueueCalls);
    }

    [Fact]
    public async Task Valid_arguments_reach_the_store_unchanged_and_its_result_is_returned()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan delay = TimeSpan.FromMinutes(5);
        var stored = new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, 42);
        _store.EnqueueResult = Task.FromResult(stored);

        WorkEnqueueResult result = await _transaction.EnqueueAsync(
            Imports,
            key: "import-7",
            scope: "customer-7",
            payload: "{\"file\":\"7.csv\"}",
            delay: delay,
            cancellationToken: cancellationToken);

        Assert.Equal(stored, result);
        EnqueueCall call = Assert.Single(_store.EnqueueCalls);
        Assert.Same(_dbTransaction, call.Transaction);
        Assert.Same(Imports, call.Queue);
        Assert.Equal("import-7", call.Key);
        Assert.Equal("customer-7", call.Scope);
        Assert.Equal("{\"file\":\"7.csv\"}", call.Payload);
        Assert.Equal(delay, call.Delay);
        Assert.Equal(cancellationToken, call.CancellationToken);
    }

    [Fact]
    public async Task A_coalescing_item_with_a_key_and_nothing_else_reaches_the_store()
    {
        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: TestContext.Current.CancellationToken);

        EnqueueCall call = Assert.Single(_store.EnqueueCalls);
        Assert.Equal("invoice-7", call.Key);
        Assert.Null(call.Scope);
        Assert.Null(call.Payload);
        Assert.Null(call.Delay);
    }

    [Fact]
    public async Task A_log_item_without_a_key_reaches_the_store()
    {
        await _transaction.EnqueueAsync(Mail, payload: "{}", cancellationToken: TestContext.Current.CancellationToken);

        EnqueueCall call = Assert.Single(_store.EnqueueCalls);
        Assert.Null(call.Key);
    }

    [Theory]
    [MemberData(nameof(GoodKeys))]
    public async Task A_key_or_a_scope_that_fits_the_rule_reaches_the_store(string value)
    {
        await _transaction.EnqueueAsync(Imports, key: value, scope: value, payload: "", cancellationToken: TestContext.Current.CancellationToken);

        EnqueueCall call = Assert.Single(_store.EnqueueCalls);
        Assert.Equal(value, call.Key);
        Assert.Equal(value, call.Scope);
    }

    [Theory]
    [MemberData(nameof(GoodPayloads))]
    public async Task A_payload_that_fits_its_rule_reaches_the_store(string payload)
    {
        await _transaction.EnqueueAsync(Mail, payload: payload, cancellationToken: TestContext.Current.CancellationToken);

        EnqueueCall call = Assert.Single(_store.EnqueueCalls);
        Assert.Equal(payload, call.Payload);
    }

    [Theory]
    [MemberData(nameof(DelaysInRange))]
    public async Task A_delay_of_zero_to_3650_days_reaches_the_store(TimeSpan delay)
    {
        await _transaction.EnqueueAsync(Balances, key: "invoice-7", delay: delay, cancellationToken: TestContext.Current.CancellationToken);

        EnqueueCall call = Assert.Single(_store.EnqueueCalls);
        Assert.Equal(delay, call.Delay);
    }

    [Fact]
    public async Task Every_enqueue_of_a_transaction_reaches_the_store_while_none_failed()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: cancellationToken);
        await _transaction.EnqueueAsync(Mail, payload: "{}", cancellationToken: cancellationToken);

        Assert.Equal(2, _store.EnqueueCalls.Count);
    }

    [Fact]
    public async Task An_enqueue_whose_token_was_already_cancelled_leaves_the_transaction_open_for_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Task<WorkEnqueueResult> cancelled = _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: Cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: cancellationToken);

        Assert.Single(_store.EnqueueCalls);
    }

    [Fact]
    public async Task An_enqueue_refused_by_an_argument_check_leaves_the_transaction_open_for_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentException>(
            "key",
            () => { _ = _transaction.EnqueueAsync(Balances, key: null, cancellationToken: cancellationToken); });

        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: cancellationToken);

        Assert.Single(_store.EnqueueCalls);
    }

    // A provider refuses a connection of another database by the call, as the core's own argument checks do.
    [Fact]
    public async Task An_enqueue_whose_store_throws_by_the_call_leaves_the_transaction_open_for_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        _store.EnqueueException = new ArgumentException("The connection is not one of the store's database.", "transaction");

        Assert.Throws<ArgumentException>(
            "transaction",
            () => { _ = _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: cancellationToken); });

        _store.EnqueueException = null;
        await _transaction.EnqueueAsync(Balances, key: "invoice-7", cancellationToken: cancellationToken);

        Assert.Equal(2, _store.EnqueueCalls.Count);
    }

    private async Task FailOneEnqueueAsync(bool cancelled)
    {
        _store.EnqueueResult = cancelled
            ? Task.FromCanceled<WorkEnqueueResult>(Cancelled)
            : Task.FromException<WorkEnqueueResult>(new TimeoutException("The database did not answer."));

        Task<WorkEnqueueResult> enqueue = _transaction.EnqueueAsync(
            Balances,
            key: "invoice-7",
            cancellationToken: TestContext.Current.CancellationToken);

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
