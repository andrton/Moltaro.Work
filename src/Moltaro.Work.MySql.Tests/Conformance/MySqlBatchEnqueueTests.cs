using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area BatchEnqueue, on MySQL.
public sealed class MySqlBatchEnqueueTests : BatchEnqueueConformance, IClassFixture<MySqlDatabase>
{
    public MySqlBatchEnqueueTests(MySqlDatabase database)
        : base(database)
    {
    }
}
