using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;

namespace Moltaro.Work.SqlServer.Tests.Conformance;

// The conformance cases of the area Schema, on SQL Server.
public sealed class SqlServerSchemaTests : SchemaConformance
{
    public SqlServerSchemaTests(SqlServerDatabase database)
        : base(database)
    {
    }
}
