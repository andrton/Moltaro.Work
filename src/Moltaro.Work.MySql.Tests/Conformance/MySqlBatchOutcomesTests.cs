using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area BatchOutcomes, on MySQL.
public sealed class MySqlBatchOutcomesTests : BatchOutcomesConformance, IClassFixture<MySqlDatabase>
{
    public MySqlBatchOutcomesTests(MySqlDatabase database)
        : base(database)
    {
    }
}
