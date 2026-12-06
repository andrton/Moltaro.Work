using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area HandlerTransaction, on SQL Server, and a handler that commits and begins again.
public sealed class SqlServerHandlerTransactionTests : HandlerTransactionConformance
{
    public SqlServerHandlerTransactionTests(SqlServerDatabase database)
        : base(database)
    {
    }

    // The connection's next BeginTransaction makes another SqlTransaction, and the attempt's has no connection once it
    // committed, so the outcome's write in it fails and the attempt is counted; the handler's write committed without
    // the fence.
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

    // SqlClient sets the attempt's transaction's connection to null once the server reported its end at the COMMIT, and
    // does not take the transaction that a BEGIN TRANSACTION then begins for it, so the outcome's write fails and the
    // attempt is counted; the handler's write committed without the fence. SqlClient runs the BEGIN TRANSACTION,
    // bound to the ended transaction, as a command without one.
    [Theory(Skip = SkipReason.NotImplemented)]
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
