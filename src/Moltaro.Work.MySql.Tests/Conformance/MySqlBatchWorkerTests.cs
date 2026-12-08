using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area BatchWorker, on MySQL.
public sealed class MySqlBatchWorkerTests : BatchWorkerConformance, IClassFixture<MySqlDatabase>
{
    public MySqlBatchWorkerTests(MySqlDatabase database)
        : base(database)
    {
    }
}
