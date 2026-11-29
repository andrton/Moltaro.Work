using System.Data.Common;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using Npgsql;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// A completion that PostgreSQL ends as the victim of a deadlock. While the completion waits for the transaction that
// changed its item's row, it holds the row's tuple lock, so a transaction that then locks the row queues behind it. An
// enqueue queues there only in a short window inside its statement, after its check of the unique index, so the case
// locks the row with a SELECT FOR UPDATE of its own. With the first transaction waiting for the second on another key,
// the completion is in the cycle and, having waited longest, is the one PostgreSQL ends; the store tries it again, which
// the count of its statements shows.
public sealed class CompletionDeadlockTests
{
    private readonly PostgreSqlDatabase _database;

    public CompletionDeadlockTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_completion_that_PostgreSQL_ends_as_a_deadlock_victim_is_tried_again_and_completes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken)).Claims;
        WorkClaim completed = claims.Single(claim => claim.Item.Key == "invoice-1");
        var statements = new StatementCount();
        IWorkStore completing = _database.CreateStore(statements);

        await using DbConnection firstConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection secondConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction first = await firstConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction second = await secondConnection.BeginTransactionAsync(cancellationToken);

        await store.EnqueueAsync(first, queue, "invoice-1", null, null, null, cancellationToken);
        Task<bool> completion = completing.CompleteAsync(completed, cancellationToken);
        await _database.WaitUntilBlockedAsync(firstConnection, cancellationToken);

        await store.EnqueueAsync(second, queue, "invoice-2", null, null, null, cancellationToken);
        Task<WorkEnqueueResult> firstOnSecondKey = store.EnqueueAsync(first, queue, "invoice-2", null, null, null, cancellationToken);
        await _database.WaitUntilBlockedAsync(secondConnection, cancellationToken);

        await using var lockRow = new NpgsqlCommand(
            "SELECT 1 FROM moltaro_work_item WHERE id = @id FOR UPDATE",
            (NpgsqlConnection)secondConnection,
            (NpgsqlTransaction)second);
        lockRow.Parameters.Add(new NpgsqlParameter<long>("id", completed.Item.Id));
        Task<int> secondOnFirstRow = lockRow.ExecuteNonQueryAsync(cancellationToken);

        // After the completion was ended, the two transactions wait for each other, and PostgreSQL ends one of them.
        bool firstEnded = await EndedAsDeadlockVictimAsync(firstOnSecondKey);
        bool secondEnded = await EndedAsDeadlockVictimAsync(secondOnFirstRow);
        Assert.NotEqual(firstEnded, secondEnded);
        await (firstEnded ? first : second).RollbackAsync(cancellationToken);
        await (firstEnded ? second : first).CommitAsync(cancellationToken);

        Assert.True(await completion);

        // The statement that the deadlock ended, and the one that completed the item.
        Assert.Equal(2, statements.Value);
    }

    // Whether the task failed as the victim of a deadlock; it fails with nothing else.
    private static async Task<bool> EndedAsDeadlockVictimAsync(Task task)
    {
        try
        {
            await task;

            return false;
        }
        catch (PostgresException failure) when (failure.SqlState == PostgresErrorCodes.DeadlockDetected)
        {
            return true;
        }
    }
}
