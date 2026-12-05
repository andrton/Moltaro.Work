using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area DeadReports, on MySQL.
public sealed class MySqlDeadReportsTests : DeadReportsConformance, IClassFixture<MySqlDatabase>
{
    public MySqlDeadReportsTests(MySqlDatabase database)
        : base(database)
    {
    }
}
