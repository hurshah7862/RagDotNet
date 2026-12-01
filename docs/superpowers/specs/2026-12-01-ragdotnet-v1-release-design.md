# RagDotNet 1.0: API freeze, stored-data compatibility, release

## Intent

RagDotNet has every v1 stage built and has shipped eight previews. What stops an app from depending on it is the lack of promises: the public API can change in any release, and the README says stored data "may need re-ingesting after an update". 1.0 makes two promises and backs each with a check that runs on every commit:

1. **API:** within 1.x, nothing public is removed or changed incompatibly (Semantic Versioning).
2. **Stored data:** data written by any 1.x version stays readable by every later 1.x version.

## Owner's decisions (2026-12-01)

- **Review, then freeze.** One review pass over the whole public API may rename, remove or internalize things. Those breaking changes all land before the freeze, in one release with a migration note; after it, the baseline is frozen.
- **Stored data is readable across 1.x.** Formats carry a version; a newer format than the running code knows is refused with a clear error, never misread.
- **RC first.** `v1.0.0-rc.1` ships the frozen API; after a feedback period, `v1.0.0` ships the same API with fixes only.

## Goals

1. The public API of every stable package is reviewed once and frozen in `PublicAPI.Shipped.txt`.
2. CI fails any later change that breaks the 1.0 API (binary or source).
3. Every stored format is listed, carries a version, and is read back by a test written against data from the released 1.0 packages.
4. `docs/compatibility.md` states what 1.x promises and what it doesn't.
5. A migration note takes an app from preview.8 to rc.1.

## Non-goals

- New features, readers, platforms or stores. (Linux arm64, Intel Mac and more readers stay planned for 1.x.)
- Reading data written by previews. Previews promised nothing; rc.1 may require re-ingesting, and the migration note says so. Data from rc.1 on is covered.
- Promises for the preview packages. `RagDotNet.Keyword.Lucene` and `RagDotNet.DataIngestion` keep their preview label while Lucene.NET 4.8 and Microsoft.Extensions.DataIngestion are prereleases (as the v1 design decided); `docs/compatibility.md` says their API and formats may change in a 1.x minor release, with a release note.

## 1. API review and freeze

### The review

Every public type and member of the 11 stable packages, about 1,300 entries, is checked against this list:

- **Needed?** Public only if an app or a store/reader author uses it. Anything else becomes internal; an extensibility point kept for tests only becomes internal with `InternalsVisibleTo`.
- **Names:** one word for one concept across packages (for example, `Options` vs `Settings`, `Async` suffixes, `Try` patterns); .NET naming guidelines.
- **Shapes that block evolution:** public mutable collections, public fields, positional records whose constructor would have to grow, abstract classes or interfaces that apps implement and that 1.x might need to extend (prefer adding a default interface member or an abstract class with virtual members now).
- **Nullability and exceptions:** annotations match behaviour; documented exceptions match what is thrown.
- **Defaults:** option defaults are the ones to keep for all of 1.x (changing a default later is a behaviour break).
- **Obsolete or preview leftovers:** removed, not shipped.

The review's output is a findings list, each with the change and its migration line. **The owner approves the list before any change is made**, because it is the last chance to break the API.

### The freeze

- At rc.1, every `PublicAPI.Unshipped.txt` entry moves to `PublicAPI.Shipped.txt`.
- From then on, new public API goes to `Unshipped` as usual (additive changes are allowed in minors) and moves to `Shipped` at each release.
- Package validation (`EnablePackageValidation` with `PackageValidationBaselineVersion` = `1.0.0`) is turned on once 1.0.0 is on nuget.org, so CI fails a binary or source break against it. Until 1.0.0 exists, the PublicAPI analyzer's removal diagnostic (RS0017) on `Shipped` entries is the guard, and it is an error.

## 2. Stored-data compatibility

### What is stored

| Format | Where | Owner |
|---|---|---|
| Chunk and manifest records: field names and types, key derivation, metadata encoding (`StoredValues`), partition encoding, hashes | any vector store | Core |
| Chunking and embedding-text inputs to `ChunkingHash` (chunker `Version`, `EmbeddingText.FormatVersion`) | in the records | Core, chunkers |
| sqlite-vec / FTS5 tables | SQLite file | VectorData.Sqlite |
| Keyword index documents | Lucene directory | Keyword.Lucene (preview: exempt) |
| Job tables, job JSON (metadata, scope, result), document keys | SQLite, PostgreSQL, SQL Server | Hosting and its stores |

### Versioning

- **Vector records:** chunk and manifest records gain an integer `FormatVersion` (1 at rc.1). Reading a record with a higher version throws `RagFormatException` naming both versions ("written by a newer RagDotNet; update the package"). A lower version is migrated on read; there are none at 1.0.
- **Job tables:** the control row gains `schema_version` (1). `InitializeAsync` refuses a higher version with the same message and migrates a lower one in its locked transaction.
- **SQLite vector store:** its schema records a version in a table of its own; same rules.
- **Chunking stability:** a chunker's output for its `Version` stays the same within 1.x. A change that alters chunks bumps the chunker's `Version` (documents re-chunk on their next ingest, as today) and is called out in the release notes. Old chunks stay readable and searchable meanwhile.

### The check

A compatibility harness proves the promise with real released packages, not fixtures we could accidentally regenerate:

- `eng/compat/writer`: a small app that references the **published** RagDotNet packages at a pinned version (first `1.0.0-rc.1`, then `1.0.0` and each later 1.x) and writes a known corpus: documents with metadata of every supported type, partitions, external content, a deleted document; jobs in every state.
- `tests/RagDotNet.CompatTests`: references the current source, reads that data, and checks documents, chunks, metadata types, filters, search results and job statuses.
- Stores covered: SQLite vector store and SQLite jobs (every CI run, no Docker), PostgreSQL and SQL Server (vectors and jobs, in the store job's containers). Qdrant, Redis and InMemory share Core's record format, which the SQL stores already exercise.
- The pinned writer versions only grow: every released 1.x version stays in the list.

## 3. Release

1. **rc.1** after the review's changes, the format versions and the harness: API frozen, migration note from preview.8, `docs/compatibility.md`, README's preview banner replaced by a release-candidate note.
2. **Feedback period:** at least two weeks. Fixes only; an API change found necessary in this window is the only reason for an rc.2.
3. **1.0.0** from the rc's API; README states 1.0 and links the compatibility policy; package validation baseline is set to 1.0.0.

## Builder's calls

- `RagFormatException` (new, in Core, derives from `InvalidOperationException`) for format-version refusals, so apps can catch it.
- Package validation waits for 1.0.0 on nuget.org, because a baseline must be a published package.
- The compat writer pins published packages rather than building old commits, so it tests exactly what users installed.
- The feedback period's length (two weeks) is a minimum, not a date.
