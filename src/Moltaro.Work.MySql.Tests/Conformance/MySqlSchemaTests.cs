using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.MySql.Tests.Conformance;

// The conformance cases of the area Schema, on MySQL.
public sealed class MySqlSchemaTests : SchemaConformance
{
    public MySqlSchemaTests(MySqlDatabase database)
        : base(database)
    {
    }
}
