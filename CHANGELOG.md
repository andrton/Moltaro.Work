<!-- One line per paragraph and per list item: a section opens the notes of its GitHub Release, which show every line break. -->
# Changelog

What changed for a user in each version of Moltaro.Work, newest first.

## 0.1.1

The packages work beside the drivers of a .NET 10 application on EF Core 10. Version 0.1.0 of `Moltaro.Work.PostgreSql` required Npgsql 11, which raises the Microsoft.Extensions abstractions to 11.0. Each dependency is a lower bound, so later versions keep working. The lowest supported versions:

- Npgsql 10.0.0;
- Microsoft.Data.SqlClient 6.1.1;
- MySqlConnector 2.6.1;
- the Microsoft.Extensions abstractions 10.0.0; in a generic host, Moltaro.Signals.Hosting 0.1.0 needs Microsoft.Extensions.Hosting.Abstractions 10.0.15.

`Moltaro.Work.SqlServer` also requires System.Security.Cryptography.Pkcs 10.0.13, above the security advisories of the version that Microsoft.Data.SqlClient 6.1 brings.

No change of the public API or of the schema.

## 0.1.0

The first release.
