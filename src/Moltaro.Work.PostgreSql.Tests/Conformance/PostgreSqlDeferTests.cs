using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.PostgreSql.Tests.Conformance;

// The conformance cases of the area Defer, on PostgreSQL.
public sealed class PostgreSqlDeferTests : DeferConformance
{
    public PostgreSqlDeferTests(PostgreSqlDatabase database)
        : base(database)
    {
    }
}
