using Npgsql;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// ApplySchemaAsync of PostgreSqlWorkStore, as every operation of the store until its sprint: a token that is already
// cancelled gives a cancelled task, and otherwise the call throws NotSupportedException. Nothing listens on port 1 of
// the loopback address, so a call that opened a connection would fail.
public sealed class ApplySchemaTests
{
    [Fact]
    public async Task A_token_that_is_already_cancelled_gives_a_cancelled_task()
    {
        await using NpgsqlDataSource dataSource = CreateUnreachableDataSource();
        var store = new PostgreSqlWorkStore(dataSource);

        Task apply = store.ApplySchemaAsync(new CancellationToken(canceled: true));

        Assert.True(apply.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
    }

    [Fact]
    public async Task Applying_the_schema_is_not_supported_yet()
    {
        await using NpgsqlDataSource dataSource = CreateUnreachableDataSource();
        var store = new PostgreSqlWorkStore(dataSource);

        Assert.Throws<NotSupportedException>(() => { _ = store.ApplySchemaAsync(TestContext.Current.CancellationToken); });
    }

    private static NpgsqlDataSource CreateUnreachableDataSource()
    {
        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder { Host = "127.0.0.1", Port = 1 });
    }
}
