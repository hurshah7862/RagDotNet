# Durable Jobs Slice 2: PostgreSQL Store Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** `RagDotNet.Hosting.PostgreSql`: `IIngestionJobStore` on PostgreSQL, so several app instances on several machines share one job store.

**Architecture:** The engine, contract and shared suite are slice 1's and do not change. The store mirrors the SQLite store's schema and SQL; PostgreSQL's row locks replace SQLite's single writer: every claim first locks the control row (`FOR UPDATE`), so claims are serialized against each other and against `SetPausedAsync`, and the claim's `UPDATE` repeats its readiness conditions so a concurrent cancel or release is rechecked under the row lock.

**Tech Stack:** Npgsql 10.0.3 (the version the PgVector connector already resolves), Testcontainers on the run's shared `pgvector/pgvector:0.8.7-pg17` container.

**Spec:** `docs/superpowers/specs/2026-11-30-ragdotnet-durable-jobs-design.md` (slice 2 of the build order in section 2).

## Global Constraints

- net8.0 and net10.0; public API tracked in PublicAPI files; XML docs on every public member.
- PostgreSQL and SQL Server tests run in the store integration job with Testcontainers; CI fails rather than skips (`RAGDOTNET_STORES_REQUIRED=1`).
- Times are stored as UTC ticks (bigint), so rows read back exactly (timestamptz keeps only microseconds).
- `InitializeAsync` is idempotent and safe from several instances at once.

## Decisions (builder's calls)

- Public API: `PostgreSqlIngestionJobStore(string connectionString, string schema = "public")` and `UsePostgreSqlIngestionJobStore(this IRagBuilder, string connectionString, string schema = "public")`. The schema lets apps keep jobs apart from other tables, and gives each test an empty store on one shared container.
- Schema names: `^[A-Za-z_][A-Za-z0-9_]*$`, at most 63 characters, always quoted; anything else is `ArgumentException`.
- `InitializeAsync` takes a transaction-scoped advisory lock keyed on the schema (concurrent `CREATE TABLE IF NOT EXISTS` can fail in PostgreSQL), and creates the schema only when `pg_namespace` lacks it (so an app without `CREATE` on the database can use an existing schema).
- `RequestCancelAsync` is one `UPDATE … RETURNING state` with `CASE` arms, so a job that moves between Queued and Running mid-call never reads as NotCancellable.
- A duplicate job id is SQLSTATE 23505 → `ArgumentException`.
- The end-to-end tests use the public host API only (the engine is internal): two hosts on one schema run 20 jobs once each; a host restart keeps queued jobs.
- No package smoke check: it would need a PostgreSQL server on every OS runner. The package checks list the new package.

## Review Focus

1. Two instances claiming two jobs of the same document at the same moment: only one runs (claims serialized by the control row lock). Covered by the suite's concurrent-claim test and the two-host test.
2. A cancel racing a claim on the same queued job: the job ends either Cancelled or Running with the flag, never Running after being reported Cancelled (outer `WHERE` recheck).
3. Several instances initializing a new database at once: covered by the suite's parallel init test.
4. A schema name with a quote or a dot: refused before any SQL runs.
5. An existing schema with no `CREATE` privilege on the database: init does not attempt `CREATE SCHEMA`.

---

### Task 1: Tests first (RED in CI)

- Create `src/RagDotNet.Hosting.PostgreSql/` (csproj, PublicAPI files, store and builder extension that throw `NotImplementedException`).
- `tests/RagDotNet.StoreTests`: reference the new project, link `RagDotNet.Hosting.Tests/Stores/IngestionJobStoreTests.cs`, and add `Stores/PostgreSqlJobStore.cs`:
  - `PostgreSqlIngestionJobStoreTests : IngestionJobStoreTests` (fresh schema per test, second handle on the same schema), plus `Invalid_schema_names_throw` (theory: `""`, `"a.b"`, `"a\"b"`, `"1a"`, 64 x `a`), `Blank_connection_string_throws`, `Initialize_uses_an_existing_schema_without_creating_it`.
  - `PostgreSqlDurableQueueTests`: `Two_hosts_share_one_schema_and_each_job_runs_once`, `Jobs_survive_a_restart_of_the_host`.
- Raise the store job's floor by the new tests.
- Push the draft PR; expected: the new tests FAIL with NotImplementedException, everything else passes.

### Task 2: The store (GREEN)

- Implement the store as decided above; expected: all store tests pass on net8.0 and net10.0.

### Task 3: Packaging and docs

- `Directory.Packages.props` (Npgsql), `RagDotNet.slnx`, `eng/check-packages.cs` (12 packages), package README, `docs/hosting.md`, `README.md`, `docs/publishing.md`.
- Expected: `dotnet pack` and `dotnet run eng/check-packages.cs` pass locally; CI green.
