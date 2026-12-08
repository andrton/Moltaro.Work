using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area BatchEnqueue, on SQL Server.
public sealed class SqlServerBatchEnqueueTests : BatchEnqueueConformance
{
    public SqlServerBatchEnqueueTests(SqlServerDatabase database)
        : base(database)
    {
    }
}
