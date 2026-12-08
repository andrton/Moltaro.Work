using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area BatchOutcomes, on SQL Server.
public sealed class SqlServerBatchOutcomesTests : BatchOutcomesConformance
{
    public SqlServerBatchOutcomesTests(SqlServerDatabase database)
        : base(database)
    {
    }
}
