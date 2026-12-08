using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.PostgreSql.Tests.Conformance;

// The conformance cases of the area BatchOutcomes, on PostgreSQL.
public sealed class PostgreSqlBatchOutcomesTests : BatchOutcomesConformance
{
    public PostgreSqlBatchOutcomesTests(PostgreSqlDatabase database)
        : base(database)
    {
    }
}
