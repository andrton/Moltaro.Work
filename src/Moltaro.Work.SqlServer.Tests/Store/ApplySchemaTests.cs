using System.Data.Common;
using Microsoft.Data.SqlClient;
using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Store;

// ApplySchemaAsync of SqlServerWorkStore. As every operation of the store, a token that is already cancelled gives a
// cancelled task before anything else; nothing listens on port 1 of the loopback address, so a call that opened a
// connection would fail. A call runs every step it applies in one transaction. Its read of the version waits for a table
// that another transaction created and has not committed, so a call that starts after another call's CREATE TABLE
// reads the version that call commits. Only two calls that both read before either creates a table meet the duplicate,
// error 2714, after which the loser reads the version again and applies the steps still missing; the conformance cases
// of calls at once reach that path by chance. What the call applies otherwise is stated by the conformance cases of the
// area Schema.
public sealed class ApplySchemaTests
{
    private readonly SqlServerDatabase _database;

    public ApplySchemaTests(SqlServerDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        await using DbDataSource dataSource = CreateUnreachableDataSource();
        var store = new SqlServerWorkStore(dataSource);

        Task apply = store.ApplySchemaAsync(new CancellationToken(canceled: true));

        Assert.True(apply.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
    }

    // A call of version 1, as a process of 0.1 makes it, has applied the script of version 1 in its transaction and not
    // committed: the call of this store waits in its read of the version, because SQL Server's OBJECT_ID waits for the
    // uncommitted table. Once that transaction committed, the read finds version 1 and the call applies step 2 in its
    // first transaction, without meeting the duplicate.
    [Fact]
    public async Task A_call_that_loses_to_a_call_of_version_1_on_an_empty_database_applies_step_2()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (DbCommand version1 = connection.CreateCommand())
            {
                version1.Transaction = transaction;
                version1.CommandText = SqlServerWorkStore.GetSchemaScript(1);
                await version1.ExecuteNonQueryAsync(cancellationToken);
            }

            Task apply = store.ApplySchemaAsync(cancellationToken);
            await empty.WaitUntilBlockedAsync(connection, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await apply.WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
        }

        Assert.Equal([2], await empty.ReadSchemaVersionsAsync(cancellationToken));
    }

    private static DbDataSource CreateUnreachableDataSource()
    {
        return SqlClientFactory.Instance.CreateDataSource(
            new SqlConnectionStringBuilder { DataSource = "127.0.0.1,1" }.ConnectionString);
    }
}
