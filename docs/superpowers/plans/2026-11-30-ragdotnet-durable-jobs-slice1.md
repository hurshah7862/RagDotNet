# Durable ingestion jobs, slice 1: engine, store contract, SQLite store — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Restart-safe, multi-instance background ingestion: a durable `IIngestionJobQueue` engine in `RagDotNet.Hosting` over a public `IIngestionJobStore` contract, and the first store, `RagDotNet.Hosting.Sqlite`.

**Architecture:** The engine (`DurableIngestionJobQueue`, internal) owns every rule (retries, leases, cancel, pause, supersede, retention, capacity, shutdown release). A store keeps rows and makes the claim atomic. A shared abstract test suite pins the store contract; it runs against an in-memory test store (which the engine tests also use) and the SQLite store.

**Tech Stack:** .NET 8/10, Microsoft.Extensions.Hosting.Abstractions, System.Text.Json, Microsoft.Data.Sqlite 10.0.14 (already in `Directory.Packages.props`), xunit.v3, Microsoft.Extensions.TimeProvider.Testing.

**Spec:** `docs/superpowers/specs/2026-11-30-ragdotnet-durable-jobs-design.md`

## Global Constraints

- Target frameworks `net8.0;net10.0` for every shipped project.
- `RagDotNet.Hosting` gains no new package dependency; Core is untouched.
- Every public API addition goes in the project's `PublicAPI.Unshipped.txt` (RS0016 fails the build otherwise). These files are CRLF: edit them with the Edit tool, not scripts.
- Status semantics, error format (`"{ExceptionType}: {Message}"`), retry delay (`RetryDelay × 2^(attempt-1)`, capped at 1 day) and the supersede message (`"Superseded: job {id}, enqueued later for the same document, has already succeeded."`) are exactly the default queue's.
- New options and defaults: `LeaseDuration` 5 minutes, `PollInterval` 1 second, `InstanceId` = `{MachineName}-{ProcessId}-{8 hex chars}`. Validation: `PollInterval > 0`, `LeaseDuration >= 10s` and `LeaseDuration >= 3 × PollInterval`.
- Lease renewal every `LeaseDuration / 3`.
- A damaged scope ends the job `Failed` with error `"InvalidScope: {JsonException message}"`; it never runs.
- Windows App Control blocks running tests locally: build locally, run tests in CI. Never bypass it.

## Review Focus

1. **A job whose instance is killed mid-attempt** (no `StopAsync`): another engine must reclaim it after the lease lapses, with `Attempts` counting the lost attempt. → Task 4, `Crashed_instance_lease_lapses_and_another_engine_reclaims`.
2. **Two instances, one document uploaded twice quickly:** the two jobs must never run at once, and the newer one must end as the stored version. → Task 4, `Same_document_never_runs_on_two_engines_at_once`, and Task 3, `Newer_succeeded_supersedes_older_retrying_job`.
3. **Pause called while another instance is mid-claim:** after `PauseAsync` returns, nothing runs anywhere. → Task 2, `Claim_racing_pause_is_visible_to_CountRunning` (store), Task 4, `PauseAsync_waits_for_an_attempt_running_on_another_engine` (engine).
4. **Enqueue called before the host has started** (store schema not yet created): it must work, not throw "no such table". → Task 3, `Enqueue_before_start_initializes_the_store`.
5. **A stale instance finishing after losing its lease** must not overwrite the new owner's status. → Task 4, `Lost_lease_drops_the_stale_result`.

---

## File Structure

`src/RagDotNet.Hosting/`
- `IIngestionJobStore.cs` (new): the public store contract.
- `StoredIngestionJob.cs` (new): the public row record and its small companion types (`IngestionJobUpdate`, `LeaseRenewal`, `CancelRequestResult`).
- `JobRecords.cs` (new, internal): converts between `IngestionJob` and `StoredIngestionJob` (capture, rebuild, metadata/result JSON).
- `DocumentKeys.cs` (new, internal): the document key, extracted from `InMemoryIngestionJobQueue.Entry.DocumentKey`.
- `DurableIngestionJobQueue.cs` (new, internal): the engine.
- `IngestionQueueOptions.cs`, `IngestionQueueBuilderExtensions.cs`, `QueueHostedService.cs`, `InMemoryIngestionJobQueue.cs` (modify).
- `IngestionJobStoreBuilderExtensions.cs` (new): `UseIngestionJobStore`.

`src/RagDotNet.Hosting.Sqlite/` (new project): `SqliteIngestionJobStore.cs`, `SqliteIngestionJobStoreBuilderExtensions.cs`, `README.md`, `PublicAPI.Shipped.txt`, `PublicAPI.Unshipped.txt`, csproj.

`tests/RagDotNet.Hosting.Tests/`
- `Stores/IngestionJobStoreTests.cs` (new, abstract suite), `Stores/InMemoryIngestionJobStore.cs` (new test store), `Stores/InMemoryIngestionJobStoreTests.cs`, `Stores/SqliteIngestionJobStoreTests.cs`.
- `JobRecordsTests.cs`, `DurableIngestionJobQueueTests.cs`, `DurableQueueRegistrationTests.cs`, `SqliteDurableQueueTests.cs` (new).

Also: `RagDotNet.slnx`, `eng/check-packages.cs`, `eng/package-smoke/*`, `docs/hosting.md`, `README.md`, `src/RagDotNet.Hosting/README.md`.

---

### Task 1: Store contract and job records

**Files:**
- Create: `src/RagDotNet.Hosting/IIngestionJobStore.cs`, `src/RagDotNet.Hosting/StoredIngestionJob.cs`, `src/RagDotNet.Hosting/JobRecords.cs`, `src/RagDotNet.Hosting/DocumentKeys.cs`
- Modify: `src/RagDotNet.Hosting/InMemoryIngestionJobQueue.cs` (use `DocumentKeys.For`), `src/RagDotNet.Hosting/PublicAPI.Unshipped.txt`
- Test: `tests/RagDotNet.Hosting.Tests/JobRecordsTests.cs`

**Interfaces:**
- Produces (public, namespace `RagDotNet.Hosting`):

```csharp
public sealed record StoredIngestionJob
{
    public required string JobId { get; init; }
    public long Sequence { get; init; }                 // assigned by the store on insert; 0 before
    public required string DocumentKey { get; init; }
    public required string DocumentId { get; init; }
    public required string FileName { get; init; }
    public string? ContentType { get; init; }
    public string? Title { get; init; }
    public required string MetadataJson { get; init; }
    public byte[]? Content { get; init; }               // stream sources; null once finished
    public string? FilePath { get; init; }              // FromFile sources
    public string? ScopeJson { get; init; }             // null = full access
    public IngestionJobState State { get; init; }
    public int Attempts { get; init; }
    public string? ResultJson { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset NotBefore { get; init; }
    public string? LeaseOwner { get; init; }
    public DateTimeOffset? LeaseExpiresAt { get; init; }
    public bool CancelRequested { get; init; }
}

/// What a lease holder writes. Finished states clear Content and the lease; Queued clears the lease and sets NotBefore.
public sealed record IngestionJobUpdate(
    IngestionJobState State, string? ResultJson, string? Error, DateTimeOffset UpdatedAt, DateTimeOffset NotBefore);

public enum LeaseRenewal { Held, CancelRequested, Lost }
public enum CancelRequestResult { NotCancellable, Cancelled, Requested }

public interface IIngestionJobStore
{
    ValueTask InitializeAsync(CancellationToken cancellationToken = default);
    ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default);   // returns Sequence; duplicate JobId → ArgumentException
    ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default);
    ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default);
    ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);
    ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);
    ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default);
    ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default);
    ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default);
    ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default);
    ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
    ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default);
    ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);
}
```

  Each member's XML doc states the contract the suite in Task 2 tests (copy the bullet for it from that task). `RenewAsync` takes `now` so a lapsed lease (`LeaseExpiresAt <= now`) is `Lost` even if nobody reclaimed it yet.

- Produces (internal):
  - `static class DocumentKeys { static string For(string documentId, AccessScope? scope) }`: the exact string `InMemoryIngestionJobQueue.Entry.DocumentKey` builds today.
  - `static class JobRecords`:
    - `static async ValueTask<StoredIngestionJob> CaptureAsync(IngestionJob job, DateTimeOffset now, CancellationToken ct)`: reads a stream source fully into `Content`; keeps `FilePath` for file sources; `ScopeJson` via `RagJson.Options`; `State = Queued`, `NotBefore = now`, `UpdatedAt = now`.
    - `static DocumentSource Rebuild(StoredIngestionJob row)`: a fresh `MemoryStream` over `Content` (or `DocumentSource.FromFile(FilePath, DocumentId)`), with `Title` and metadata restored.
    - `static AccessScope? ReadScope(StoredIngestionJob row)`: throws `JsonException` on a damaged scope.
    - `static IngestionJobStatus ToStatus(StoredIngestionJob row)`: `Result` deserialized from `ResultJson`.
    - `static string WriteResult(IngestResult result)`.
  - Metadata JSON: an object of field → typed value, the filter-value tags plus two: `{"string":…}`, `{"int":…}`, `{"long":…}`, `{"bool":…}`, `{"date":"…O format…"}`, `{"strings":[…]}` for `string[]`, and JSON `null`. Any other value type throws `ArgumentException` at capture (enqueue), naming the field and type.

- [ ] **Step 1: Write the failing tests** in `JobRecordsTests.cs`:
  - `Metadata_round_trips_every_supported_type`: metadata `{ s="x", i=5, l=5L, b=true, d=new DateTimeOffset(2026,1,2,3,4,5,TimeSpan.FromHours(2)), a=new[]{"p","q"}, n=null }` → `Rebuild(await CaptureAsync(...)).Metadata` has equal values *and* equal runtime types (`Assert.IsType<long>(m["l"])`, the offset kept).
  - `Unsupported_metadata_type_throws_at_capture`: a `double` value → `ArgumentException` whose message contains the field name.
  - `Stream_source_is_copied_and_rebuilt_fresh_each_time`: capture, dispose the original stream, `Rebuild` twice → each stream reads the same bytes from position 0.
  - `File_source_keeps_its_path_and_no_content`: `Content` null, `FilePath` set, `Rebuild(row).FilePath` equal.
  - `Scope_round_trips_and_null_is_full_access`, `Damaged_scope_throws_JsonException` (`ScopeJson = "{}"`).
  - `Result_round_trips_with_warnings`: `IngestResult("d", Updated, 3, [new IngestWarning("PageWithoutText","m",2)])` via `WriteResult` then `ToStatus(row).Result` → equal fields and warning.
  - `Document_key_matches_the_default_queue`: for no scope, a scope with `{tenant=acme, region=eu}` given in either order, and an empty partition, `DocumentKeys.For` equals the pre-refactor formula (copy it into the test as the expected value).
- [ ] **Step 2: Build** `dotnet build tests/RagDotNet.Hosting.Tests -c Release` → fails: types missing.
- [ ] **Step 3: Implement** the files above; switch `InMemoryIngestionJobQueue.Entry.DocumentKey` to `DocumentKeys.For(job.Source.DocumentId, job.Scope)`; add PublicAPI entries.
- [ ] **Step 4: Build** → succeeds with no warnings (warnings are errors). Tests run in CI (Task 7).
- [ ] **Step 5: Commit** `feat(hosting): durable job store contract and job records`.

---

### Task 2: In-memory test store and the shared store suite

**Files:**
- Create: `tests/RagDotNet.Hosting.Tests/Stores/IngestionJobStoreTests.cs`, `Stores/InMemoryIngestionJobStore.cs`, `Stores/InMemoryIngestionJobStoreTests.cs`

**Interfaces:**
- Consumes: Task 1's contract.
- Produces:
  - `public abstract class IngestionJobStoreTests : IAsyncLifetime` with `protected abstract ValueTask<IIngestionJobStore> CreateStoreAsync()` (a fresh, empty, initialized store per test) and `protected virtual ValueTask<IIngestionJobStore> OpenSecondHandleAsync()` (a second store object on the same data, so a race test uses two handles; the in-memory store returns the same instance). A helper `protected static StoredIngestionJob NewJob(string id, string documentKey = "k", DateTimeOffset? notBefore = null)`.
  - `internal sealed class InMemoryIngestionJobStore : IIngestionJobStore`: one lock around a `List<StoredIngestionJob>` plus a `paused` flag; it also exposes `internal void Put(StoredIngestionJob row)` to overwrite a row directly (engine tests use it to damage a scope or plant a foreign lease).

The suite's tests (each one is the contract line for that member's XML doc), with `T0 = 2026-01-01T00:00Z` and leases of 1 minute unless stated:

- [ ] **Step 1: Write the suite:**
  - `Insert_assigns_increasing_sequences` (three inserts → strictly increasing returned values, `GetAsync` shows them).
  - `Insert_duplicate_job_id_throws_ArgumentException`; `Get_unknown_returns_null`.
  - `Claim_takes_lowest_sequence_ready_job`: returns job 1 with `State Running`, `Attempts 1`, `LeaseOwner "a"`, `LeaseExpiresAt T0+1m`; the stored row matches.
  - `Claim_skips_job_before_NotBefore`: `NotBefore = T0+10s` → null at T0, claimed at T0+10s.
  - `Claim_skips_document_with_a_live_running_job`: jobs 1 and 2 share key "k"; claim 1; claim at T0+30s → null; a job 3 with key "other" is claimed instead.
  - `Claim_takes_running_job_with_lapsed_lease`: claim by "a", then claim by "b" at T0+1m → same job, `Attempts 2`, owner "b"; at T0+59s it would have been null.
  - `Claim_returns_null_while_paused_and_resumes`.
  - `Concurrent_claims_never_return_the_same_job`: 20 jobs (distinct keys), 4 tasks on two handles claim until null → 20 distinct ids in total.
  - `Claim_racing_pause_is_visible_to_CountRunning`: 50 rounds of {insert one job; start `TryClaimAsync` and `SetPausedAsync(true)` together; after pause completes read `CountRunningAsync(T0)`; await the claim; if it returned a job, the count read after pause was 1; then `SetPausedAsync(false)` and finish the job}. Uses the two handles.
  - `Renew_extends_the_owners_lease` (expires moves to the new value), `Renew_by_another_owner_is_Lost`, `Renew_after_lapse_is_Lost`, `Renew_reports_CancelRequested` (after `RequestCancelAsync` on the running job).
  - `Update_applies_only_for_the_lease_owner` (other owner → false, row unchanged).
  - `Update_to_a_finished_state_clears_content_and_lease`; `Update_to_Queued_clears_lease_and_sets_NotBefore`.
  - `Cancel_queued_job_ends_Cancelled` (returns `Cancelled`, `UpdatedAt` = now); `Cancel_running_job_sets_the_flag` (returns `Requested`, state still `Running`); `Cancel_finished_or_unknown_is_NotCancellable`.
  - `FindNewerSucceeded_returns_a_later_succeeded_job_for_the_key`: ignores older sequences, other keys, and non-succeeded states.
  - `CountRunning_counts_only_live_leases`; `CountUnfinished_counts_queued_and_running`.
  - `Release_requeues_with_one_attempt_less_for_the_owner_only` (state `Queued`, `Attempts` back to 0, lease cleared, `NotBefore` = now; other owner → false).
  - `DeleteFinishedBefore_removes_only_old_finished_jobs` (returns the count).
  - `Initialize_is_idempotent_and_safe_in_parallel` (four parallel calls on a fresh store, then again).
- [ ] **Step 2: Build** → fails until the in-memory store exists.
- [ ] **Step 3: Implement** `InMemoryIngestionJobStore` and `InMemoryIngestionJobStoreTests : IngestionJobStoreTests`.
- [ ] **Step 4: Build** → succeeds.
- [ ] **Step 5: Commit** `test(hosting): shared job store suite and in-memory test store`.

---

### Task 3: Engine — enqueue, run, retry, finish

**Files:**
- Create: `src/RagDotNet.Hosting/DurableIngestionJobQueue.cs`
- Modify: `src/RagDotNet.Hosting/IngestionQueueOptions.cs` (add `LeaseDuration`, `PollInterval`, `InstanceId` with the Global Constraints defaults), `PublicAPI.Unshipped.txt`
- Test: `tests/RagDotNet.Hosting.Tests/DurableIngestionJobQueueTests.cs`

**Interfaces:**
- Consumes: Tasks 1–2.
- Produces: `internal sealed class DurableIngestionJobQueue : BackgroundService, IIngestionJobQueue` with constructor `(IIngestionJobStore store, IngestionJobRunner runner, IOptions<IngestionQueueOptions> options, TimeProvider time, ILogger<DurableIngestionJobQueue> logger)`, and `internal string InstanceId { get; }`.

Behaviour this task builds:
- Every public member first awaits a once-only `store.InitializeAsync` (a cached task; a failed attempt is retried on the next call).
- `EnqueueAsync`: throws `InvalidOperationException("The ingestion queue has stopped.")` after stop; waits while `CountUnfinishedAsync >= Capacity` (recheck every `PollInterval`, honour the token); captures with `JobRecords.CaptureAsync`; inserts; signals a local worker.
- `GetStatusAsync`: `JobRecords.ToStatus(await store.GetAsync(id))`, after deleting finished rows older than `StatusRetention` at most once per `PollInterval`.
- Workers (`Concurrency` loops): `TryClaimAsync(InstanceId, now, now + LeaseDuration)`; none → wait for the local signal or `PollInterval` (via `TimeProvider`). For a claimed row: `CancelRequested` → `Cancelled`; damaged scope → `Failed` `"InvalidScope: …"`; `FindNewerSucceededAsync` → `Cancelled` with the supersede message; otherwise run `runner.RunAsync(new IngestionJob(row.JobId, JobRecords.Rebuild(row), scope), ct)`.
- Outcome → `UpdateAsync`: success → `Succeeded` with `ResultJson`; error classified as the default queue does (a throwing `IsTransient` makes it permanent and is logged) → `Failed`, or `Queued` with `NotBefore = now + delay` and `Error`. Same log messages and levels as `InMemoryIngestionJobQueue`.

- [ ] **Step 1: Write the failing tests.** Build each engine from a shared `InMemoryIngestionJobStore`, a `FakeTimeProvider`, a real pipeline (`TestRag` with the in-memory vector store, as `InMemoryIngestionJobQueueTests` does) and its own `IngestionJobRunner`; a helper `WaitForAsync(queue, jobId, state)` advances the fake clock by `PollInterval` between polls, up to a bound.
  - `Enqueued_stream_job_succeeds_with_its_result` (status `Succeeded`, `Attempts 1`, `Result.Status Created`, the pipeline finds the document).
  - `File_job_reads_its_path_when_it_runs`.
  - `Enqueue_before_start_initializes_the_store` (enqueue on an engine never started, then start → succeeds).
  - `Captured_content_title_and_metadata_ignore_later_changes`.
  - `Transient_error_retries_with_doubling_delay` (`FlakyEmbeddingGenerator(2)`, `RetryDelay 1s`: after attempt 1 the row's `NotBefore` = failure time + 1s, after attempt 2 + 2s; ends `Succeeded`, `Attempts 3`).
  - `Permanent_error_fails_after_one_attempt` (unsupported file → `Failed`, `Attempts 1`, error starts `"UnsupportedDocumentException: "`).
  - `Transient_error_on_the_last_attempt_fails`; `Throwing_IsTransient_fails_with_the_original_error`.
  - `Retry_wait_survives_a_restart` (attempt 1 fails transiently; stop the engine; a new engine on the same store succeeds, `Attempts 2`).
  - `Damaged_scope_fails_without_running` (`store.Put` the row with `ScopeJson "{}"`; `Failed`, error starts `"InvalidScope: "`, nothing ingested).
  - `Job_runs_under_its_stored_scope` (tenant `acme`: the document is in acme's partition, not the common area).
  - `Newer_succeeded_supersedes_older_retrying_job` (job A fails transiently with a long `RetryDelay`; job B for the same document succeeds; A ends `Cancelled` with the exact supersede message; the stored document has B's content).
  - `Finished_job_clears_content_and_expires_after_retention` (`Content` null at finish; `GetStatusAsync` null after `StatusRetention`).
  - `Full_queue_waits_for_room_and_honours_cancellation` (`Capacity 1`).
  - `Duplicate_job_id_throws_ArgumentException`; `Enqueue_after_stop_throws_InvalidOperationException`.
- [ ] **Step 2: Build** → fails.
- [ ] **Step 3: Implement** the engine behaviour above.
- [ ] **Step 4: Build** → succeeds.
- [ ] **Step 5: Commit** `feat(hosting): durable ingestion queue engine`.

---

### Task 4: Engine — leases, cancel, pause, shutdown

**Files:**
- Modify: `src/RagDotNet.Hosting/DurableIngestionJobQueue.cs`
- Test: `tests/RagDotNet.Hosting.Tests/DurableIngestionJobQueueTests.cs`

**Interfaces:**
- Consumes: Task 3's engine.

Behaviour this task adds:
- While an attempt runs, renew every `LeaseDuration / 3`. `CancelRequested` → cancel the attempt; it ends `Cancelled`. `Lost` → cancel the attempt and write nothing; log a warning `"Ingestion job {JobId} lost its lease; its result is dropped."`. Any `UpdateAsync` returning false is logged the same way.
- `CancelAsync`: `RequestCancelAsync`; `Cancelled` or `Requested` → true; also cancels the attempt at once if this engine runs it.
- `PauseAsync`: `SetPausedAsync(true)`, then wait until `CountRunningAsync(now) == 0`, rechecking every `PollInterval`, honouring the token (the queue stays paused). `ResumeAsync`: `SetPausedAsync(false)` and signal workers.
- `StopAsync`: mark stopped, cancel running attempts, `ReleaseAsync` each of them, then stop the loops. Nothing is marked `Cancelled` by shutdown.

- [ ] **Step 1: Write the failing tests** (gate attempts with `GatedEmbeddingGenerator` from the shared fakes):
  - `Restart_mid_attempt_requeues_and_the_next_engine_runs_it` (stop during the gated attempt: row `Queued`, `Attempts 0`, no lease; a new engine → `Succeeded`, `Attempts 1`).
  - `Crashed_instance_lease_lapses_and_another_engine_reclaims` (claim the row in the store as owner `"dead"`; an engine advancing past `LeaseDuration` → `Succeeded`, `Attempts 2`).
  - `Lost_lease_drops_the_stale_result` (engine A gated; plant a claim by `"other"` with `store.Put` after A's lease lapses; release the gate; the row keeps `"other"`'s state and lease; A logged the warning).
  - `Lease_is_renewed_while_an_attempt_runs` (gated past 2 × `LeaseDuration`, advancing by `LeaseDuration / 3`: `LeaseExpiresAt` keeps moving and no other engine claims it).
  - `Cancel_queued_job_never_runs`; `Cancel_running_job_on_another_engine_stops_at_the_next_renewal` (engine B cancels a job A runs: `CancelAsync` true at once, `Cancelled` after advancing `LeaseDuration / 3`); `Cancel_finished_or_unknown_returns_false`.
  - `Claimed_job_with_cancel_requested_ends_cancelled_without_running` (flagged while `"dead"` held it; after the lapse, no ingest happens).
  - `Pause_on_one_engine_stops_claims_on_another` and `Resume_lets_them_run`.
  - `PauseAsync_waits_for_an_attempt_running_on_another_engine` (B's `PauseAsync` is not complete while A's gated attempt runs; it completes after the gate opens and A finishes); `PauseAsync_cancelled_leaves_the_queue_paused`.
  - `Same_document_never_runs_on_two_engines_at_once` (two engines, `Concurrency 2` each, three jobs for one document and three for others: a gated embedder records the peak number of concurrent attempts per document = 1; all end `Succeeded` or superseded).
- [ ] **Step 2: Build** → fails.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Build** → succeeds.
- [ ] **Step 5: Commit** `feat(hosting): leases, cancel, pause and shutdown release for the durable queue`.

---

### Task 5: Registration

**Files:**
- Create: `src/RagDotNet.Hosting/IngestionJobStoreBuilderExtensions.cs`
- Modify: `IngestionQueueBuilderExtensions.cs`, `QueueHostedService.cs`, `PublicAPI.Unshipped.txt`
- Test: `tests/RagDotNet.Hosting.Tests/DurableQueueRegistrationTests.cs`

**Interfaces:**
- Produces: `public static IRagBuilder UseIngestionJobStore(this IRagBuilder builder, Func<IServiceProvider, IIngestionJobStore> factory)` in `IngestionJobStoreBuilderExtensions`.

Approach:
- `AddIngestionQueue` registers the in-memory queue through a named static factory method, so `UseIngestionJobStore` can find and remove exactly that descriptor (compare `ImplementationFactory.Method`). `UseIngestionJobStore` registers the store singleton and `DurableIngestionJobQueue` as `IIngestionJobQueue`, so either call order gives the durable queue (the `TryAdd` in `AddIngestionQueue` then does nothing).
- `QueueHostedService.StartAsync` resolves all `IIngestionJobQueue` registrations; more than one → `InvalidOperationException` naming every implementation type: `"More than one IIngestionJobQueue is registered ({types}). UseIngestionJobStore replaces the queue; do not also register your own."`. `QueueHostedService` takes `IEnumerable<IIngestionJobQueue>` and uses the last one, as DI would.
- The options validation adds the lease rules and message `"IngestionQueueOptions: PollInterval must be positive, and LeaseDuration must be at least 10 seconds and at least 3 × PollInterval."`.

- [ ] **Step 1: Write the failing tests** (Generic Host, as `IngestionQueueTests` builds them):
  - `Store_before_AddIngestionQueue_uses_the_durable_queue` and `Store_after_AddIngestionQueue_uses_the_durable_queue` (`IIngestionJobQueue` is `DurableIngestionJobQueue`; an enqueued job succeeds end to end through `IIngestionQueue`).
  - `Own_queue_and_a_store_throw_at_start` (both orders; message names both types).
  - `Without_a_store_the_queue_stays_in_memory`.
  - `Invalid_lease_options_fail_at_start` (`LeaseDuration 5s`; and `PollInterval 10s` with the default lease is fine, `PollInterval 2m` is not).
- [ ] **Step 2: Build** → fails. **Step 3: Implement.** **Step 4: Build** → succeeds.
- [ ] **Step 5: Commit** `feat(hosting): UseIngestionJobStore`.

---

### Task 6: `RagDotNet.Hosting.Sqlite`

**Files:**
- Create: `src/RagDotNet.Hosting.Sqlite/RagDotNet.Hosting.Sqlite.csproj`, `SqliteIngestionJobStore.cs`, `SqliteIngestionJobStoreBuilderExtensions.cs`, `README.md`, `PublicAPI.Shipped.txt` (`#nullable enable`), `PublicAPI.Unshipped.txt`
- Modify: `RagDotNet.slnx`, `tests/RagDotNet.Hosting.Tests/RagDotNet.Hosting.Tests.csproj` (reference the new project)
- Test: `tests/RagDotNet.Hosting.Tests/Stores/SqliteIngestionJobStoreTests.cs`, `tests/RagDotNet.Hosting.Tests/SqliteDurableQueueTests.cs`

**Interfaces:**
- Produces:
  - `public sealed class SqliteIngestionJobStore : IIngestionJobStore` with `public SqliteIngestionJobStore(string connectionString)`.
  - `public static IRagBuilder UseSqliteIngestionJobStore(this IRagBuilder builder, string connectionString)` in `SqliteIngestionJobStoreBuilderExtensions` (namespace `RagDotNet.Hosting`), delegating to `UseIngestionJobStore`.

Decisions:
- Tables `ragdotnet_ingestion_jobs` (one column per `StoredIngestionJob` property; `sequence INTEGER PRIMARY KEY AUTOINCREMENT`, `job_id TEXT UNIQUE NOT NULL`, times as `INTEGER` UTC ticks, `content BLOB`; index on `(state, not_before)` and on `document_key`) and `ragdotnet_ingestion_queue` (`id INTEGER PRIMARY KEY CHECK (id = 1)`, `paused INTEGER NOT NULL`), created with `IF NOT EXISTS` and `INSERT OR IGNORE` of the control row.
- `InitializeAsync` sets `PRAGMA journal_mode=WAL`. Each operation opens its own connection (pooling is on by default) with `busy_timeout` 5000 ms.
- The claim is one `UPDATE … WHERE job_id = (SELECT … ORDER BY sequence LIMIT 1) RETURNING *` statement, so selection and update are atomic; it reads `paused` in the same statement, and `SetPausedAsync` is an `UPDATE`, so SQLite's single-writer lock orders them.
- Duplicate `job_id` (SQLite error 19, constraint) → `ArgumentException`.
- csproj: `Microsoft.Data.Sqlite` and the Hosting project reference; the description says it is for one machine (several processes on one local disk are fine; network file systems are not).

- [ ] **Step 1: Write the failing tests:**
  - `SqliteIngestionJobStoreTests : IngestionJobStoreTests`: a temp database file per test; `OpenSecondHandleAsync` returns a second `SqliteIngestionJobStore` on the same file.
  - `SqliteDurableQueueTests.Two_engines_share_one_database_and_each_job_runs_once`: 20 jobs, two engines on one file, real clock, `PollInterval 50ms`: all `Succeeded`, each document ingested once (count calls in a wrapping `IIngestionJobStore`-agnostic way: count `IngestResult` statuses — 20 `Created`).
  - `SqliteDurableQueueTests.Jobs_survive_a_restart_of_the_host`: a host with `UseSqliteIngestionJobStore`, paused, enqueue 3; stop and dispose the host; a new host on the same file resumes and all 3 succeed.
- [ ] **Step 2: Build** → fails. **Step 3: Implement.** **Step 4: Build** `dotnet build -c Release` (whole solution) → succeeds.
- [ ] **Step 5: Commit** `feat(hosting.sqlite): SQLite durable job store`.

---

### Task 7: Packaging, CI, docs

**Files:**
- Modify: `eng/check-packages.cs` (add `"RagDotNet.Hosting.Sqlite"` to `expectedIds`), `eng/package-smoke/PackageSmoke.csproj` (reference `RagDotNet.Hosting.Sqlite` `*-*`), `eng/package-smoke/Program.cs` (in the "Hosting queue…" check, or a new `Check("Durable queue on SQLite: survives a host restart", …)`: two hosts in turn on one temp file, as `Jobs_survive_a_restart_of_the_host`), `docs/hosting.md`, `README.md`, `src/RagDotNet.Hosting/README.md`, `.github/workflows/ci.yml` if any job lists projects to build explicitly.

- [ ] **Step 1: Docs.** In `docs/hosting.md`: replace "What the default queue does not do" with the durable option first (setup with `UseSqliteIngestionJobStore`, the three new options, what changes: shutdown requeues instead of cancelling, cancel of a running job takes up to `LeaseDuration / 3`, pause is global across instances, clocks must agree to within a third of `LeaseDuration`, `Capacity` may overshoot by one job per instance, `FromFile` paths must be readable from every instance, content sits in the store until the job finishes). Keep "Writing a durable queue" but point to `IIngestionJobStore` as the simpler route for another database. README: package table row and status row ("Durable background ingestion (`RagDotNet.Hosting.Sqlite`)"). Package README for the new package, passing `check-packages.cs`'s README rules.
- [ ] **Step 2: Pack and check locally:** `dotnet pack -c Release -o artifacts/packages` then `dotnet run eng/check-packages.cs -- artifacts/packages` → `All 11 packages pass.`
- [ ] **Step 3: Commit** `docs+eng: durable SQLite queue in docs, package checks and the smoke test`.
- [ ] **Step 4: Push the branch, open the PR**, and confirm in CI: the Hosting test steps (Linux net8/net10, Windows net8/net10) pass with the new tests counted, the package checks pass with 11 packages, and the smoke test passes on all three OSes.
