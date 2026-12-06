using System.Data.Common;

namespace Moltaro.Work.Measurements.Counting;

// A data source over the provider's that counts each connection opened through it and hands out the provider's own
// connections, so that a store over it sees its driver's type. The stores and the measurement's handler open every
// connection with OpenConnectionAsync; a connection created and then opened by its caller would not be counted. It owns
// nothing: its dispose leaves the provider's data source open.
internal sealed class CountingDataSource : DbDataSource
{
    private readonly DbDataSource _dataSource;

    private readonly Counter _connections;

    public CountingDataSource(DbDataSource dataSource, Counter connections)
    {
        _dataSource = dataSource;
        _connections = connections;
    }

    public override string ConnectionString => _dataSource.ConnectionString;

    protected override DbConnection CreateDbConnection()
    {
        return _dataSource.CreateConnection();
    }

    protected override DbConnection OpenDbConnection()
    {
        DbConnection connection = _dataSource.OpenConnection();
        _connections.Add();

        return connection;
    }

    protected override async ValueTask<DbConnection> OpenDbConnectionAsync(CancellationToken cancellationToken)
    {
        DbConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        _connections.Add();

        return connection;
    }
}
