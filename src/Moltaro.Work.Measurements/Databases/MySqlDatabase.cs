using Moltaro.Work.MySql;
using MySqlConnector;

namespace Moltaro.Work.Measurements.Databases;

// A database of the program's own on the MySQL server that MOLTARO_WORK_MYSQL names.
internal sealed class MySqlDatabase : MeasuredDatabase
{
    private readonly MySqlDataSource _dataSource;

    private readonly string _serverConnectionString;

    private readonly string _name;

    private MySqlDatabase(MySqlDataSource dataSource, string serverConnectionString, string name)
        : base(dataSource)
    {
        _dataSource = dataSource;
        _serverConnectionString = serverConnectionString;
        _name = name;
    }

    public override string Driver => "MySqlConnector " + VersionOf(typeof(MySqlConnection));

    public static async Task<MeasuredDatabase> CreateAsync(string serverConnectionString, CancellationToken cancellationToken)
    {
        string name = NewName;

        await using (var server = new MySqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new MySqlCommand($"CREATE DATABASE `{name}`", server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        var builder = new MySqlConnectionStringBuilder(serverConnectionString) { Database = name };

        return new MySqlDatabase(new MySqlDataSource(builder.ConnectionString), serverConnectionString, name);
    }

    public override IWorkStore CreateStore()
    {
        return new MySqlWorkStore(_dataSource);
    }

    public override async Task<string> ReadServerAsync(CancellationToken cancellationToken)
    {
        await using MySqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var read = new MySqlCommand("SELECT VERSION()", connection);

        return "MySQL " + await read.ExecuteScalarAsync(cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync();

        await using var server = new MySqlConnection(_serverConnectionString);
        await server.OpenAsync();

        await using var drop = new MySqlCommand($"DROP DATABASE `{_name}`", server);
        await drop.ExecuteNonQueryAsync();
    }
}
