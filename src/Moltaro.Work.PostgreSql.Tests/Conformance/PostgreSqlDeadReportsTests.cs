using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.PostgreSql.Tests.Conformance;

// The conformance cases of the area DeadReports, on PostgreSQL.
public sealed class PostgreSqlDeadReportsTests : DeadReportsConformance
{
    public PostgreSqlDeadReportsTests(PostgreSqlDatabase database)
        : base(database)
    {
    }
}
