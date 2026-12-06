using System.Data.Common;
using System.Diagnostics;
using Moltaro.Work.Measurements.Counting;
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

    // MySqlConnector sends the begin of a transaction as a request of its own, as it sends the commit.
    public override bool SendsBeginAlone => true;

    // MySqlConnector resets each connection it takes from the pool, as ConnectionReset, on by default, says, with a
    // COM_RESET_CONNECTION of its own before it hands the connection out. The server's count of those requests grows by
    // one per connection the measurement opened.
    public override bool ResetsWhenOpened => true;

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

    public override IWorkStore CreateStore(DbDataSource dataSource)
    {
        return new MySqlWorkStore(dataSource);
    }

    // MySqlConnector traces each command as an activity "Execute", and the COMMIT of a transaction as "Commit"; its BEGIN
    // it does not trace. The listener counts each "Execute" when it is asked whether to sample it, and samples nothing,
    // so no activity is created.
    public override IDisposable CountCommands(Counter commands)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "MySqlConnector",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                if (options.Name == "Execute")
                {
                    commands.Add();
                }

                return ActivitySamplingResult.None;
            },
        };
        ActivitySource.AddActivityListener(listener);

        return listener;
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
