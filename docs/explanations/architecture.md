# How the library is built

An explanation for a developer who uses the library, not a specification. A version of this page
with its figure is [architecture.html](https://andrton.github.io/Moltaro.Work/explanations/architecture.html).

Where to find the rest:
- **The rules:** [concept §2, "What it is"](../concept.md#2-what-it-is),
  [§4, "Providers"](../concept.md#4-providers) and [§5, "Hosting"](../concept.md#5-hosting), and
  principle 12 of [`AGENTS.md`](../../AGENTS.md#architectural-principles).
- **How the library works at run time:** the other explanations.
  - [How an item is claimed, leased and fenced](claim-lease-fence.md)
  - [How a worker wakes without polling](waking.md)
  - [How a handler's writes commit with its item](handler-transaction.md)
  - [How a worker runs a batch](batches.md)
  - [The three shapes](shapes.md)

## The idea

> A database-neutral core holds the rules. A provider package per database holds its SQL and
> its schema. A thin hosting package registers queues and workers in a .NET generic host.
> Dependencies point one way: towards the core, and from it only to .NET and Moltaro.Signals.

A test in each test project checks that its library references only the assemblies it may depend
on.

There is nothing else to run: the items live in the application's own database, and the
workers run in the application's own processes.

## At a glance

The figure, drawn in
[architecture.html](https://andrton.github.io/Moltaro.Work/explanations/architecture.html),
shows the five packages as boxes. An arrow points from a package to each package it depends on:
- **The core,** in the middle, depends on .NET and on Moltaro.Signals.
- **Each provider** depends on the core and on the driver of its database. The SQL Server
  provider also depends on System.Security.Cryptography.Pkcs, which the figure leaves out and
  the table below names.
- **The hosting package** depends on the core and on the hosting abstractions of .NET.
- **The application,** at the top, depends on the core, on one provider and, in a generic host,
  on the hosting package.

Nothing of the library depends on the application.

## The packages

| Package | Holds | Depends on |
| --- | --- | --- |
| `Moltaro.Work` | The core: the public contract, the worker and the pure decisions | .NET and Moltaro.Signals |
| `Moltaro.Work.PostgreSql` | The PostgreSQL store, its SQL and its schema scripts | The core and Npgsql |
| `Moltaro.Work.SqlServer` | The SQL Server store, its SQL and its schema scripts | The core, Microsoft.Data.SqlClient and System.Security.Cryptography.Pkcs |
| `Moltaro.Work.MySql` | The MySQL store, its SQL and its schema scripts | The core and MySqlConnector |
| `Moltaro.Work.Hosting` | Registration in a .NET generic host and its container | The core and Microsoft.Extensions.Hosting.Abstractions |

## Inside the core

- **The public contract:**
  - the queue declaration, `WorkQueue`;
  - the client, `WorkClient`, and the transaction it joins, `WorkTransaction`, for enqueues, one
    or a batch, and the wake;
  - the handlers, `IWorkHandler` for one item per call and `IWorkBatchHandler` for a batch of
    items, and their result;
  - the options and the results;
  - the provider contract, `IWorkStore`.
- **The worker.** `WorkWorker`:
  - claims, runs handlers on its lanes, keeps their leases and writes their outcomes;
  - takes the reports of dead items and runs them on its lanes too;
  - deletes expired items;
  - waits for its queue's signal.

  In a queue whose `HandleInTransaction` is on, it begins a transaction for each attempt and hands
  it to the handler. It writes the outcome in that transaction before it commits it.

  Over a batch handler, one claim takes items for all its free lanes, and each lane runs one call
  with a batch of them. The outcomes of a batch are one command of the store, each fenced on its
  own, as [How a worker runs a batch](batches.md) shows.

  The worker sends every statement through `IWorkStore` and knows no SQL.
- **The decisions,** in the folder `Policy`:
  - what becomes of an attempt, also of each item of a batch;
  - when a lease ends;
  - how long the worker waits.

  They take the time as input, depend on nothing else of the library, and are tested without a
  database. The worker asks them, and they never ask the worker.

## The boundary between the core and a provider

`IWorkStore` is the provider contract. What the core asks of a provider:
- enqueue, one item or a batch in one command (`EnqueueManyAsync`);
- claim;
- heartbeat;
- the begin of a handler's transaction;
- the fenced writes, in that transaction or in one of the store's own;
- the outcomes of a batch in one command;
- requeue;
- the look;
- the delete of expired items;
- the take and the completion of the reports of dead items;
- applying and checking the schema.

Its tables are:
- the items;
- the rows of the held scopes;
- the pending reports of dead items, which the give-up of an item that becomes dead writes;
- the schema's version.

[Storage](../storage.md#the-provider-contract) says what each operation does to an item and to a
report.

A provider implements `IWorkStore` once for its database, with that database's best SQL. The same
conformance suite runs against each provider on its real database. What one provider cannot
keep is not a behavior of the library.

## What an application can rely on

- **One core, three databases.** An application changes database by changing the provider
  package and its store. Its queues, handlers and workers stay as they are, except the SQL that
  a handler writes itself, which changes with the database.
- **No dependency on the application.** No package of the library references an application,
  a framework of its own, an ORM or a broker.
- **A thin host.** Without `Moltaro.Work.Hosting`, an application creates its client and its
  workers itself, as sample 03 shows. The hosting package only registers them.
