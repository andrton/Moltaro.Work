using Npgsql;

namespace Moltaro.Work.Samples;

// The application's own tables, which the business writes of the samples change. They stand for the tables that an
// application has before it uses the library, so Program.cs creates them once, before 02, and the samples show only
// the use of the library.
internal static class ApplicationTables
{
    public static async Task CreateWhereMissingAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);
        await using NpgsqlCommand create = dataSource.CreateCommand(
            "CREATE TABLE IF NOT EXISTS sample_invoice_line (invoice_id bigint NOT NULL, amount numeric(12, 2) NOT NULL)");

        await create.ExecuteNonQueryAsync(cancellationToken);
    }
}
