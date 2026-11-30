# RagDotNet.Hosting.SqlServer

A SQL Server job store for [RagDotNet.Hosting](https://www.nuget.org/packages/RagDotNet.Hosting): background ingestion jobs that survive restarts and crashes, shared by app instances on several machines. SQL Server 2019 or later, or Azure SQL Database.

```csharp
services.AddRag(o => { /* ... */ })
    .AddIngestionQueue(o => o.Concurrency = 4)
    .UseSqlServerIngestionJobStore("Server=db;Database=app;User Id=app;Password=...;Encrypt=True");
```

- Jobs are stored in the database at enqueue, so stopping or crashing an instance loses nothing: on shutdown running jobs go back in the queue, and a crashed instance's jobs run again on another instance once their lease lapses.
- Every instance points at the same database. Each job runs on one instance at a time, and so does each document; pause and cancel work from any instance.
- `IIngestionQueue`, statuses, retries and options are the same as the in-memory queue's.
- The tables (`ragdotnet_ingestion_jobs` and `ragdotnet_ingestion_queue`) are created on first use, in the `dbo` schema or the one you pass as the second argument (created if missing). A user who may not create schemas can use a schema made for it, with `CREATE TABLE` permission.
- Job ids are compared exactly (case-sensitively), whatever the database's collation.
- Instances' clocks must agree to well within a third of `LeaseDuration` (the default 5 minutes tolerates over a minute).

See [durable jobs](https://github.com/hurshah7862/RagDotNet/blob/main/docs/hosting.md#durable-jobs) for what changes from the in-memory queue.
