using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Measurements.Databases;

// A database of the program's own on the PostgreSQL server that MOLTARO_WORK_POSTGRESQL names, in UTF8, as the provider
// needs.
internal sealed class PostgreSqlDatabase : MeasuredDatabase
{
    private readonly NpgsqlDataSource _dataSource;

    private readonly string _serverConnectionString;

    private readonly string _name;

    private PostgreSqlDatabase(NpgsqlDataSource dataSource, string serverConnectionString, string name)
        : base(dataSource)
    {
        _dataSource = dataSource;
        _serverConnectionString = serverConnectionString;
        _name = name;
    }

    public override string Driver => "Npgsql " + VersionOf(typeof(NpgsqlConnection));

    public static async Task<MeasuredDatabase> CreateAsync(string serverConnectionString, CancellationToken cancellationToken)
    {
        string name = NewName;

        await using (var server = new NpgsqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\" TEMPLATE template0 ENCODING 'UTF8'", server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        var builder = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = name };

        return new PostgreSqlDatabase(NpgsqlDataSource.Create(builder), serverConnectionString, name);
    }

    public override IWorkStore CreateStore()
    {
        return new PostgreSqlWorkStore(_dataSource);
    }

    public override async Task<string> ReadServerAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlCommand read = _dataSource.CreateCommand("SHOW server_version");

        return "PostgreSQL " + await read.ExecuteScalarAsync(cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync();

        await using var server = new NpgsqlConnection(_serverConnectionString);
        await server.OpenAsync();

        await using var drop = new NpgsqlCommand($"DROP DATABASE \"{_name}\" WITH (FORCE)", server);
        await drop.ExecuteNonQueryAsync();
    }
}
