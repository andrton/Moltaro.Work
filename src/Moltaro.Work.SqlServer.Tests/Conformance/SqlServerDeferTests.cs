using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area Defer, on SQL Server.
public sealed class SqlServerDeferTests : DeferConformance
{
    public SqlServerDeferTests(SqlServerDatabase database)
        : base(database)
    {
    }
}
