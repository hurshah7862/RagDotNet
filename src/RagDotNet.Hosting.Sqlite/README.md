# RagDotNet.Hosting.Sqlite

A SQLite job store for [RagDotNet.Hosting](https://www.nuget.org/packages/RagDotNet.Hosting): background ingestion jobs that survive restarts and crashes.

```csharp
services.AddRag(o => { /* ... */ })
    .AddIngestionQueue(o => o.Concurrency = 4)
    .UseSqliteIngestionJobStore("Data Source=jobs.db");
```

- Jobs are stored in the database at enqueue, so stopping or crashing the app loses nothing: on shutdown running jobs go back in the queue, and a crashed instance's jobs run again once their lease lapses.
- Several processes on one machine can share the database file (on a local disk, not a network file system). Each job runs on one process at a time, and so does each document; pause and cancel work from any process.
- `IIngestionQueue`, statuses, retries and options are the same as the in-memory queue's.
- The tables (`ragdotnet_ingestion_jobs` and `ragdotnet_ingestion_queue`) are created on first use, and the database is switched to write-ahead logging.

See [durable jobs](https://github.com/hurshah7862/RagDotNet/blob/main/docs/hosting.md#durable-jobs) for what changes from the in-memory queue.
