using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area HandlerTransaction, on SQL Server, and the cases of SQL Server alone: a handler that
// begins a nested transaction, and one that commits and begins again.
public sealed class SqlServerHandlerTransactionTests : HandlerTransactionConformance
{
    public SqlServerHandlerTransactionTests(SqlServerDatabase database)
        : base(database)
    {
    }

    // The handler begins a nested transaction and writes in it. SqlClient cannot see it, and its commit would only lower
    // @@TRANCOUNT to 1, so the outcome's write refuses to run unless @@TRANCOUNT is 1: the write fails, the transaction
    // is rolled back with every write of the handler, and the attempt is counted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_begins_a_nested_transaction_fails_the_outcomes_write_and_none_of_its_writes_commit(bool reclaimed)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string nested = await CreateTableAsync(cancellationToken);
        long itemId = 0;

        await AssertTransactionEndedBeforeTheOutcomeAsync(
            async (item, token) =>
            {
                itemId = item.Id;
                await ExecuteAsync(item.Transaction!, "BEGIN TRANSACTION", token);
                await ExecuteAsync(item.Transaction!, $"INSERT INTO {nested} (row_key, item_id) VALUES ('nested', {item.Id})", token);
            },
            reclaimed,
            rowCommitted: false);

        Assert.Equal(0, await CountRowsAsync(nested, itemId, cancellationToken));
    }

    // The connection's next BeginTransaction makes another SqlTransaction, and the attempt's has no connection once it
    // committed, so the outcome's write in it fails and the attempt is counted; the handler's write committed without
    // the fence.
    [Theory]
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

    // SqlClient sets the attempt's transaction's connection to null once the server reported its end at the COMMIT, and
    // does not take the transaction that a BEGIN TRANSACTION then begins for it, so the outcome's write fails and the
    // attempt is counted; the handler's write committed without the fence. SqlClient runs the BEGIN TRANSACTION,
    // bound to the ended transaction, as a command without one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_commits_and_begins_again_in_SQL_fails_the_outcomes_write(bool reclaimed)
    {
        (WorkAttemptOutcomeEnum outcome, int rows) = await CommitAndBeginAgainAsync(
            async (item, token) =>
            {
                await ExecuteAsync(item.Transaction!, "COMMIT", token);
                await ExecuteAsync(item.Transaction!, "BEGIN TRANSACTION", token);
            },
            reclaimed);

        Assert.Equal((reclaimed ? WorkAttemptOutcomeEnum.Refused : WorkAttemptOutcomeEnum.Retried, 1), (outcome, rows));
    }
}
