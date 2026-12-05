using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area DeadReports, on SQL Server.
public sealed class SqlServerDeadReportsTests : DeadReportsConformance
{
    public SqlServerDeadReportsTests(SqlServerDatabase database)
        : base(database)
    {
    }
}
