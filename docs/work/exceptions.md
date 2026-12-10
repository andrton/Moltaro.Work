# Exceptions to the rules

[AGENTS.md](../../AGENTS.md) owns the rules of the project. This document records every
place where the project departs from one of them: which rule, where, why, and until when.
It exists so that a departure is a decision somebody can find and question later, not
something a reader has to guess from the code.

## How an exception is recorded

- An exception is approved by the owner before it is used.
- It is entered under **Approved, not in force yet** when the owner approves it, moved to
  **In force** by the change that introduces the departure, and moved to **Ended** by the
  change that ends it.
- An entry is numbered `X1`, `X2`, … and keeps its number for good. It names the rule in
  the words of `AGENTS.md`, the exact place of the departure, the reason the rule cannot be
  followed there, and what keeps the departure small.
- A temporary exception names the sprint or the event that ends it.

An entry is a table:

| | |
| --- | --- |
| **Rule** | The rule, in the words of `AGENTS.md` |
| **Departure** | Where exactly the project departs from it |
| **Why** | Why the rule cannot be followed there |
| **Kept small by** | What bounds the departure |
| **Approved** | By whom and when |
| **Since** | The change or sprint that introduced it |
| **Until** | The sprint or event that ends it, or "Permanent" |

## In force

### X1. The connection strings of the CI service containers

| | |
| --- | --- |
| **Rule** | "No secrets, tokens, machine paths, connection strings, build output or run output in Git." |
| **Departure** | `.github/workflows/ci.yml` and `.github/workflows/publish.yml` name the connection strings of their own PostgreSQL, SQL Server and MySQL service containers |
| **Why** | The tests of each provider need their real database, and the passwords of these containers exist only inside the job; a repository secret would protect nothing |
| **Kept small by** | Only those two files, only their own service containers, with throwaway passwords; nothing else in the repository names a connection string |
| **Approved** | By the owner, 27 November 2026, as the answer to PQ5 of the Epic 1 plan |
| **Since** | Epic 1, S2 |
| **Until** | Permanent |

### X4. MySQL's limit of the ids of an enqueue

| | |
| --- | --- |
| **Rule** | "A timeout or a limit an application can observe … is an option with a default, validated when the queue or worker is created; it is never a constant in the code, unless a column of the schema fixes it" (principle 10) |
| **Departure** | `EnqueueKeyedSql` of `src/Moltaro.Work.MySql/MySqlWorkStore.cs` carries the item that an enqueue meets through `LAST_INSERT_ID()` as ten times its id plus its state, a bigint, so the code, and no column, fixes a limit of the id: every enqueue that meets its key fails with error 1690 above the id 922,337,203,685,477,580. The MySQL section of `docs/storage.md` states it |
| **Why** | MySQL has no `RETURNING`, and the store passes no value through user variables, which MySqlConnector refuses unless the application's connection string sets `AllowUserVariables` |
| **Kept small by** | Only an `AUTO_INCREMENT` set that high by hand reaches it; new keys and items without a key are still added |
| **Approved** | By the owner, 1 December 2026, with the limitations of S15, and confirmed as this exception the same day |
| **Since** | Epic 1, S15 |
| **Until** | Permanent |

### X5. The SQL Server provider's dependency on System.Security.Cryptography.Pkcs

| | |
| --- | --- |
| **Rule** | "A provider depends on the core and its database driver: Npgsql, Microsoft.Data.SqlClient or MySqlConnector." (principle 12) |
| **Departure** | `src/Moltaro.Work.SqlServer/Moltaro.Work.SqlServer.csproj` references `System.Security.Cryptography.Pkcs`, at 10.0.13 in `src/Directory.Packages.props` |
| **Why** | Microsoft.Data.SqlClient 6.1.1, which EF Core 10.0.0's provider requires, brings Pkcs 9.0.4 with two security advisories. The first 6.1.x that brings a fixed Pkcs is 6.1.8, above the 6.1.7 that EF Core 10.0.15 requires, so a floor of 6.1.8 would fail the restore of an application that pins its SqlClient. EF Core 10.0.15's provider makes the same reference |
| **Kept small by** | One package, in one provider, which only raises a dependency that the driver already brings |
| **Approved** | By the owner, 5 December 2026 |
| **Since** | Release 0.1.1 |
| **Until** | The provider's SqlClient floor is a version whose Pkcs has no advisory; the reference is then removed |

### X6. The limit of the requests of a batch enqueue

| | |
| --- | --- |
| **Rule** | "A timeout or a limit an application can observe … is an option with a default, validated when the queue or worker is created; it is never a constant in the code, unless a column of the schema fixes it" (principle 10) |
| **Departure** | `WorkTransaction.EnqueueAsync` of a list, in `src/Moltaro.Work/WorkTransaction.cs`, refuses more than 1,000 requests, the constant `MaxRequests`, which no column fixes |
| **Why** | One command's size, and the locks that one statement takes in the caller's transaction, a bound the claim shares |
| **Kept small by** | A caller splits a longer list into several calls in the same transaction |
| **Approved** | By the owner, 8 December 2026, with the contract of the batch enqueue |
| **Since** | Release 0.5.0 |
| **Until** | Permanent |

## Approved, not in force yet

None.

## Ended

### X3. Shared conformance cases skipped by provider until S15

| | |
| --- | --- |
| **Rule** | "A feature that is not implemented has its tests written and marked `[Fact(Skip = ...)]` with one shared reason." |
| **Departure** | The shared cases of `src/Moltaro.Work.TestSupport/Conformance` that S5 to S12 un-skip begin with `Assert.SkipUnless(StoreImplemented, SkipReason.NotImplemented)` of `ConformanceDatabase`, so that a provider whose store is not implemented yet skips them at run time |
| **Why** | One case, written once and run by all three providers, is implemented on PostgreSQL before SQL Server and MySQL; a `[Fact(Skip = ...)]` would hold it on all three |
| **Kept small by** | One property and the one shared reason, only in the shared cases; a case that runs on all three does not call it |
| **Approved** | Proposed by the coordinator on 29 November 2026, after round 1 of the review of the contract of Stage 2; approved by the owner with that contract the same day |
| **Since** | Epic 1, S5 |
| **Until** | Epic 1, S15, which removed the property and its calls once the MySQL store was implemented |

### X2. A suppressed warning on the events of `WorkWorker` until S7

| | |
| --- | --- |
| **Rule** | "C# on .NET 10, nullable enabled, warnings are errors." |
| **Departure** | `#pragma warning disable CS0067` and its `restore` around the events `Failed` and `AttemptEnded` in `src/Moltaro.Work/WorkWorker.cs` |
| **Why** | The events are part of the contract, `Failed` of S1 and `AttemptEnded` of S4B, but nothing raises them before S7 implements `RunAsync`. Until then the compiler reports CS0067, "the event is never used", and the build fails |
| **Kept small by** | One warning, on the two events, with a comment that names S7 |
| **Approved** | By the owner, 27 November 2026; for `AttemptEnded` with the API review, 29 November 2026 |
| **Since** | Epic 1, S1; for `AttemptEnded`, S4B |
| **Until** | Epic 1, S7, which raised both events and removed the pragma |
