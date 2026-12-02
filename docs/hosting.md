# Background ingestion (RagDotNet.Hosting)

`RagDotNet.Hosting` ingests documents in the background. An app enqueues a document, gets a job id back straight away, and checks the job's status later. Ingesting a large PDF can take a while, because every chunk is embedded; with the queue, the request that uploaded the file does not wait for that.

## Setup

```csharp
builder.Services.AddRag(o => { /* ... */ })
    .AddIngestionQueue(o => o.Concurrency = 4);
```

`AddIngestionQueue` registers `IIngestionQueue` and a hosted worker that starts and stops with the host. The app needs a host, such as ASP.NET Core or the .NET Generic Host.

## Enqueue and check status

`IIngestionQueue` is scoped, like `IRagPipeline`, because it reads the caller's access scope. Inject it into a request handler:

```csharp
public sealed class UploadHandler(IIngestionQueue queue)
{
    public ValueTask<string> UploadAsync(Stream upload, string fileName, string? contentType, CancellationToken ct) =>
        queue.EnqueueAsync(new DocumentSource(fileName, upload, fileName, contentType), ct);

    public ValueTask<IngestionJobStatus?> StatusAsync(string jobId, CancellationToken ct) => queue.GetStatusAsync(jobId, ct);
}
```

The default queue copies a stream to a temporary file before `EnqueueAsync` returns, so the caller can close the upload straight away. A source made with `DocumentSource.FromFile` is not copied: the job reads the file when it runs, so the file must still be there.

A background service has no request scope, so it creates one first:

```csharp
await using var scope = services.CreateAsyncScope();
var queue = scope.ServiceProvider.GetRequiredService<IIngestionQueue>();
var jobId = await queue.EnqueueAsync(DocumentSource.FromFile("/data/handbook.pdf"));
```

`CancelAsync(jobId)` cancels a job: a queued job never runs, and a running one is stopped and not retried. It returns false for a job that has finished or is unknown.

### Statuses

`GetStatusAsync` returns an `IngestionJobStatus`, or null for an unknown job or one whose finished status has expired.

| State | Meaning |
|---|---|
| `Queued` | Waiting to run, or waiting to retry after a transient error (`Attempts` and `Error` show the last attempt) |
| `Running` | An attempt is running |
| `Succeeded` | Ingested; `Result` holds the `IngestResult` |
| `Failed` | A permanent error, or a transient one on the last attempt; `Error` is `"{ExceptionType}: {Message}"` |
| `Cancelled` | Cancelled with `CancelAsync`, or stopped by shutdown |

### Retries

A job gets up to `MaxAttempts` attempts (default 3) when its errors are transient. It waits `RetryDelay` before the first retry (default 1 second), and twice as long before each later one, up to one day.

These errors are permanent, so the job fails after one attempt: `UnsupportedDocumentException`, `DocumentReadException`, `EmbeddingModelMismatchException`, `RagAccessDeniedException`, `ArgumentException`, `InvalidOperationException` (such as a store's settings being rejected), `FileNotFoundException`, `DirectoryNotFoundException` and `UnauthorizedAccessException`. Everything else is retried, so a provider's rate limit, a timeout or a store that is briefly down are retried without RagDotNet knowing each provider's exception types. Set `IsTransient` to decide yourself; if it throws, the job fails with its original error.

### The same document enqueued twice

A job captures the document's content, title, metadata and scope when it is enqueued; changing them afterwards does not change what runs. Two jobs for the same document (the same id, in the same partition) never interleave, and the store ends with one document. A job that has to retry does not overwrite a newer upload: if a job for the same document, enqueued later, has already succeeded, the older job ends `Cancelled` with an `Error` naming the newer one. Two first attempts that start at the same moment (with `Concurrency` above 1) are not ordered, so the earlier upload can still finish last; set `Concurrency = 1` when strict per-document order matters.

## Pause and resume

`PauseAsync` stops new attempts from starting and returns once no attempt is running, so when it returns nothing is being ingested. Queued jobs are kept, and enqueuing still works until the queue is full. Use it around work that must not overlap ingestion, such as a reindex:

```csharp
await queue.PauseAsync();      // returns once nothing is being ingested
try
{
    await admin.ReindexAsync();
}
finally
{
    await queue.ResumeAsync();
}
```

## Options

| Option | Default | Meaning |
|---|---|---|
| `Capacity` | 1000 | Jobs the queue holds; when it is full, `EnqueueAsync` waits for room (and honours its cancellation token) |
| `Concurrency` | 2 | Jobs that run at once |
| `MaxAttempts` | 3 | Attempts per job when its errors are transient |
| `RetryDelay` | 1 second | Wait before the first retry; it doubles before each later one |
| `StatusRetention` | 1 hour | How long a finished job's status is kept |
| `TempDirectory` | `Path.GetTempPath()` | Where stream copies go; each queue uses its own `ragdotnet-queue-*` subdirectory |
| `IsTransient` | see [Retries](#retries) | Decides which errors are retried |
| `LeaseDuration` | 5 minutes | Durable queue only: how long a claimed job is reserved for its instance (see [Durable jobs](#durable-jobs)) |
| `PollInterval` | 1 second | Durable queue only: how often idle workers look for jobs enqueued by other instances |
| `InstanceId` | machine name, process id and a random suffix | Durable queue only: this instance's name in the store and in logs |

`Capacity`, `Concurrency` and `MaxAttempts` must be at least 1, `RetryDelay` must not be negative, `StatusRetention` and `PollInterval` must be positive, and `LeaseDuration` must be at least 10 seconds and at least 3 × `PollInterval`; other values fail at startup.

## What the default queue does not do

**The default queue keeps jobs in memory. Jobs that have not finished when the app stops are lost, and so are all statuses.** On shutdown the worker cancels running attempts and deletes its temporary files. Enqueue a lost document again after a restart; re-ingesting a document that did finish is cheap, because unchanged documents are skipped. For jobs that survive restarts, use a durable job store (below).

Temporary files: each stream job's copy is deleted when the job finishes, whatever its state, and the queue's directory is deleted on shutdown. A crash can leave a `ragdotnet-queue-*` directory behind; it is safe to delete.

## Access scopes

The queue captures the caller's access scope when the job is enqueued, and the job runs under that scope, never under whatever scope is current when it runs. A scope that fails validation (such as the wrong partition keys) or lacks `RagPermissions.Write` is refused at enqueue, and nothing is queued. With no `IAccessScope` registered, or one that returns null, the job has full access.

`IRagAdmin.ForScope(null)` gives the same full-access pipeline, for code that must ingest outside any user's scope.

## Durable jobs

A durable job store keeps jobs in a database, so they survive restarts and crashes, and several app instances can share them. Add a store package and one call; `IIngestionQueue`, statuses and options stay the same:

```csharp
builder.Services.AddRag(o => { /* ... */ })
    .AddIngestionQueue(o => o.Concurrency = 4)
    .UseSqliteIngestionJobStore("Data Source=jobs.db");   // RagDotNet.Hosting.Sqlite
    // or, for app instances on several machines:
    // .UsePostgreSqlIngestionJobStore("Host=db;Database=app;Username=app;Password=...");   // RagDotNet.Hosting.PostgreSql
    // .UseSqlServerIngestionJobStore("Server=db;Database=app;User Id=app;Password=...");   // RagDotNet.Hosting.SqlServer
```

`RagDotNet.Hosting.Sqlite` is for one machine: several processes may share the database file on a local disk, but not on a network file system. It needs a file: an in-memory or temporary database (`:memory:`, `Mode=Memory`, an empty data source) is refused when the store is registered, since it would lose every job when the app stops. `RagDotNet.Hosting.PostgreSql` is for several machines: every instance points at the same database. It creates its tables in the `public` schema, or in the schema you pass (`UsePostgreSqlIngestionJobStore(connectionString, "jobs")`), creating the schema if it is missing; an app without `CREATE` on the database can use a schema made for it. PostgreSQL text cannot hold the NUL character, so a document id, file name, title, content type or path containing one is refused at enqueue with an `ArgumentException`. `RagDotNet.Hosting.SqlServer` is the same on SQL Server 2019 or later and Azure SQL Database, in the `dbo` schema by default; a user who may not create schemas needs `CREATE TABLE` and a schema made for it. Job ids are compared exactly there too, whatever the database's collation. For another database, implement `IIngestionJobStore` and register it with `UseIngestionJobStore(sp => new MyStore(...))`; the queue keeps every rule, and the store only stores rows and makes each operation atomic (its XML docs give the contract). Registering your own `IIngestionJobQueue` as well makes the host fail to start.

What changes from the default queue:

- **Shutdown requeues.** Stopping the app puts running jobs back in the queue, and the interrupted attempt does not count. The next instance to start runs them.
- **Crashes are recovered.** A worker holds a lease on the job it runs and renews it every third of `LeaseDuration`. If its instance dies, the lease lapses and another instance (or the same one after a restart) runs the job again; that attempt counts, so a document that crashes the process every time fails after `MaxAttempts`.
- **One document runs on one instance at a time.** Two jobs for the same document (the same id, in the same partition) never run at once anywhere, and an older job never overwrites a newer one that has already succeeded.
- **Cancel and pause work across instances.** `PauseAsync` on any instance pauses all of them, and returns once nothing is running anywhere. Cancelling a job that another instance runs stops it at that instance's next lease renewal, at most a third of `LeaseDuration` later; `CancelAsync` returns true at once.
- **Statuses are shared.** Any instance can read any job's status.
- **Content sits in the store until the job finishes.** A stream source is stored in the database at enqueue and cleared when the job finishes. A `DocumentSource.FromFile` job stores only the path, so every instance must be able to read it.
- **Clocks must agree.** Leases use each instance's clock, so keep clock skew between instances well below a third of `LeaseDuration` (the default 5 minutes tolerates over a minute).
- **`Capacity` is approximate across instances.** Instances that enqueue at the same moment can overshoot it by one job each.
- **Metadata types.** A job's metadata values must be `string`, `int`, `long`, `bool`, `DateTimeOffset`, `string[]` or null, the types RagDotNet stores; anything else is refused at enqueue with an `ArgumentException`.

A stored scope that cannot be read back fails its job with `InvalidScope: ...`; it never runs with full access.

The job tables record a schema version. An instance that finds a newer version than it knows, written by a newer RagDotNet sharing the database, refuses to start with `RagFormatException` instead of writing rows it does not understand, so update every instance before the database is upgraded. Tables created by 1.0.0-preview.8 are upgraded in place when an instance starts; their jobs keep running.

## Writing a durable queue

The simplest route to another database is `IIngestionJobStore` (above). To replace the queue itself, implement `IIngestionJobQueue` and register it before `AddIngestionQueue`, which then uses yours instead of the default. If your queue is an `IHostedService`, `AddIngestionQueue` starts and stops it with the host; don't also register it as a hosted service.

A durable queue keeps the same contract as the default:

- **Store the job at enqueue.** Copy the source's content (the caller may dispose its stream as soon as `EnqueueAsync` returns), with its `DocumentId`, `FileName`, `ContentType`, `Title` and `Metadata`, and store the scope with `RagJson.Options`.
- **Run each attempt with `IngestionJobRunner.RunAsync`**, which ingests under the job's scope. Rebuild the `DocumentSource` from the stored content for every attempt.
- **Retry only when `IngestionJobRunner.IsTransient(e)` is true**, so the app's `IsTransient` option applies to your queue too.

```csharp
public sealed class MyDurableQueue(IngestionJobRunner runner, MyJobStore store) : BackgroundService, IIngestionJobQueue
{
    public async ValueTask EnqueueAsync(IngestionJob job, CancellationToken ct = default)
    {
        var scope = job.Scope is null ? null : JsonSerializer.Serialize(job.Scope, RagJson.Options);
        await store.SaveAsync(job.JobId, job.Source, scope, ct); // copies the content
    }

    // In ExecuteAsync, for each stored job:
    //   var scope = json is null ? null : JsonSerializer.Deserialize<AccessScope>(json, RagJson.Options);
    //   await runner.RunAsync(new IngestionJob(id, source, scope), ct);
    //   on an error, retry only if runner.IsTransient(e)
    // ...plus GetStatusAsync, CancelAsync, PauseAsync and ResumeAsync.
}

services.AddSingleton<IIngestionJobQueue, MyDurableQueue>();
services.AddRag(o => { /* ... */ }).AddIngestionQueue();
```

### JSON format

`RagJson.Options` reads and writes `AccessScope` and `RagFilter`:

```json
{
  "partition": { "tenant": "acme" },
  "filter": {
    "op": "and",
    "filters": [
      { "op": "eq", "field": "department", "value": { "string": "legal" } },
      { "op": "in", "field": "year", "values": [ { "int": 2025 }, { "int": 2026 } ] },
      { "op": "contains", "field": "tags", "value": "contract" },
      { "op": "containsAny", "field": "tags", "values": [ "nda", "msa" ] }
    ]
  },
  "permissions": "Read, Write"
}
```

- Filters: `eq` and `in` (with `value` or `values`), `contains` and `containsAny` (plain strings), and `and` and `or` (with `filters`).
- Values in `eq` and `in` name their type, so they read back as the same type: `{"string":"x"}`, `{"int":5}`, `{"long":5}`, `{"bool":true}` or `{"date":"2026-01-02T03:04:05.0000000+00:00"}` (the round-trip `"O"` format, keeping the offset). Writing a value of any other type throws `JsonException`.
- `partition` and `permissions` are required, so a damaged record is refused rather than read as full access; `filter` may be null or missing. `permissions` is a `RagPermissions` name or comma-separated list, as `ToString()` writes it.
