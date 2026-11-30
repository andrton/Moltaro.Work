using System.Data;
using System.Data.Common;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// A caller's enqueue of a new key at SERIALIZABLE finds that no item has the key with a read WITH (READCOMMITTEDLOCK),
// which takes no key-range lock in the index of the active keys. A dead coalescing item keeps its key, and its delete
// removes that key from the index; a key-range lock up to it would make that delete wait for the caller's transaction.
// SQL Server alone has such a lock, so this case is the provider's own.
public sealed class KeyRangeLockTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(1);

    private readonly SqlServerDatabase _database;

    public KeyRangeLockTests(SqlServerDatabase database)
    {
        _database = database;
    }

    // invoice-n is the next key after invoice-m: while the caller's transaction is open, the delete deletes the expired
    // dead item without waiting for it.
    [Fact]
    public async Task A_delete_beside_a_serializable_enqueue_of_the_key_before_a_dead_items_key_deletes_that_item_without_waiting()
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

            Assert.Equal(1, await store.DeleteExpiredAsync(queue, 10, cancellationToken).WaitAsync(ConformanceDatabase.Deadline, cancellationToken));

            await transaction.RollbackAsync(cancellationToken);
        }
    }
}
