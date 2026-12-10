using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Store;

// A caller's session with sql_safe_updates on, as MySQL's client sets it with --safe-updates: an UPDATE or a DELETE
// that names its rows by no key fails with 1175. The single enqueues work on such a session, and so does a batch
// enqueue, whose statements on its temporary table name their rows by its primary key.
public sealed class SafeUpdatesTests : IClassFixture<MySqlDatabase>
{
    private readonly MySqlDatabase _database;

    public SafeUpdatesTests(MySqlDatabase database)
    {
        _database = database;
    }

    // The requests meet a waiting item, a dead coalescing item, which the batch revives, and new keys, each key twice,
    // and add a log item without a key: once as single enqueues into one pair of queues, once as a batch into a twin
    // pair, each prepared alike, each on a session with sql_safe_updates on.
    [Fact]
    public async Task A_batch_enqueue_on_a_session_with_sql_safe_updates_commits_as_its_single_enqueues_do()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        IWorkStore store = _database.CreateStore();
        WorkQueue[] summaries = [ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing), ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing)];
        WorkQueue[] notices = [ConformanceDatabase.CreateQueue(WorkShapeEnum.Log), ConformanceDatabase.CreateQueue(WorkShapeEnum.Log)];

        foreach (WorkQueue queue in summaries)
        {
            await _database.EnqueueDeadAsync(store, queue, "invoice-2", cancellationToken);
            await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        }

        WorkEnqueueRequest[] Requests(int twin) =>
        [
            new WorkEnqueueRequest(summaries[twin], Key: "invoice-1"),
            new WorkEnqueueRequest(summaries[twin], Key: "invoice-2"),
            new WorkEnqueueRequest(summaries[twin], Key: "invoice-3"),
            new WorkEnqueueRequest(summaries[twin], Key: "invoice-2"),
            new WorkEnqueueRequest(summaries[twin], Key: "invoice-3"),
            new WorkEnqueueRequest(notices[twin], Key: "notice-1", Payload: "{}"),
            new WorkEnqueueRequest(notices[twin], Key: "notice-1", Payload: "{}"),
            new WorkEnqueueRequest(notices[twin], Payload: "{}"),
        ];

        var single = new List<WorkEnqueueResult>();

        await using (DbConnection connection = await OpenSafeUpdatesConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            foreach (WorkEnqueueRequest request in Requests(0))
            {
                single.Add(await store.EnqueueAsync(
                    transaction,
                    request.Queue,
                    request.Key,
                    request.Scope,
                    request.Payload,
                    request.Delay,
                    cancellationToken));
            }

            await transaction.CommitAsync(cancellationToken);
        }

        IReadOnlyList<WorkEnqueueResult> batch;

        await using (DbConnection connection = await OpenSafeUpdatesConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            batch = await store.EnqueueManyAsync(transaction, Requests(1), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal(single.Select(result => result.Status), batch.Select(result => result.Status));
        Assert.Equal(batch[1].ItemId, batch[3].ItemId);
        Assert.Equal(batch[2].ItemId, batch[4].ItemId);
        Assert.Equal(batch[5].ItemId, batch[6].ItemId);
    }

    // A connection whose session refuses an UPDATE or a DELETE that names its rows by no key. The pool resets the
    // session when the connection is opened again, so the setting stays with this case.
    private async Task<DbConnection> OpenSafeUpdatesConnectionAsync(CancellationToken cancellationToken)
    {
        DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand set = connection.CreateCommand();
        set.CommandText = "SET SESSION sql_safe_updates = 1";

        await set.ExecuteNonQueryAsync(cancellationToken);

        return connection;
    }
}
