using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area Defer, on MySQL.
public sealed class MySqlDeferTests : DeferConformance, IClassFixture<MySqlDatabase>
{
    public MySqlDeferTests(MySqlDatabase database)
        : base(database)
    {
    }
}
