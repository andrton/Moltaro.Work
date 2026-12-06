using System.Data.Common;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.PostgreSql.Tests.Conformance;

// The conformance cases of the area HandlerTransaction, on PostgreSQL, and a handler that commits and begins again.
public sealed class PostgreSqlHandlerTransactionTests : HandlerTransactionConformance
{
    public PostgreSqlHandlerTransactionTests(PostgreSqlDatabase database)
        : base(database)
    {
    }

    // Npgsql recycles its transaction object: the connection's next BeginTransaction hands back the attempt's, so the
    // outcome's write in it passes the check. The attempt completes, and the handler's write committed without the
    // fence. The guide states it as a limitation.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_commits_and_begins_again_through_the_drivers_API_passes_the_check_and_its_write_committed_without_the_fence(bool reclaimed)
    {
        (WorkAttemptOutcomeEnum outcome, int rows) = await CommitAndBeginAgainAsync(
            (item, token) =>
            {
                item.Transaction!.DbTransaction.Commit();
                item.Transaction.Connection.BeginTransaction();

                return Task.CompletedTask;
            },
            reclaimed);

        Assert.Equal((reclaimed ? WorkAttemptOutcomeEnum.Refused : WorkAttemptOutcomeEnum.Completed, 1), (outcome, rows));
    }

    // Npgsql follows the session's transaction status: it refuses the outcome's write after a COMMIT in SQL, as case 5
    // shows, and takes the transaction that a START TRANSACTION then begins for the attempt's, so the write passes the
    // check. The attempt completes, and the handler's write committed without the fence. The guide states it as a
    // limitation.
    [Theory(Skip = SkipReason.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_commits_and_begins_again_in_SQL_passes_the_check_and_its_write_committed_without_the_fence(bool reclaimed)
    {
        (WorkAttemptOutcomeEnum outcome, int rows) = await CommitAndBeginAgainAsync(
            async (item, token) =>
            {
                await ExecuteAsync(item.Transaction!, "COMMIT", token);

                // Npgsql refuses a command bound to the transaction that the COMMIT ended.
                await using DbCommand begin = item.Transaction!.Connection.CreateCommand();
                begin.CommandText = "START TRANSACTION";
                await begin.ExecuteNonQueryAsync(token);
            },
            reclaimed);

        Assert.Equal((reclaimed ? WorkAttemptOutcomeEnum.Refused : WorkAttemptOutcomeEnum.Completed, 1), (outcome, rows));
    }
}
