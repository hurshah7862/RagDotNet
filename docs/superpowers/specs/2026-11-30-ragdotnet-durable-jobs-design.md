# RagDotNet — Durable ingestion jobs

**Status:** owner asked for durable jobs and left the design to the builder ("use your judgment"), 2026-11-30. Every decision below is the builder's call unless marked otherwise.

## 1. Intent

`RagDotNet.Hosting`'s default queue keeps jobs in memory: a restart loses every unfinished job and every status, and the v1 design (5.12) left durable queues to apps through `IIngestionJobQueue`. Writing one correctly is hard: retries, cancel, pause, the "newer upload wins" rule and per-document ordering all have to hold across restarts and, for most real deployments, across several app instances sharing one database. This stage ships that once, so an app gets restart-safe ingestion by adding a package and a connection string.

### Goals

1. Jobs survive restarts and crashes. A job enqueued is run to a final state (or expires by retention after it), never silently lost.
2. Several app instances can share one job store safely: each job runs on one instance at a time, a crashed instance's jobs are picked up by another, and cancel and pause work from any instance.
3. The same contract as the default queue (`IIngestionJobQueue` docs, [hosting](../../hosting.md)): captured content and scope, retries with the same backoff and `IsTransient`, cancel, pause and resume, status retention, the same states.
4. Stores for the databases RagDotNet already supports for vectors, so an app reuses a database it runs: SQLite (single machine), PostgreSQL and SQL Server (shared).
5. Apps and third parties can write a store for another database against a small, documented contract, with a test suite they can run.

### Non-goals

- Scheduling, priorities, recurring jobs, dead-letter queues or a dashboard. Failed jobs keep their status for `StatusRetention`, as now.
- Exactly-once ingestion. A crash mid-attempt runs the attempt again; this is safe because ingest is idempotent (unchanged documents are skipped, a changed one converges).
- Moving the content of `DocumentSource.FromFile` jobs. As with the default queue, the file is read when the job runs, so every instance that can run the job must be able to read the path.
- Changing the default. `AddIngestionQueue()` alone stays in memory.

### Anti-goals

- A job that runs on two instances at once, or two jobs for the same document running at once anywhere.
- An older upload overwriting a newer one that has already succeeded.
- A job lost because its instance crashed or was stopped.
- Core, or `RagDotNet.Hosting`, gaining a database dependency.
- A scope widened when stored: a damaged scope record fails the job; it never runs with full access.

## 2. Packages

| Package | Contents | Dependency |
|---|---|---|
| `RagDotNet.Hosting` | The durable queue engine (internal), the public store contract `IIngestionJobStore`, `UseIngestionJobStore(...)`, and the store test suite's contract documented | none new |
| `RagDotNet.Hosting.Sqlite` | `IIngestionJobStore` on SQLite; `UseSqliteIngestionJobStore(connectionString)` | Microsoft.Data.Sqlite |
| `RagDotNet.Hosting.PostgreSql` | The same on PostgreSQL | Npgsql |
| `RagDotNet.Hosting.SqlServer` | The same on SQL Server 2019 or later | Microsoft.Data.SqlClient |

The names were free on nuget.org on 2026-11-30. The engine is in `RagDotNet.Hosting` so retries, leases, cancel, pause and supersede are written and tested once; a store only stores rows and claims them atomically.

Build order, one pull request each: (1) engine, contract, shared store test suite, SQLite store; (2) PostgreSQL; (3) SQL Server.

## 3. How it works

### 3.1 Registration

```csharp
builder.Services.AddRag(o => { /* ... */ })
    .AddIngestionQueue(o => o.Concurrency = 4)
    .UseSqliteIngestionJobStore("Data Source=jobs.db");
```

`UseIngestionJobStore(Func<IServiceProvider, IIngestionJobStore>)` (and each package's wrapper) registers the store and replaces the in-memory `IIngestionJobQueue` with the durable engine. It works before or after `AddIngestionQueue`. Registering it together with an app's own `IIngestionJobQueue`, in any order, throws `InvalidOperationException` when the host starts, naming both types, rather than one silently winning. `IIngestionQueue`, statuses and options are unchanged, so app code that enqueues and reads status does not change.

New options on `IngestionQueueOptions`, used only by the durable queue:

| Option | Default | Meaning |
|---|---|---|
| `LeaseDuration` | 5 minutes | How long a claimed job is reserved for its instance; renewed every third of it while the attempt runs. After it lapses without renewal, the job is claimable again. |
| `PollInterval` | 1 second | How often an idle worker checks the store for jobs, and how often a waiting `PauseAsync` or a full-queue `EnqueueAsync` rechecks. A job enqueued on the same instance wakes a worker at once. |
| `InstanceId` | machine name + process id + a random suffix | Names the lease owner, in statuses' logs and in the store. |

`LeaseDuration` must be at least 3 × `PollInterval` and at least 10 seconds; other values fail at startup.

### 3.2 What a job row holds

A store keeps one row per job:

- `JobId`, `Sequence` (store-assigned, increasing in enqueue order), `DocumentKey` (the document within its partition: the same key the default queue uses, so the same document in the same partition has one key).
- The captured source: `DocumentId`, `FileName`, `ContentType`, `Title`, `Metadata` (JSON, typed like filter values so `int`, `long`, `bool`, `DateTimeOffset`, `string`, `string[]` and null read back as the same types), and either the `Content` bytes (stream sources, read fully at enqueue) or the `FilePath`.
- `Scope`: JSON written with `RagJson.Options`, or null for full access. A row whose scope does not read back fails its job permanently (`Failed`, `"InvalidScope: ..."`); it never runs.
- The status: `State`, `Attempts`, `Result` (JSON), `Error`, `UpdatedAt`.
- Scheduling: `NotBefore` (the retry delay), `LeaseOwner`, `LeaseExpiresAt`, `CancelRequested`.

Content is cleared when a job finishes, and the row is deleted `StatusRetention` after it finishes. A queue-wide control record holds `Paused`.

### 3.3 Claiming

A worker asks the store to claim the next job: the lowest `Sequence` among jobs that are `Queued` with `NotBefore` passed, or `Running` with a lapsed lease, where no other job with the same `DocumentKey` is `Running` with a live lease, and only while the queue is not paused. The claim sets `Running`, increments `Attempts`, and sets the lease, in one atomic step. That one rule gives:

- **One instance per job, one job per document:** a job with a live lease cannot be claimed, nor can any other job for its document.
- **Crash recovery:** a crashed instance stops renewing, its lease lapses, and another instance (or itself after restart) claims the job again. That attempt counts, so a document that crashes the process every time fails after `MaxAttempts` instead of looping forever.
- **Pause is global:** claim and pause are ordered by the store (3.5), so after `PauseAsync` returns, nothing is running on any instance.

When an attempt is claimed, the engine checks the supersede rule as the default queue does: if a job for the same `DocumentKey` with a higher `Sequence` has `Succeeded`, this job ends `Cancelled` with `"Superseded: job {id}, enqueued later for the same document, has already succeeded."`. Since jobs for one document never run at once on any instance, the store ends with the newest upload once it succeeds, which is stronger than the default queue (whose first attempts may race with `Concurrency` above 1).

### 3.4 Running, retrying and finishing

The engine runs the attempt with `IngestionJobRunner.RunAsync`, rebuilding the `DocumentSource` from the row. While it runs, it renews the lease every `LeaseDuration / 3`. Each renewal also reads `CancelRequested`; when set, the attempt's token is cancelled. Every write that finishes or reschedules a job is conditional on the lease still being this instance's, so an instance that lost its lease (a long pause in the process, a network partition) cannot overwrite the result of whoever claimed the job next; it logs a warning and drops its result.

On an error, retry exactly as the default queue does: `IsTransient` (a throwing classifier makes the error permanent), `MaxAttempts`, `RetryDelay` doubling up to one day, but the wait is `NotBefore` on the row, not a timer in memory, so it survives restarts and does not hold a worker.

### 3.5 Cancel and pause

- `CancelAsync` on a queued job sets it `Cancelled` at once; on a running one it sets `CancelRequested`, and the instance running it cancels the attempt at its next renewal (at most `LeaseDuration / 3` later). It returns true in both cases, false for a finished or unknown job, as now. The running job ends `Cancelled` when its instance records it, or, if that instance died, when the lease lapses (a claim sees `CancelRequested` and ends the job `Cancelled` instead of running it).
- `PauseAsync` sets `Paused` in the store, then waits until no job is `Running` with a live lease, rechecking every `PollInterval`. Stores order `SetPaused` against claims, so a claim that started before the pause is visible to the wait (each store's notes say how: SQLite serializes writes; PostgreSQL and SQL Server lock the control row). `ResumeAsync` clears it. Pausing on one instance pauses all instances sharing the store, which is what a reindex needs.
- `GetStatusAsync` reads the row, so any instance sees any job's status.

### 3.6 Shutdown

On stop, the engine cancels its running attempts and releases their jobs: back to `Queued`, with `Attempts` decremented so the interrupted attempt does not count, and the lease cleared so they run as soon as any instance is up. Shutdown never marks a job `Cancelled`; that is the main difference from the default queue's behaviour and the point of the package.

### 3.7 Capacity

`Capacity` counts unfinished jobs in the store. When it is reached, `EnqueueAsync` waits, rechecking every `PollInterval`, and honours its token, as the default queue does. The check and the insert are not atomic across instances, so instances enqueuing at the same moment can overshoot it by up to one job each; the docs say so.

## 4. The store contract

`IIngestionJobStore` (public, in `RagDotNet.Hosting`) has these operations; the engine owns every rule above, and the store owns only atomicity:

- `InitializeAsync`: create the schema if missing (idempotent, safe to run from several instances at once).
- `InsertAsync(record)`: insert a new job, assigning `Sequence`; a duplicate `JobId` throws `ArgumentException`.
- `CountUnfinishedAsync`, `GetAsync(jobId)`.
- `TryClaimAsync(owner, now, leaseUntil)`: the claim of 3.3, atomic, returning the job or null.
- `RenewAsync(jobId, owner, now, leaseUntil)`: extends a live lease; returns false if the lease is no longer this owner's, and reports `CancelRequested`.
- `CompleteAsync(jobId, owner, update)`: writes a new status (and `NotBefore`, clears content when finished) only if the lease is still this owner's; returns whether it applied.
- `RequestCancelAsync(jobId, now)`: cancels a queued job or flags a running one; returns the outcome.
- `HasNewerSucceededAsync(documentKey, sequence)`.
- `SetPausedAsync(bool)`, `CountRunningAsync(now)`.
- `ReleaseAsync(jobId, owner)`: the shutdown release of 3.6.
- `DeleteFinishedBeforeAsync(cutoff)`: retention.

The exact signatures are the builder's to settle in the plan. The shared test suite (`IngestionJobStoreTests`, abstract, in the test tree) runs every operation and the race cases (two claimers, claim versus pause, lease lapse, conditional complete after losing the lease) against each store. It is a test project, not a package, in this stage; publishing it for third-party stores is left for later.

## 5. Testing

- The engine is tested against an in-memory test store and `FakeTimeProvider`: retries and backoff, cancel while queued, running and between attempts, pause and resume across two engines on one store, lease lapse and reclaim, a lost lease dropping a stale result, shutdown release, supersede, retention, capacity, a damaged scope failing its job, and the restart case (stop an engine mid-attempt, start a new one on the same store, the job succeeds).
- Each store runs the shared suite. SQLite runs with the unit tests (no Docker). PostgreSQL and SQL Server run in the store integration job with Testcontainers, as the vector stores do; CI fails rather than skips.
- An end-to-end test per store runs two engines over one database with a real pipeline (in-memory vector store, fake embedder) and kills one mid-job.
- The package smoke test gains a check that the SQLite job store installs and runs one job from the published package.

## 6. Risks

| Risk | Mitigation |
|---|---|
| Clock skew between instances makes leases lapse early or late | Times come from the engine's `TimeProvider` (so tests control them), so instances need synchronized clocks, as most hosts have; the 5-minute default lease tolerates skew of well over a minute, and the docs say to keep skew below a third of `LeaseDuration`. |
| Large documents bloat the job table | Content is cleared as soon as the job finishes; docs say content sits in the store until then. |
| A store bug breaks the anti-goals | The shared suite's race tests run against every store on every pull request. |
