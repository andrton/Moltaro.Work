using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// The setting of the database that CheckDatabaseAsync of PostgreSqlWorkStore checks besides the schema version: the
// database's encoding is UTF8. SQL_ASCII stands for another encoding, because it fits the server's locale.
public sealed class CheckDatabaseTests
{
    private readonly PostgreSqlDatabase _database;

    public CheckDatabaseTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_database_whose_encoding_is_not_UTF8_is_refused_naming_its_encoding()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using PostgreSqlDatabase other = await _database.CreateEmptyDatabaseAsync("SQL_ASCII", cancellationToken);
        IWorkStore store = other.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("SQL_ASCII", refused.Message, StringComparison.Ordinal);
        Assert.Contains("UTF8", refused.Message, StringComparison.Ordinal);
    }
}
