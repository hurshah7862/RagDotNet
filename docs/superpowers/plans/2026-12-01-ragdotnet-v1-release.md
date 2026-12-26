# RagDotNet 1.0 Release Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship `v1.0.0-rc.1` with a reviewed, frozen public API and versioned, compatibility-tested stored data, then `v1.0.0`.

**Architecture:** No new features. An API review produces an approved list of breaking changes, applied once. Stored formats gain version markers checked on read, and a harness writes data with published packages and reads it with the current build. The freeze is the PublicAPI analyzer's Shipped files, then package validation against 1.0.0.

**Tech Stack:** .NET 8/10, Microsoft.CodeAnalysis.PublicApiAnalyzers (warnings are errors), xUnit v3, Testcontainers, MinVer.

**Spec:** `docs/superpowers/specs/2026-12-01-ragdotnet-v1-release-design.md`

**Status (2026-12-26):** Done. Tasks 1–9 shipped as `v1.0.0-rc.1` on 2026-12-04 (PRs #39–#50). Task 10: no issues were filed in the feedback period; after rc.1, `main` changed only tests, CI, docs and dependencies (#60: .NET 10.0.16 for CVE-2026-128145), so `v1.0.0` was tagged on 2026-12-26 from the rc.1 API. The follow-ups (package validation, `versions.txt`, README) are in the PR that merges once 1.0.0 is on nuget.org.

## Global Constraints

- Breaking API changes happen only in Task 2, and only those the owner approved in Task 1.
- Every format refusal throws `RagFormatException` with the message `"{what} was written by a newer version of RagDotNet (format {found}; this version reads up to {known}). Update the RagDotNet packages."`
- `RagDotNet.Keyword.Lucene` and `RagDotNet.DataIngestion` are exempt from both promises; they are still reviewed.
- Tests run in CI on a draft PR (App Control blocks changed test binaries locally); RED is shown before GREEN.
- Tags, releases and merges need the owner's approval.

## Review Focus

1. A preview collection (no `FormatVersion` field) opened by rc.1: the app gets a clear error or documented re-ingest path, not a store-specific SQL error. Covered in Task 3.
2. Two instances on different versions sharing a job store mid-upgrade: the older one refuses a newer `schema_version` at `InitializeAsync` instead of writing rows it doesn't understand. Covered in Task 4.
3. A record with a lower format version (once one exists): migrated on read, never refused. Pinned by a test with a hand-made version-0 record in Task 3.
4. Metadata of every supported type round-trips through the compat harness, including `DateTimeOffset` and `string[]`. Covered in Task 6.
5. An additive API after the freeze: goes to `Unshipped` and builds; a removal from `Shipped` fails the build (RS0017). Checked in Task 8.

---

### Task 1: API review findings (checkpoint)

**Files:** Create `docs/superpowers/reviews/2026-12-01-v1-api-review.md`.

- [x] Review every `PublicAPI.Unshipped.txt` entry of the 13 packages against the checklist in the spec (section 1) and read the types behind them.
- [x] Write the findings: per package, each finding with the entry, the proposed change, why, and its one-line migration ("Replace `X` with `Y`."). Group them as **break** (changes the API), **internalize** (removes public surface) and **keep** (looked at, stays, with the reason when it is not obvious).
- [x] Open a draft PR with the findings only.
- [x] **Stop: the owner approves, edits or rejects each break and internalize finding.** Nothing in Task 2 starts before that.

### Task 2: Apply the approved API changes

**Files:** the approved findings; `docs/migrating-to-1.0.md` (create).

- [x] For each approved finding: change the code, update PublicAPI files, update tests and docs that use it, add its migration line to `docs/migrating-to-1.0.md` under its package.
- [x] Commit per package (or per finding group), so a reviewer can follow each break.
- [x] Expected: CI green; `dotnet run eng/check-packages.cs` passes; the package smoke test passes (it uses the public API as an app does).

### Task 3: Vector record format version

**Interfaces:** Produces `public sealed class RagFormatException : InvalidOperationException` (Core, namespace `RagDotNet`), with `Found` and `Known` (`int`) properties; `internal const int RecordFormat.Current = 1`.

- [x] Tests first (Core tests on the in-memory store, and the shared store suite):
  - `Records_are_written_with_the_current_format_version` (chunk and manifest records carry `FormatVersion = 1`).
  - `Reading_a_newer_manifest_throws_RagFormatException` and the same for a chunk returned by search (write a record with `FormatVersion = 2` directly through the `VectorStore`).
  - `Reading_a_version_0_record_is_allowed` (pins the "lower is migrated" rule; version 0 = absent field, which maps to 0). *Done as `Records_of_an_older_format_are_read`.*
  - `A_preview_collection_is_reported_clearly` in the store suite: a collection created without the `FormatVersion` property. Expected: the documented behaviour per store (an error naming re-ingestion) rather than a raw store exception; where a store cannot detect it, the test documents that and the migration note covers it. *Added after rc.1 as `A_preview_collection_behaves_as_documented` (#56). It pins the behaviour `docs/migrating-to-1.0.md` (Stored data) documents: SQLite, PostgreSQL and SQL Server fail with the store's own missing-column error naming `FormatVersion`, and the other stores read the records as format 0.*
- [x] Add `FormatVersion` (`int`) to `RecordDefinitions.Chunks` and `.Manifests`; write it; check it wherever records are read (ingest's manifest read, listing, search hydration).
- [x] Expected: all suites green on every store.

### Task 4: Job store schema version

- [x] Tests first in the shared job store suite: `Initialize_records_schema_version_1`, `Initialize_refuses_a_newer_schema_version` (set the row to 2 through a second handle's raw SQL helper, which each binding supplies), `Initialize_is_still_idempotent_with_the_version`.
- [x] Add `schema_version` to the control row in SQLite, PostgreSQL and SQL Server (`ragdotnet_ingestion_queue`), set to 1 on create; `InitializeAsync` reads it inside its locked transaction and throws `RagFormatException` when higher.
- [x] Expected: suite green on all three stores and the in-memory test store.

### Task 5: SQLite vector store schema version

- [x] Tests first in `RagDotNet.VectorData.Sqlite.Tests`: a new database records version 1; a database whose version table says 2 is refused with `RagFormatException` when a collection is opened.
- [x] Add a `ragdotnet_schema` table (`name`, `version`) written in the store's existing create path.

### Task 6: Compatibility harness

**Files:** Create `eng/compat/Writer/` (console app), `tests/RagDotNet.CompatTests/`; modify `.github/workflows/ci.yml`.

- [x] `Writer <out-dir> <store> [<connection>]` writes the corpus listed in the spec (documents with metadata of every supported type, two partitions, external content, one deleted document; jobs in every state) through the public API and saves a manifest of what it wrote (`corpus.json`).
- [x] `CompatTests` reads the corpus with the current source and checks it against `corpus.json`: documents and chunk counts, metadata values and types, a filtered search per metadata type, partitions, job statuses.
- [x] CI job `compat` (ubuntu): for each version in `eng/compat/versions.txt`, build the writer against that version, write SQLite data, then run CompatTests on it; then the same for PostgreSQL and SQL Server in containers. Until rc.1 is published the list holds only `local` (the run's packed packages), which proves the harness; Task 9 adds `1.0.0-rc.1`.
- [x] Expected: the `compat` job passes and fails when a test breaks a stored field (check once by temporarily renaming a property on a local branch; record it in the PR description).

### Task 7: Docs

- [x] `docs/compatibility.md`: SemVer for the API; what counts as public API (PublicAPI files; not internals, not behaviour of `InternalsVisibleTo` types); the stored-data promise and the format list from the spec; chunking stability; the exempt preview packages; supported frameworks (net8.0, net10.0).
- [x] `docs/migrating-to-1.0.md` (from Task 2) gains the storage section: preview data must be re-ingested; how to do it (`IRagAdmin` reindex path). *Done, but `IRagAdmin.ReindexAsync` can't do it (it reads the existing records), so the doc says to ingest again into new collections.*
- [x] README: replace the preview banner with a release-candidate note linking both docs. `docs/publishing.md`: the release steps for moving Unshipped to Shipped (Task 8's script).

### Task 8: Freeze tooling

- [x] `eng/ship-api.cs`: moves every package's `Unshipped` entries into `Shipped` (sorted, `#nullable enable` kept) and empties `Unshipped`.
- [x] Check once on a branch: after the move, adding a public member builds only with an `Unshipped` entry; removing a `Shipped` member fails with RS0017. Record both in the PR description.
- [x] Run it as the last commit before tagging rc.1.

### Task 9: Release rc.1 (owner approval)

- [x] Merge everything; run `eng/ship-api.cs`; merge that; tag `v1.0.0-rc.1`; owner approves the `nuget` environment; GitHub prerelease with the migration note.
- [x] Add `1.0.0-rc.1` to `eng/compat/versions.txt`.

### Task 10: Release 1.0.0 (after at least two weeks of feedback; owner approval)

- [x] Fixes only; an API change means an rc.2 instead.
- [x] Tag `v1.0.0`; release; then turn on package validation with `PackageValidationBaselineVersion` 1.0.0 for the 11 stable packages, add `1.0.0` to `versions.txt`, and update README to 1.0.
