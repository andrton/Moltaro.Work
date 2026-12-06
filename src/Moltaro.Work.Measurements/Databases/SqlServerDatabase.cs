using System.Data.Common;
using Microsoft.Data.SqlClient;
using Moltaro.Work.Measurements.Counting;
using Moltaro.Work.SqlServer;

namespace Moltaro.Work.Measurements.Databases;

// A database of the program's own on the SQL Server that MOLTARO_WORK_SQLSERVER names, with READ_COMMITTED_SNAPSHOT
// on, as the provider needs.
internal sealed class SqlServerDatabase : MeasuredDatabase
{
    private readonly string _serverConnectionString;

    private readonly string _name;

    private SqlServerDatabase(DbDataSource dataSource, string serverConnectionString, string name)
        : base(dataSource)
    {
        _serverConnectionString = serverConnectionString;
        _name = name;
    }

    public override string Driver => "Microsoft.Data.SqlClient " + VersionOf(typeof(SqlConnection));

    // SqlClient sends the begin of a transaction as a request of its own, as it sends the commit.
    public override bool SendsBeginAlone => true;

    // SqlClient marks the next request of a pooled connection to reset it, and sends nothing of its own for the reset.
    public override bool ResetsWhenOpened => false;

    public static async Task<MeasuredDatabase> CreateAsync(string serverConnectionString, CancellationToken cancellationToken)
    {
        string name = NewName;

        await using (var server = new SqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new SqlCommand(
                $"CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT ON;",
                server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        var builder = new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = name };
        DbDataSource dataSource = SqlClientFactory.Instance.CreateDataSource(builder.ConnectionString);

        return new SqlServerDatabase(dataSource, serverConnectionString, name);
    }

    public override IWorkStore CreateStore(DbDataSource dataSource)
    {
        return new SqlServerWorkStore(dataSource);
    }

    public override IDisposable CountCommands(Counter commands)
    {
        return new SqlClientCommandObserver(commands);
    }

    // The first line of @@VERSION, which names the release and its update, and whether the metadata of tempdb is
    // memory-optimized, which the rate of concurrent enqueues depends on.
    public override async Task<string> ReadServerAsync(CancellationToken cancellationToken)
    {
        await using DbCommand read = DataSource.CreateCommand(
            "SELECT @@VERSION, CAST(SERVERPROPERTY('IsTempDBMetadataMemoryOptimized') AS int)");
        await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        string version = reader.GetString(0).Split('\n')[0].Trim();
        string tempdb = !reader.IsDBNull(1) && reader.GetInt32(1) == 1 ? "on" : "off";

        return $"{version}, memory-optimized tempdb metadata {tempdb}";
    }

    public override async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        SqlConnection.ClearAllPools();

        await using var server = new SqlConnection(_serverConnectionString);
        await server.OpenAsync();

        await using var drop = new SqlCommand(
            $"ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}];",
            server);
        await drop.ExecuteNonQueryAsync();
    }
}
