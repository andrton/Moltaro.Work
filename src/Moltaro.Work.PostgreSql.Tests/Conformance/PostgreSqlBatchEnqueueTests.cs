using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.PostgreSql.Tests.Conformance;

// The conformance cases of the area BatchEnqueue, on PostgreSQL.
public sealed class PostgreSqlBatchEnqueueTests : BatchEnqueueConformance
{
    public PostgreSqlBatchEnqueueTests(PostgreSqlDatabase database)
        : base(database)
    {
    }
}
