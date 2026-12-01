using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Moltaro.Work.SqlServer.Tests.Store;

// ApplySchemaAsync of SqlServerWorkStore, as every operation of the store: a token that is already cancelled gives a
// cancelled task before anything else. Nothing listens on port 1 of the loopback address, so a call that opened a
// connection would fail. What the call applies is stated by the conformance cases of the area Schema.
public sealed class ApplySchemaTests
{
    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        await using DbDataSource dataSource = CreateUnreachableDataSource();
        var store = new SqlServerWorkStore(dataSource);

        Task apply = store.ApplySchemaAsync(new CancellationToken(canceled: true));

        Assert.True(apply.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
    }

    private static DbDataSource CreateUnreachableDataSource()
    {
        return SqlClientFactory.Instance.CreateDataSource(
            new SqlConnectionStringBuilder { DataSource = "127.0.0.1,1" }.ConnectionString);
    }
}
