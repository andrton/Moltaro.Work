using System.Data;
using System.Data.Common;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// A caller's enqueue of a new key at SERIALIZABLE holds a key-range lock in the index of the active keys, up to the next
// key there, until its transaction ends. A dead coalescing item keeps its key, and its delete removes that key from the
// index; SQL Server alone has such a lock, so this case is the provider's own.
public sealed class KeyRangeLockTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(1);

    private readonly SqlServerDatabase _database;

    public KeyRangeLockTests(SqlServerDatabase database)
    {
        _database = database;
    }

    // invoice-n is the next key after invoice-m: the delete skips the expired dead item while the caller's transaction
    // keeps the range up to its key locked, instead of waiting for that transaction, and deletes it once it ended.
    [Fact]
    public async Task A_delete_skips_a_dead_item_whose_key_a_serializable_enqueue_of_the_key_before_it_keeps_locked()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueDeadAsync(store, queue, "invoice-n", cancellationToken);
        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-m", null, null, null, cancellationToken);

            Assert.Equal(0, await store.DeleteExpiredAsync(queue, 10, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken));

            await transaction.RollbackAsync(cancellationToken);
        }

        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
    }
}
