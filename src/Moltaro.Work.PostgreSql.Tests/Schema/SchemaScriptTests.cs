using System.Data.Common;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport;

namespace Moltaro.Work.PostgreSql.Tests.Schema;

// The schema scripts of versions 1 and 2. The database of the run was created empty and given both scripts in order
// (PostgreSqlDatabase), so the run itself applies them to an empty database.
public sealed class SchemaScriptTests
{
    private readonly PostgreSqlDatabase _database;

    public SchemaScriptTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_script_applies_to_an_empty_database_and_records_its_version_which_is_SchemaVersion()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM moltaro_work_schema";

        var versions = new List<int>();

        await using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                versions.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal([2], versions);
        Assert.Equal(2, PostgreSqlWorkStore.SchemaVersion);
    }
}
