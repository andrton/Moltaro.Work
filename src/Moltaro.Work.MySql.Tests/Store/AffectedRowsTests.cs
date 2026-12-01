using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Store;

// MySqlConnector counts the rows that a statement found, or, with UseAffectedRows, those it changed, a setting of the
// application's connection string, which the store's own operations use too. An enqueue that coalesces and changes
// nothing, or finds its key active, counts one row found and none changed, as an insert counts one. Every status and
// every fenced write's result is the same under either setting.
public sealed class AffectedRowsTests
{
    private readonly MySqlDatabase _database;

    public AffectedRowsTests(MySqlDatabase database)
    {
        _database = database;
    }

    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_status_of_an_enqueue_and_a_requeue_and_the_result_of_a_fenced_write_hold_whatever_UseAffectedRows_sets(bool useAffectedRows)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var builder = new MySqlConnectionStringBuilder(_database.ConnectionString) { UseAffectedRows = useAffectedRows };
        await using var dataSource = new MySqlDataSource(builder.ConnectionString);
        var store = new MySqlWorkStore(dataSource);
        WorkQueue invoices = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue imports = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);

        WorkEnqueueResult added = await EnqueueAsync(dataSource, store, invoices, "invoice-7", cancellationToken);
        WorkEnqueueResult coalesced = await EnqueueAsync(dataSource, store, invoices, "invoice-7", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);
        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Coalesced, added.ItemId), coalesced);

        WorkEnqueueResult run = await EnqueueAsync(dataSource, store, imports, "import-7", cancellationToken);
        WorkEnqueueResult active = await EnqueueAsync(dataSource, store, imports, "import-7", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, run.Status);
        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.KeyActive, run.ItemId), active);

        // The coalescing item is dead, then revived by an enqueue of its key.
        WorkClaim given = Assert.Single((await store.ClaimAsync(invoices, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(given, "The invoice is gone.", cancellationToken));
        Assert.Equal(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, added.ItemId), await EnqueueAsync(dataSource, store, invoices, "invoice-7", cancellationToken));

        // The first claim of the revived item is reclaimed after its lease ended: its write is refused, the current one's is
        // accepted.
        WorkClaim reclaimed = Assert.Single((await store.ClaimAsync(invoices, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(invoices, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim current = Assert.Single((await store.ClaimAsync(invoices, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.False(await store.CompleteAsync(reclaimed, cancellationToken));
        Assert.True(await store.CompleteAsync(current, cancellationToken));

        // The run is dead, requeued once, and not dead for a second requeue.
        WorkClaim failed = Assert.Single((await store.ClaimAsync(imports, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(failed, "The file is gone.", cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(imports, run.ItemId, cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(imports, run.ItemId, cancellationToken));
    }

    // Enqueues an item through a connection of the data source, in a transaction of its own, and commits it.
    private static async Task<WorkEnqueueResult> EnqueueAsync(
        MySqlDataSource dataSource,
        IWorkStore store,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        string? payload = queue.Shape == WorkShapeEnum.Coalescing ? null : "{}";

        WorkEnqueueResult result = await store.EnqueueAsync(transaction, queue, key, null, payload, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return result;
    }
}
