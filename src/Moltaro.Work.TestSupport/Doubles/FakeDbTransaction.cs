using System.Data;
using System.Data.Common;

namespace Moltaro.Work.TestSupport.Doubles;

// A caller's transaction that touches no database: the transaction of the tests of the core and of the hosting
// package, and the transaction of another database that every provider's store refuses. It loses its connection when
// it ends, by a commit or a rollback, as the transactions of Microsoft.Data.SqlClient and MySqlConnector do; the core's
// check of an enqueue reads that. Not every driver does so: Npgsql keeps the connection, and may recycle the
// transaction object for a transaction of another connection, as Recycle does.
public sealed class FakeDbTransaction : DbTransaction
{
    private DbConnection? _connection;

    public FakeDbTransaction(DbConnection connection)
    {
        _connection = connection;
    }

    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => _connection;

    public override void Commit()
    {
        _connection = null;
    }

    public override void Rollback()
    {
        _connection = null;
    }

    // The object now stands for a transaction of another connection.
    public void Recycle(DbConnection connection)
    {
        _connection = connection;
    }
}
