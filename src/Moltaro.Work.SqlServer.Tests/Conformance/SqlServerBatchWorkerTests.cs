using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area BatchWorker, on SQL Server.
public sealed class SqlServerBatchWorkerTests : BatchWorkerConformance
{
    public SqlServerBatchWorkerTests(SqlServerDatabase database)
        : base(database)
    {
    }
}
