using System.Data;
using System.Data.Common;
using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;
using MySqlConnector;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area HandlerTransaction, on MySQL, and the cases of MySQL alone: two more ways in which
// the session leaves the handler's transaction before the outcome, and a handler that commits and begins again.
public sealed class MySqlHandlerTransactionTests : HandlerTransactionConformance, IClassFixture<MySqlDatabase>
{
    // The rows that the other transaction of the deadlock writes, so that InnoDB, which rolls back the transaction that
    // changed fewer rows, picks the handler's as its victim.
    private const int HeavierBy = 20;

    private readonly MySqlDatabase _database;

    public MySqlHandlerTransactionTests(MySqlDatabase database)
        : base(database)
    {
        _database = database;
    }

    // Case 5: the handler catches a deadlock of its own statement, which rolled its transaction back, and goes on.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transaction_that_a_caught_deadlock_rolled_back_before_the_outcome_fails_the_outcomes_write_and_the_attempt_is_counted(bool reclaimed)
    {
        string table = await CreateTableAsync(TestContext.Current.CancellationToken);

        await AssertTransactionEndedBeforeTheOutcomeAsync(
            (item, token) => CatchDeadlockAsync(item.Transaction!, table, token),
            reclaimed,
            rowCommitted: false);
    }

    // Case 5: the handler runs a statement that commits implicitly, which commits its write.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transaction_that_a_statement_committed_implicitly_before_the_outcome_fails_the_outcomes_write_and_the_attempt_is_counted(bool reclaimed)
    {
        string table = "conformance_implicit_" + Guid.NewGuid().ToString("N");

        await AssertTransactionEndedBeforeTheOutcomeAsync(
            (item, token) => ExecuteAsync(item.Transaction!, $"CREATE TABLE {table} (id int)", token),
            reclaimed,
            rowCommitted: true);
    }

    // MySqlConnector ends its transaction object at a commit through it, so the outcome's write in it fails and the
    // attempt is counted; the handler's write committed without the fence.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_commits_and_begins_again_through_the_drivers_API_fails_the_outcomes_write(bool reclaimed)
    {
        (WorkAttemptOutcomeEnum outcome, int rows) = await CommitAndBeginAgainAsync(
            (item, token) =>
            {
                item.Transaction!.DbTransaction.Commit();
                item.Transaction.Connection.BeginTransaction();

                return Task.CompletedTask;
            },
            reclaimed);

        Assert.Equal((reclaimed ? WorkAttemptOutcomeEnum.Refused : WorkAttemptOutcomeEnum.Retried, 1), (outcome, rows));
    }

    // MySqlConnector does not see a COMMIT and a START TRANSACTION in SQL, and the session is in a transaction again, so
    // the outcome's write passes the savepoint's check: the attempt completes, and the handler's write committed
    // without the fence. The guide states it as a limitation.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_commits_and_begins_again_in_SQL_passes_the_check_and_its_write_committed_without_the_fence(bool reclaimed)
    {
        (WorkAttemptOutcomeEnum outcome, int rows) = await CommitAndBeginAgainAsync(
            (item, token) => ExecuteAsync(item.Transaction!, "COMMIT; START TRANSACTION", token),
            reclaimed);

        Assert.Equal((reclaimed ? WorkAttemptOutcomeEnum.Refused : WorkAttemptOutcomeEnum.Completed, 1), (outcome, rows));
    }

    // The handler holds a row of table; another transaction writes HeavierBy rows and a contested one; the handler's
    // write of the contested row waits for it, and the other transaction's write of the handler's row closes the
    // circle. InnoDB rolls the handler's transaction back, and the handler catches the deadlock.
    private async Task CatchDeadlockAsync(WorkTransaction transaction, string table, CancellationToken cancellationToken)
    {
        await InsertAsync(transaction.Connection, transaction.DbTransaction, table, "handler", cancellationToken);

        await using DbConnection otherConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction other = await otherConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        for (int row = 0; row < HeavierBy; row++)
        {
            await InsertAsync(otherConnection, other, table, $"heavy-{row}", cancellationToken);
        }

        await InsertAsync(otherConnection, other, table, "contested", cancellationToken);

        Task contested = InsertAsync(transaction.Connection, transaction.DbTransaction, table, "contested", cancellationToken);
        await _database.WaitUntilBlockedAsync(otherConnection, cancellationToken);
        Task closing = InsertAsync(otherConnection, other, table, "handler", cancellationToken);

        MySqlException deadlock = await Assert.ThrowsAsync<MySqlException>(() => contested);
        Assert.Equal(MySqlErrorCode.LockDeadlock, deadlock.ErrorCode);

        await closing;
        await other.RollbackAsync(cancellationToken);
    }

    private static async Task InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        string rowKey,
        CancellationToken cancellationToken)
    {
        await using DbCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"INSERT INTO {table} (row_key, item_id) VALUES (@row_key, 0)";
        DbParameter parameter = insert.CreateParameter();
        parameter.ParameterName = "@row_key";
        parameter.Value = rowKey;
        insert.Parameters.Add(parameter);

        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
