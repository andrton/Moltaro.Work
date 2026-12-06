using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Moltaro.Work.Measurements.Counting;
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

    // The count that the filters of the data source's tracing add to, set by CountCommands.
    private readonly StrongBox<Counter?> _commands;

    private PostgreSqlDatabase(NpgsqlDataSource dataSource, string serverConnectionString, string name, StrongBox<Counter?> commands)
        : base(dataSource)
    {
        _dataSource = dataSource;
        _serverConnectionString = serverConnectionString;
        _name = name;
        _commands = commands;
    }

    public override string Driver => "Npgsql " + VersionOf(typeof(NpgsqlConnection));

    // Npgsql writes the BEGIN of a transaction in front of the transaction's first command.
    public override bool SendsBeginAlone => false;

    // Npgsql writes the reset of a pooled connection in front of the connection's next query.
    public override bool ResetsWhenOpened => false;

    // Npgsql calls the filters of a data source's tracing once for each command and each batch it executes, and for
    // nothing it sends by itself, such as BEGIN and COMMIT, but only while a listener listens to its ActivitySource, so
    // they cost nothing outside CountCommands. They count and return false, so that nothing is traced.
    public static async Task<MeasuredDatabase> CreateAsync(string serverConnectionString, CancellationToken cancellationToken)
    {
        string name = NewName;

        await using (var server = new NpgsqlConnection(serverConnectionString))
        {
            await server.OpenAsync(cancellationToken);

            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\" TEMPLATE template0 ENCODING 'UTF8'", server);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        var commands = new StrongBox<Counter?>();
        var builder = new NpgsqlDataSourceBuilder(serverConnectionString);
        builder.ConnectionStringBuilder.Database = name;
        builder.ConfigureTracing(tracing => tracing
            .ConfigureCommandFilter(_ => Count(commands))
            .ConfigureBatchFilter(_ => Count(commands)));

        return new PostgreSqlDatabase(builder.Build(), serverConnectionString, name, commands);
    }

    public override IWorkStore CreateStore(DbDataSource dataSource)
    {
        return new PostgreSqlWorkStore(dataSource);
    }

    public override IDisposable CountCommands(Counter commands)
    {
        Volatile.Write(ref _commands.Value, commands);

        // It samples nothing, so no activity is created.
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
        };
        ActivitySource.AddActivityListener(listener);

        return listener;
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

    private static bool Count(StrongBox<Counter?> commands)
    {
        Volatile.Read(ref commands.Value)?.Add();

        return false;
    }
}
