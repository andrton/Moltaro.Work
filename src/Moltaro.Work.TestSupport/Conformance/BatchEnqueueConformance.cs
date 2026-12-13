using System.Data;
using System.Data.Common;
using System.Globalization;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The batch enqueue (D18 and the remarks of IWorkStore.EnqueueManyAsync): one command of the caller's
// transaction writes up to 1,000 requests of any queues and shapes, a revive among them; its effects and results are
// those of the single enqueues of its requests in request order, whatever the requests share and whatever their keys,
// scopes and payloads hold, and each result names the item of its request; a rollback leaves nothing; and the command
// locks in key order, never in its input's, so that two batch enqueues of shared keys in opposite orders both commit,
// and so do a batch enqueue and a batch outcome over the same keys.
//
// A case of the effects runs twins: its requests once as single enqueues, one after another in one transaction, into
// queues of their own, and once as a batch, in another transaction, into twin queues of the same shapes and options,
// each prepared alike. Each result and each row of the batch's queues is then the one of the single enqueues: the same
// statuses, ids that are equal where theirs are, and rows with the same values. Their times are a moment apart, so the
// delays of a case are whole hours, and a wrong choice of a due time is an hour off. The rows are read with the same SQL
// in every provider, except whether an item holds its key, which each provider's schema records in its own way.
public abstract class BatchEnqueueConformance
{
    // The most that the times of two twins may differ: they are written a moment apart, and a wrong choice is an hour
    // off.
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private static readonly TimeSpan TwoHours = TimeSpan.FromHours(2);

    private static readonly TimeSpan ThreeHours = TimeSpan.FromHours(3);

    private readonly ConformanceDatabase _database;

    protected BatchEnqueueConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // A refusal by the call, before any task exists, so that the caller's transaction stays open.
    [Fact]
    public void A_batch_on_a_transaction_of_another_database_is_refused_by_the_call()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        var transaction = new FakeDbTransaction(new FakeDbConnection());

        Assert.Throws<ArgumentException>(
            "transaction",
            () => { _ = store.EnqueueManyAsync(transaction, [new WorkEnqueueRequest(queue, Key: "invoice-7")], cancellationToken); });
    }

    // New items of every shape, scoped and not, with and without a key, a scope, a payload and a delay, keyless items
    // twice.
    [Fact]
    public async Task Requests_of_every_shape_and_every_value_have_the_effects_of_their_single_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await AssertSameAsSingleEnqueuesAsync(
            AllShapes,
            prepare: null,
            [
                new TwinRequest(0, Key: "invoice-7"),
                new TwinRequest(0, Key: "invoice-8", Delay: TwoHours),
                new TwinRequest(1, Key: "invoice-9", Scope: "customer-1", Delay: OneHour),
                new TwinRequest(2, Payload: "{}"),
                new TwinRequest(2, Key: "mail-1", Payload: ""),
                new TwinRequest(3, Key: "mail-2", Scope: "customer-2", Payload: "{\"to\":\"customer\"}", Delay: ThreeHours),
                new TwinRequest(4, Payload: "{\"file\":1}"),
                new TwinRequest(5, Key: "import-1", Scope: "customer-1", Payload: "{\"file\":2}", Delay: OneHour),
                new TwinRequest(2, Payload: "{}"),
                new TwinRequest(4, Key: "import-2", Payload: "", Delay: TwoHours),
            ],
            cancellationToken);
    }

    // Text that a list may lose or change on its way to the database: in payloads the control character U+0001, the
    // noncharacter U+FFFF, the line break CR LF and a payload of spaces only; in keys and scopes, whose rule refuses
    // control characters, U+FFFF; and in all of them characters that XML, JSON or SQL quote, a character of the private
    // use area and characters outside the Basic Multilingual Plane, whose pairs order differently by code point and by
    // UTF-16 code unit.
    [Fact]
    public async Task Keys_scopes_and_payloads_holding_U0001_UFFFF_and_CR_LF_have_the_effects_of_their_single_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string[] keys = ["\uFFFF", "a\uFFFFb", "<&>\"'\\%_", " leading", "\uE000", "\U00010000", "pair\U0001F600", "Größe"];
        string[] payloads =
        [
            "\u0001",
            "\uFFFF",
            "\r\n",
            "   ",
            "",
            "a\u0001b\uFFFFc\r\nd\U0001F600 ",
            "<x a=\"1\">&amp;</x>]]>",
            "{\"text\":\"\\u0000 is escaped\"}",
            "\u0085\u2028\t",
        ];
        var requests = new List<TwinRequest>();

        foreach (string key in keys)
        {
            requests.Add(new TwinRequest(1, Key: key, Scope: key));
            requests.Add(new TwinRequest(3, Key: key, Scope: key, Payload: key));
        }

        foreach (string payload in payloads)
        {
            requests.Add(new TwinRequest(2, Payload: payload));
            requests.Add(new TwinRequest(5, Key: "import-" + requests.Count.ToString(CultureInfo.InvariantCulture), Scope: "\uFFFF", Payload: payload));
        }

        await AssertSameAsSingleEnqueuesAsync(AllShapes, prepare: null, [.. requests], cancellationToken);
    }

    // Requests of one key, among requests of other keys, in a scoped queue: the first adds the item with its scope, and
    // each later one enqueues into it as a second single enqueue would, its scope and payload dropped. A log or run
    // item without a key is among them.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task Requests_of_one_key_in_one_call_have_the_effects_of_their_single_enqueues_in_request_order(
        WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string? Payload(string text) => shape == WorkShapeEnum.Coalescing ? null : text;

        await AssertSameAsSingleEnqueuesAsync(
            [(shape, new WorkQueueOptions { Scoped = true })],
            prepare: null,
            [
                new TwinRequest(0, Key: "line-2", Scope: "order-1", Payload: Payload("first"), Delay: ThreeHours),
                new TwinRequest(0, Key: "line-1", Payload: Payload("other"), Delay: TwoHours),
                new TwinRequest(0, Key: "line-2", Scope: "order-2", Payload: Payload("second"), Delay: OneHour),
                new TwinRequest(0, Key: shape == WorkShapeEnum.Coalescing ? "line-3" : null, Payload: Payload("keyless")),
                new TwinRequest(0, Key: "line-2", Payload: Payload("third"), Delay: TwoHours),
                new TwinRequest(0, Key: "line-1", Scope: "order-3", Payload: Payload("other again")),
                new TwinRequest(0, Key: "line-2", Scope: "order-1", Payload: Payload("fourth")),
            ],
            cancellationToken);
    }

    // As above, with keys that differ only in case, line-2 and Line-2, or only in composition, é as U+00E9 and as e with
    // the combining U+0301: a collation that ignores case or accents would take each pair as one key, and the binary
    // collation of the provider's index of the active keys takes them as two. So each key is its own item, as its single
    // enqueues leave it, and a later request of each enqueues into the item of its own key alone.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task Requests_of_keys_that_differ_only_in_case_or_in_composition_have_the_effects_of_their_single_enqueues(
        WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string? Payload(string text) => shape == WorkShapeEnum.Coalescing ? null : text;

        await AssertSameAsSingleEnqueuesAsync(
            [(shape, new WorkQueueOptions { Scoped = true })],
            prepare: null,
            [
                new TwinRequest(0, Key: "line-2", Scope: "order-1", Payload: Payload("first"), Delay: ThreeHours),
                new TwinRequest(0, Key: "\u00E9", Payload: Payload("composed"), Delay: TwoHours),
                new TwinRequest(0, Key: "Line-2", Scope: "order-2", Payload: Payload("second"), Delay: OneHour),
                new TwinRequest(0, Key: "e\u0301", Scope: "order-3", Payload: Payload("decomposed"), Delay: ThreeHours),
                new TwinRequest(0, Key: "line-2", Payload: Payload("third"), Delay: TwoHours),
                new TwinRequest(0, Key: "e\u0301", Payload: Payload("decomposed again"), Delay: OneHour),
                new TwinRequest(0, Key: "Line-2", Scope: "order-1", Payload: Payload("fourth")),
                new TwinRequest(0, Key: "\u00E9", Scope: "order-2", Payload: Payload("composed again")),
            ],
            cancellationToken);
    }

    // Keys whose items exist in every state, each enqueued twice in the batch, among new keys enqueued twice, in three
    // queues of three shapes at once: a coalescing item waiting, waiting for a retry, held and dead; a log item waiting,
    // held and dead; a run waiting, held, dead and finished. A dead coalescing item is revived by the first request of
    // its key, and the second enqueues into the revived item.
    [Fact]
    public async Task Requests_of_keys_whose_items_exist_in_every_state_have_the_effects_of_their_single_enqueues()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string[] keys = ["waiting", "retrying", "held", "dead", "finished", "new"];
        var requests = new List<TwinRequest>();

        foreach (int twin in new[] { 0, 2, 4 })
        {
            string? payload = twin == 0 ? null : "{}";

            foreach (string key in keys)
            {
                requests.Add(new TwinRequest(twin, Key: key, Payload: payload, Delay: TwoHours));
            }

            foreach (string key in keys.Reverse())
            {
                requests.Add(new TwinRequest(twin, Key: key, Payload: payload, Delay: OneHour));
            }
        }

        await AssertSameAsSingleEnqueuesAsync(
            AllShapes,
            async (store, queueOf) =>
            {
                await PrepareEveryStateAsync(store, queueOf(0), cancellationToken);
                await PrepareEveryStateAsync(store, queueOf(2), cancellationToken);
                await PrepareEveryStateAsync(store, queueOf(4), cancellationToken);
            },
            [.. requests],
            cancellationToken);
    }

    // The revive, as the single enqueue's: the dead item is waiting again, its attempts at zero and its reason kept, and
    // the result is Added with its id.
    [Fact]
    public async Task A_dead_coalescing_item_is_revived_by_a_batch_as_by_a_single_enqueue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);

        IReadOnlyList<WorkEnqueueResult> results = await EnqueueManyCommittedAsync(
            store,
            [new WorkEnqueueRequest(queue, Key: "invoice-8"), new WorkEnqueueRequest(queue, Key: "invoice-7")],
            cancellationToken);

        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, dead.ItemId), results[1]);
        ItemRow revived = (await ReadRowsAsync(queue, cancellationToken))[dead.ItemId];
        Assert.Equal(1, revived.State);
        Assert.Equal(0, revived.Attempts);
        Assert.Equal("The item is gone.", revived.Reason);
        Assert.True(revived.HasActiveKey);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(1, claim.Item.Attempt);
    }

    [Fact]
    public async Task A_batch_in_a_rolled_back_transaction_leaves_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue summaries = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue notices = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await store.EnqueueManyAsync(
                transaction,
                [
                    new WorkEnqueueRequest(summaries, Key: "order-17"),
                    new WorkEnqueueRequest(notices, Payload: "{}"),
                    new WorkEnqueueRequest(notices, Key: "notice-17", Payload: "{}"),
                ],
                cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
        }

        Assert.Empty(await ReadRowsAsync(summaries, cancellationToken));
        Assert.Empty(await ReadRowsAsync(notices, cancellationToken));
        Assert.Equal(WorkEnqueueStatusEnum.Added, (await _database.EnqueueCommittedAsync(store, summaries, "order-17", null, cancellationToken)).Status);
        Assert.Equal(WorkEnqueueStatusEnum.Added, (await _database.EnqueueCommittedAsync(store, notices, "notice-17", null, cancellationToken)).Status);
    }

    // Two batches at once, each with requests of both queues: every result names an item of its request's queue, with
    // its key and its payload, whatever ids the two transactions draw beside each other.
    [Fact]
    public async Task Each_result_names_the_item_of_its_request_beside_a_concurrent_batch()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue summaries = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue notices = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();

        WorkEnqueueRequest[][] batches =
        [
            .. Enumerable.Range(0, 2).Select(batch => Enumerable.Range(0, 500)
                .Select(request => request % 3 == 0
                    ? new WorkEnqueueRequest(summaries, Key: $"order-{request}-{batch}")
                    : new WorkEnqueueRequest(notices, Key: request % 3 == 1 ? null : $"notice-{request}-{batch}", Payload: $"{batch}/{request}"))
                .ToArray()),
        ];

        IReadOnlyList<WorkEnqueueResult>[] results = await Task.WhenAll(
            batches.Select(requests => EnqueueManyCommittedAsync(store, requests, cancellationToken)));

        Dictionary<long, ItemRow> rows = (await ReadRowsAsync(summaries, cancellationToken))
            .Concat(await ReadRowsAsync(notices, cancellationToken))
            .ToDictionary(row => row.Key, row => row.Value);
        Assert.Equal(1000, rows.Count);

        for (int batch = 0; batch < 2; batch++)
        {
            for (int request = 0; request < 500; request++)
            {
                WorkEnqueueRequest sent = batches[batch][request];
                WorkEnqueueResult result = results[batch][request];

                Assert.Equal(WorkEnqueueStatusEnum.Added, result.Status);
                Assert.Equal(sent.Key, rows[result.ItemId].Key);
                Assert.Equal(sent.Payload, rows[result.ItemId].Payload);
            }
        }
    }

    // The first batch's request order puts key-3 between key-1 and key-2, its key order last. Another transaction holds
    // key-3 as a gate, at which the first batch waits; then the second batch enqueues key-2 and key-1. In key order the
    // first batch holds key-1 and key-2 while it waits, and the second waits for it holding nothing. A store that wrote
    // in request order would have the first hold key-1 and the second key-2, each waiting for the other once the gate
    // opens: a deadlock. Both commit, the second coalescing into the first's items.
    [Fact]
    public async Task Two_batch_enqueues_of_shared_keys_in_opposite_orders_both_commit()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using DbConnection gateConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection firstConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection secondConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction gate = await gateConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction first = await firstConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction second = await secondConnection.BeginTransactionAsync(cancellationToken);
        WorkEnqueueResult gated = await store.EnqueueAsync(gate, queue, "key-3", null, null, null, cancellationToken);

        Task<IReadOnlyList<WorkEnqueueResult>> firstBatch = store.EnqueueManyAsync(
            first,
            [new WorkEnqueueRequest(queue, Key: "key-1"), new WorkEnqueueRequest(queue, Key: "key-3"), new WorkEnqueueRequest(queue, Key: "key-2")],
            cancellationToken);
        await _database.WaitUntilBlockedAsync(gateConnection, cancellationToken);

        Task<IReadOnlyList<WorkEnqueueResult>> secondBatch = store.EnqueueManyAsync(
            second,
            [new WorkEnqueueRequest(queue, Key: "key-2"), new WorkEnqueueRequest(queue, Key: "key-1")],
            cancellationToken);
        await _database.WaitUntilBlockedAsync(firstConnection, cancellationToken);

        await gate.CommitAsync(cancellationToken);
        IReadOnlyList<WorkEnqueueResult> firstResults = await firstBatch;
        await first.CommitAsync(cancellationToken);
        IReadOnlyList<WorkEnqueueResult> secondResults = await secondBatch;
        await second.CommitAsync(cancellationToken);

        Assert.Equal(
            [WorkEnqueueStatusEnum.Added, WorkEnqueueStatusEnum.Coalesced, WorkEnqueueStatusEnum.Added],
            firstResults.Select(result => result.Status));
        Assert.Equal(gated.ItemId, firstResults[1].ItemId);
        Assert.Equal(
            [new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, firstResults[2].ItemId), new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, firstResults[0].ItemId)],
            secondResults);
    }

    // A held batch of key-1 and key-2, whose outcome locks key-1 first. A caller's batch enqueue names key-2, key-3 and
    // key-1, and waits at key-3, which another transaction holds as a gate: in key order it holds key-1 and key-2 while
    // it waits, and the outcome waits for it holding nothing. A store that wrote in request order would hold key-2
    // only, while the outcome held key-1: a deadlock once the gate opens. Both commit, and each completion applies the
    // caller's mark.
    [Fact]
    public async Task A_batch_enqueue_and_a_batch_outcome_over_the_same_keys_both_commit()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "key-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "key-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, cancellationToken);
        Task<WorkOutcomeResult> outcome;

        await using DbConnection gateConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection callerConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction gate = await gateConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction caller = await callerConnection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(gate, queue, "key-3", null, null, null, cancellationToken);

        Task<IReadOnlyList<WorkEnqueueResult>> batch = store.EnqueueManyAsync(
            caller,
            [new WorkEnqueueRequest(queue, Key: "key-2"), new WorkEnqueueRequest(queue, Key: "key-3"), new WorkEnqueueRequest(queue, Key: "key-1")],
            cancellationToken);
        await _database.WaitUntilBlockedAsync(gateConnection, cancellationToken);

        outcome = store.WriteOutcomesAsync([.. claims.Select(claim => new WorkOutcome(claim, WorkOutcomeKindEnum.Complete))], cancellationToken);
        await _database.WaitUntilBlockedAsync(callerConnection, cancellationToken);

        await gate.CommitAsync(cancellationToken);
        IReadOnlyList<WorkEnqueueResult> enqueued = await batch;
        await caller.CommitAsync(cancellationToken);

        Assert.Equal([true, true], (await outcome).Written);
        Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Coalesced, result.Status));

        // Each completion applied its mark: the items of key-1 and key-2 are waiting again, beside key-3's.
        IReadOnlyList<WorkClaim> again = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        Assert.Equal(["key-1", "key-2", "key-3"], again.Select(claim => claim.Item.Key).Order(StringComparer.Ordinal));
    }

    // As above, with key-1 U+E000, key-2 U+10000 and the gate's key-3 U+10001, whose order by code point, U+E000 first,
    // differs from their order by UTF-16 code unit, U+E000 last, as .NET's ordinal comparison sorts them. On PostgreSQL
    // and MySQL, whose key order is the code point order, the caller's batch holds U+E000 and U+10000 while it waits at
    // the gate, and the outcome waits for it holding nothing; a store that wrote in the UTF-16 order there would hold
    // U+10000 only, while the outcome held U+E000: a deadlock once the gate opens. On SQL Server, whose key order is the
    // UTF-16 order, the batch holds U+10000 at the gate, and the outcome, which locks U+10000 first, waits for it holding
    // nothing, as in the case above. Both commit.
    [Fact]
    public async Task A_batch_enqueue_and_a_batch_outcome_over_keys_whose_code_point_and_UTF16_orders_differ_both_commit()
    {
        const string key1 = "\uE000";
        const string key2 = "\U00010000";
        const string key3 = "\U00010001";
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, key1, null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, key2, null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, cancellationToken);
        Task<WorkOutcomeResult> outcome;

        await using DbConnection gateConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection callerConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction gate = await gateConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction caller = await callerConnection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(gate, queue, key3, null, null, null, cancellationToken);

        Task<IReadOnlyList<WorkEnqueueResult>> batch = store.EnqueueManyAsync(
            caller,
            [new WorkEnqueueRequest(queue, Key: key2), new WorkEnqueueRequest(queue, Key: key3), new WorkEnqueueRequest(queue, Key: key1)],
            cancellationToken);
        await _database.WaitUntilBlockedAsync(gateConnection, cancellationToken);

        outcome = store.WriteOutcomesAsync([.. claims.Select(claim => new WorkOutcome(claim, WorkOutcomeKindEnum.Complete))], cancellationToken);
        await _database.WaitUntilBlockedAsync(callerConnection, cancellationToken);

        await gate.CommitAsync(cancellationToken);
        IReadOnlyList<WorkEnqueueResult> enqueued = await batch;
        await caller.CommitAsync(cancellationToken);

        Assert.Equal([true, true], (await outcome).Written);
        Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Coalesced, result.Status));

        // Each completion applied its mark: the items of key-1 and key-2 are waiting again, beside key-3's.
        IReadOnlyList<WorkClaim> again = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        Assert.Equal(
            new[] { key1, key2, key3 }.Order(StringComparer.Ordinal),
            again.Select(claim => claim.Item.Key).Order(StringComparer.Ordinal));
    }

    // As above, with key-1 B, key-2 a and the gate's key-3 b, whose binary order, B a b, differs from their order under
    // a linguistic collation, a b B, such as en_US.utf8, which a PostgreSQL database may have as its default. In the
    // binary order of the index of the active keys, the caller's batch holds B and a while it waits at the gate, and the
    // outcome, which locks B first, waits for it holding nothing. A store that sorted the keys under a linguistic
    // collation would hold a only, while the outcome held B: a deadlock once the gate opens. Both commit.
    [Fact]
    public async Task A_batch_enqueue_and_a_batch_outcome_over_keys_whose_binary_and_linguistic_orders_differ_both_commit()
    {
        const string key1 = "B";
        const string key2 = "a";
        const string key3 = "b";
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, key1, null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, key2, null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, cancellationToken);
        Task<WorkOutcomeResult> outcome;

        await using DbConnection gateConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection callerConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction gate = await gateConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction caller = await callerConnection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(gate, queue, key3, null, null, null, cancellationToken);

        Task<IReadOnlyList<WorkEnqueueResult>> batch = store.EnqueueManyAsync(
            caller,
            [new WorkEnqueueRequest(queue, Key: key2), new WorkEnqueueRequest(queue, Key: key3), new WorkEnqueueRequest(queue, Key: key1)],
            cancellationToken);
        await _database.WaitUntilBlockedAsync(gateConnection, cancellationToken);

        outcome = store.WriteOutcomesAsync([.. claims.Select(claim => new WorkOutcome(claim, WorkOutcomeKindEnum.Complete))], cancellationToken);
        await _database.WaitUntilBlockedAsync(callerConnection, cancellationToken);

        await gate.CommitAsync(cancellationToken);
        IReadOnlyList<WorkEnqueueResult> enqueued = await batch;
        await caller.CommitAsync(cancellationToken);

        Assert.Equal([true, true], (await outcome).Written);
        Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Coalesced, result.Status));

        // Each completion applied its mark: the items of key-1 and key-2 are waiting again, beside key-3's.
        IReadOnlyList<WorkClaim> again = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        Assert.Equal(
            new[] { key1, key2, key3 }.Order(StringComparer.Ordinal),
            again.Select(claim => claim.Item.Key).Order(StringComparer.Ordinal));
    }

    // Transactions at once, each at the isolation its connection gives it, enqueue new keys in batches and commit; the
    // keys of the transactions sort among each other. As for single enqueues, no two wait for each other in a cycle,
    // also not through the gap locks of MySQL at REPEATABLE READ.
    [Theory]
    [InlineData(4, 120, 10)]
    [InlineData(20, 7500, 125, Traits = ["Category", "Scale"])]
    public async Task Many_new_keys_that_concurrent_transactions_enqueue_in_batches_at_the_default_isolation_all_commit(
        int transactions,
        int items,
        int batchSize)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await Task.WhenAll(Enumerable.Range(0, transactions).Select(async transaction =>
        {
            await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            await using DbTransaction enqueuing = await connection.BeginTransactionAsync(cancellationToken);
            WorkEnqueueRequest[] requests =
            [
                .. Enumerable.Range(0, items / transactions)
                    .Select(position => new WorkEnqueueRequest(queue, Key: $"invoice-{transaction + (position * transactions)}")),
            ];

            foreach (WorkEnqueueRequest[] batch in requests.Chunk(batchSize))
            {
                IReadOnlyList<WorkEnqueueResult> enqueued = await store.EnqueueManyAsync(enqueuing, batch, cancellationToken);
                Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Added, result.Status));
            }

            await enqueuing.CommitAsync(cancellationToken);
        }));

        Assert.Equal(items, (await store.GetNextDueAsync(queue, cancellationToken)).Depth);
    }

    // Transactions at once at READ COMMITTED, each enqueuing its share of new keys in one batch, the keys of each
    // interleaved with the others'. Each transaction takes every nth key, where n is the transaction count. The items sit
    // side by side in every index of the items, but no two share a key, so no batch enqueue waits for another's writes,
    // and all commit. A batch enqueue that locked more than its own keys, such as a whole page of an index, would wait
    // for the other transactions' new items on that page while they waited for its own: a deadlock. A database may lock
    // coarser the more items it expects a statement to read, so the case has a database of its own, whose one queue
    // holds a backlog of committed items first, as in an application with one busy queue.
    [Theory]
    [InlineData(100, 4, 25)]
    [InlineData(10_000, 20, 1000, Traits = ["Category", "Scale"])]
    public async Task Batch_enqueues_of_interleaved_new_keys_in_concurrent_transactions_at_read_committed_all_commit(
        int backlog,
        int transactions,
        int batchSize)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);

        foreach (int[] numbers in Enumerable.Range(0, backlog).Chunk(batchSize))
        {
            await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
            await using DbTransaction enqueuing = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await store.EnqueueManyAsync(enqueuing, [.. numbers.Select(number => new WorkEnqueueRequest(queue, Key: $"backlog-{number}"))], cancellationToken);
            await enqueuing.CommitAsync(cancellationToken);
        }

        await Task.WhenAll(Enumerable.Range(0, transactions).Select(async transaction =>
        {
            await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
            await using DbTransaction enqueuing = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            WorkEnqueueRequest[] requests =
            [
                .. Enumerable.Range(0, batchSize)
                    .Select(position => new WorkEnqueueRequest(queue, Key: $"invoice-{transaction + (position * transactions)}")),
            ];

            IReadOnlyList<WorkEnqueueResult> enqueued = await store.EnqueueManyAsync(enqueuing, requests, cancellationToken);
            await enqueuing.CommitAsync(cancellationToken);

            Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Added, result.Status));
        }));

        Assert.Equal(backlog + (transactions * batchSize), (await store.GetNextDueAsync(queue, cancellationToken)).Depth);
    }

    // The batch enqueue of a key that another transaction's uncommitted enqueue added waits for that transaction. Its
    // token is cancelled once it waits, and its task ends cancelled, whatever the driver reports of the command it
    // cancelled.
    [Fact]
    public async Task A_batch_that_waits_for_a_lock_ends_cancelled_when_its_token_is_cancelled()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using DbConnection firstConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection secondConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction first = await firstConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction second = await secondConnection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(first, queue, "invoice-7", null, null, null, cancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task<IReadOnlyList<WorkEnqueueResult>> waiting = store.EnqueueManyAsync(
            second,
            [new WorkEnqueueRequest(queue, Key: "invoice-6"), new WorkEnqueueRequest(queue, Key: "invoice-7")],
            cancellation.Token);
        await _database.WaitUntilBlockedAsync(firstConnection, cancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(waiting.IsCanceled);
        await second.RollbackAsync(cancellationToken);
        await first.RollbackAsync(cancellationToken);
    }

    // Requests of the three shapes take turns after a revive, the first request; at 1,000 their keys and scopes have the
    // 200 characters that a key holds.
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(1000)]
    public async Task A_batch_enqueue_of_any_size_with_a_revive_among_its_requests_is_one_command(int count)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue summaries = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue notices = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        WorkQueue imports = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, summaries, "summary-0", cancellationToken);
        string Long(string start) => count < 1000 ? start : start.PadRight(200, 'k');

        WorkEnqueueRequest[] requests =
        [
            new WorkEnqueueRequest(summaries, Key: "summary-0"),
            .. Enumerable.Range(1, count - 1).Select(position => (position % 3) switch
            {
                1 => new WorkEnqueueRequest(summaries, Key: Long($"summary-{position}"), Delay: OneHour),
                2 => new WorkEnqueueRequest(notices, Payload: $"{{\"notice\":{position}}}"),
                _ => new WorkEnqueueRequest(imports, Key: Long($"import-{position}"), Scope: Long($"customer-{position}"), Payload: ""),
            }),
        ];
        var statements = new StatementCount();
        IReadOnlyList<WorkEnqueueResult> results;

        await using (DbConnection connection = await _database.OpenConnectionAsync(statements, cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            results = await store.EnqueueManyAsync(transaction, requests, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal(1, statements.Value);
        Assert.Equal(count, results.Count);
        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, dead.ItemId), results[0]);
        Assert.All(results, result => Assert.Equal(WorkEnqueueStatusEnum.Added, result.Status));
        Assert.Equal(count, results.Select(result => result.ItemId).Distinct().Count());
    }

    // Six twins, each shape scoped and not: 0 and 1 coalescing, 2 and 3 log, 4 and 5 run.
    private static (WorkShapeEnum Shape, WorkQueueOptions? Options)[] AllShapes =>
    [
        (WorkShapeEnum.Coalescing, null),
        (WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true }),
        (WorkShapeEnum.Log, null),
        (WorkShapeEnum.Log, new WorkQueueOptions { Scoped = true }),
        (WorkShapeEnum.Run, null),
        (WorkShapeEnum.Run, new WorkQueueOptions { Scoped = true }),
    ];

    // Items of the keys of every state that the queue's shape has, each after the claims of the ones before, so that
    // each claim takes the one item it names: a dead item; for a run, a finished one; for a coalescing item, one waiting
    // for a retry, due in two hours; a held item; and a waiting item, due in two hours.
    private async Task PrepareEveryStateAsync(IWorkStore store, WorkQueue queue, CancellationToken cancellationToken)
    {
        await _database.EnqueueDeadAsync(store, queue, "dead", cancellationToken);

        if (queue.Shape == WorkShapeEnum.Run)
        {
            await _database.EnqueueCommittedAsync(store, queue, "finished", null, cancellationToken);
            Assert.True(await store.CompleteAsync(null, await ClaimOneAsync(store, queue, "finished", cancellationToken), cancellationToken));
        }

        if (queue.Shape == WorkShapeEnum.Coalescing)
        {
            await _database.EnqueueCommittedAsync(store, queue, "retrying", null, cancellationToken);
            WorkClaim retrying = await ClaimOneAsync(store, queue, "retrying", cancellationToken);
            Assert.True(await store.RetryAsync(null, retrying, TwoHours, "The invoice was locked.", cancellationToken));
        }

        await _database.EnqueueCommittedAsync(store, queue, "held", null, cancellationToken);
        await ClaimOneAsync(store, queue, "held", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "waiting", null, TwoHours, cancellationToken);
    }

    private static async Task<WorkClaim> ClaimOneAsync(IWorkStore store, WorkQueue queue, string key, CancellationToken cancellationToken)
    {
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(key, claim.Item.Key);

        return claim;
    }

    // The requests run as single enqueues into the single twins, one after another in one transaction, and as a batch
    // into the batch twins in another, each set of twins first prepared alike. The batch then has the results of the
    // single enqueues, ids equal where theirs are, and each of its items the row of its twin: the twin that a result
    // names, or, for an item that prepare made and no result names, the one of the same key and state.
    private async Task AssertSameAsSingleEnqueuesAsync(
        (WorkShapeEnum Shape, WorkQueueOptions? Options)[] twins,
        Func<IWorkStore, Func<int, WorkQueue>, Task>? prepare,
        TwinRequest[] requests,
        CancellationToken cancellationToken)
    {
        IWorkStore store = _database.CreateStore();
        WorkQueue[] singles = [.. twins.Select(twin => ConformanceDatabase.CreateQueue(twin.Shape, twin.Options))];
        WorkQueue[] batches = [.. twins.Select(twin => ConformanceDatabase.CreateQueue(twin.Shape, twin.Options))];

        if (prepare is not null)
        {
            await prepare(store, twin => singles[twin]);
            await prepare(store, twin => batches[twin]);
        }

        var single = new List<WorkEnqueueResult>();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            foreach (TwinRequest request in requests)
            {
                single.Add(await store.EnqueueAsync(
                    transaction,
                    singles[request.Twin],
                    request.Key,
                    request.Scope,
                    request.Payload,
                    request.Delay,
                    cancellationToken));
            }

            await transaction.CommitAsync(cancellationToken);
        }

        IReadOnlyList<WorkEnqueueResult> batch = await EnqueueManyCommittedAsync(
            store,
            [.. requests.Select(request => new WorkEnqueueRequest(batches[request.Twin], request.Key, request.Scope, request.Payload, request.Delay))],
            cancellationToken);

        Assert.Equal(single.Select(result => result.Status), batch.Select(result => result.Status));

        var twinOf = new Dictionary<long, long>();

        for (int position = 0; position < requests.Length; position++)
        {
            if (twinOf.TryGetValue(single[position].ItemId, out long known))
            {
                Assert.Equal(known, batch[position].ItemId);
            }
            else
            {
                Assert.DoesNotContain(batch[position].ItemId, twinOf.Values);
                twinOf.Add(single[position].ItemId, batch[position].ItemId);
            }
        }

        for (int twin = 0; twin < twins.Length; twin++)
        {
            Dictionary<long, ItemRow> singleRows = await ReadRowsAsync(singles[twin], cancellationToken);
            Dictionary<long, ItemRow> batchRows = await ReadRowsAsync(batches[twin], cancellationToken);
            Assert.Equal(singleRows.Count, batchRows.Count);

            foreach ((long id, ItemRow row) in singleRows)
            {
                ItemRow batchRow = twinOf.TryGetValue(id, out long batchId)
                    ? batchRows[batchId]
                    : Assert.Single(batchRows, other => !twinOf.ContainsValue(other.Key) && other.Value.Key == row.Key && other.Value.State == row.State).Value;

                Assert.Equal(row with { DueAt = default, AgainDueAt = null }, batchRow with { DueAt = default, AgainDueAt = null });
                Assert.InRange((batchRow.DueAt - row.DueAt).Duration(), TimeSpan.Zero, TimeTolerance);
                Assert.Equal(row.AgainDueAt is null, batchRow.AgainDueAt is null);

                if (row.AgainDueAt is { } mark)
                {
                    Assert.InRange((batchRow.AgainDueAt!.Value - mark).Duration(), TimeSpan.Zero, TimeTolerance);
                }
            }
        }
    }

    private async Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyCommittedAsync(
        IWorkStore store,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        IReadOnlyList<WorkEnqueueResult> results = await store.EnqueueManyAsync(transaction, requests, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        Assert.Equal(requests.Count, results.Count);

        return results;
    }

    // The rows of the queue's items as another connection sees them, by id.
    private async Task<Dictionary<long, ItemRow>> ReadRowsAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        HashSet<long> keyHolders = await _database.ReadKeyHoldersAsync(queue, cancellationToken);
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT id, state, attempts, reason, item_key, scope, payload, due_at, again_due_at, lease_until, "
            + "finished_at, fence FROM moltaro_work_item WHERE queue = @queue";
        DbParameter parameter = read.CreateParameter();
        parameter.ParameterName = "@queue";
        parameter.Value = queue.Name;
        read.Parameters.Add(parameter);
        var rows = new Dictionary<long, ItemRow>();

        await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            long id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);

            rows[id] = new ItemRow(
                State: Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                Attempts: Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                Reason: reader.IsDBNull(3) ? null : reader.GetString(3),
                Key: reader.IsDBNull(4) ? null : reader.GetString(4),
                Scope: reader.IsDBNull(5) ? null : reader.GetString(5),
                Payload: reader.IsDBNull(6) ? null : reader.GetString(6),
                HasActiveKey: keyHolders.Contains(id),
                DueAt: reader.GetDateTime(7),
                AgainDueAt: reader.IsDBNull(8) ? null : reader.GetDateTime(8),
                Leased: !reader.IsDBNull(9),
                Finished: !reader.IsDBNull(10),
                Fence: Convert.ToInt64(reader.GetValue(11), CultureInfo.InvariantCulture));
        }

        return rows;
    }

    // A request of a case of twins, whose queue is the twin at its index.
    private sealed record TwinRequest(int Twin, string? Key = null, string? Scope = null, string? Payload = null, TimeSpan? Delay = null);

    // What a case compares of an item: its row, without the columns that only its identity or the instant of a write
    // sets.
    private sealed record ItemRow(
        int State,
        int Attempts,
        string? Reason,
        string? Key,
        string? Scope,
        string? Payload,
        bool HasActiveKey,
        DateTime DueAt,
        DateTime? AgainDueAt,
        bool Leased,
        bool Finished,
        long Fence);
}
