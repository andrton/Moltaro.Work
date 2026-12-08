using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.PostgreSql.Tests.Conformance;

// The conformance cases of the area BatchWorker, on PostgreSQL.
public sealed class PostgreSqlBatchWorkerTests : BatchWorkerConformance
{
    public PostgreSqlBatchWorkerTests(PostgreSqlDatabase database)
        : base(database)
    {
    }
}
