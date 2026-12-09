# Compatibility

From 1.0.0-rc.1 on, RagDotNet makes two promises for every 1.x release:

1. **API:** nothing public is removed or changed incompatibly. RagDotNet follows [Semantic Versioning](https://semver.org): a minor release (1.1) may add API, a patch release (1.0.1) only fixes bugs, and only a major release (2.0) breaks API.
2. **Stored data:** data written by any 1.x release stays readable by every later 1.x release. You never have to ingest your documents again because you updated RagDotNet.

Both promises cover the 11 stable packages. Coming from a preview, [migrating to 1.0](migrating-to-1.0.md) lists the changes; preview data is not covered and must be ingested again.

## Packages

| Promise | Packages |
|---|---|
| Stable: both promises | `RagDotNet.Core`, `RagDotNet.Readers.Pdf`, `RagDotNet.Readers.Docx`, `RagDotNet.Readers.Html`, `RagDotNet.Readers.Pdf.Rendering`, `RagDotNet.Ocr.Tesseract`, `RagDotNet.VectorData.Sqlite`, `RagDotNet.Hosting`, `RagDotNet.Hosting.Sqlite`, `RagDotNet.Hosting.PostgreSql`, `RagDotNet.Hosting.SqlServer` |
| Preview: neither promise | `RagDotNet.Keyword.Lucene`, `RagDotNet.DataIngestion` |

The two preview packages are built on prereleases (Lucene.NET 4.8 and Microsoft.Extensions.DataIngestion), so they keep a preview label (`1.0.0-preview`). Their API and the Lucene index format may change in a 1.x minor release, and the release notes say what changed and what to do. If the Lucene index format changes, `IRagAdmin.RebuildKeywordIndexAsync` rebuilds the index from the vector store; your documents are not ingested again.

## What counts as public API

The public API is what each stable package lists in its `PublicAPI.Shipped.txt`: its public types and their public and protected members, with their names, parameters, return types, nullability and default parameter values. The build checks every public declaration against those files.

Not part of it:

- Internal types and members, including those a package exposes to its own tests or to the repository's evaluation project with `InternalsVisibleTo`.
- The text of exception messages, log messages and prompts (`DefaultRagPromptBuilder.NotAnsweredText`, for example, is a property so its text can be improved). Catch exceptions by type, not by message.
- The exact scores and the order of equally relevant results that retrieval returns. Better ranking is a fix, not a break.

Behaviour you can rely on: the documented behaviour of each public member, the exceptions it documents, and the defaults of every option. A default does not change within 1.x, because changing it would change what an app does without any change to its code.

## Stored data

Each stored format carries a version. A RagDotNet release reads every version up to its own and upgrades older ones as it reads them. Data written by a **newer** release is refused with an error that says to update the RagDotNet packages; it is never misread or overwritten.

| What is stored | Where | Version |
|---|---|---|
| Chunk and document records: field names and types, keys, metadata values, partitions, hashes | any vector store | `FormatVersion` field on each record; a newer one throws `RagFormatException` when read |
| sqlite-vec and FTS5 tables of `RagDotNet.VectorData.Sqlite` | the SQLite file | `ragdotnet_schema` table; a newer one throws `VectorStoreException` when the store opens the file |
| Durable job tables: jobs, their metadata, access scope and result | SQLite, PostgreSQL, SQL Server | `schema_version` on the queue's control row; a newer one throws `RagFormatException` when the store initializes |
| Lucene keyword index (`RagDotNet.Keyword.Lucene`, preview) | the index directory | not covered; see [Packages](#packages) |

`RagFormatException` is in `RagDotNet.Storage` and derives from `InvalidOperationException`; its `Found` and `Known` properties give both versions.

**Run one version per store.** Several app instances sharing a database or a job store should run the same RagDotNet version. During a rolling update, an instance still on the older version refuses data that a newer instance has already upgraded, rather than writing rows it does not understand. Update every instance, then let the new version write.

### Chunking

A chunker produces the same chunks for the same document and settings throughout 1.x, as long as its `Version` stays the same. When a fix changes the chunks a built-in chunker produces, its `Version` goes up and the release notes say so. Each document is then chunked again the next time it is ingested, as it is when you change a chunking setting ([chunking](chunking.md)). Until then, its existing chunks stay readable and searchable.

The text RagDotNet embeds for a chunk (its heading path and its text) follows the same rule: a change to it changes every document's chunking hash, so documents are embedded again on their next ingest, and the release notes say so.

## Frameworks

Every package targets net8.0 and net10.0, and keeps both for all of 1.x: an app on .NET 8 can take every 1.x update. Removing a target framework is a breaking change, so it waits for 2.0. A minor release may add one.

Microsoft ended support for .NET 8 in November 2026. RagDotNet keeps building and testing on it so that apps still on .NET 8 are not stranded, but security fixes for the runtime itself come only from moving to a supported .NET version.

## How the promises are checked

- **API:** each stable package's public API is recorded in `PublicAPI.Shipped.txt`, and the build fails if a recorded member is removed or changed (`RS0017`) or a new public member is not recorded in `PublicAPI.Unshipped.txt`. From 1.0.0 on, package validation also compares every build with the published 1.0.0 packages, so a binary or source break fails CI.
- **Stored data:** on every CI run, a writer app (`eng/compat/Writer`) installs each released 1.x version from nuget.org and stores a known set of documents and jobs on SQLite, PostgreSQL and SQL Server: metadata of every type, two tenants and the common area, text outside ASCII, a deleted document, external content, and jobs in every state. `tests/RagDotNet.CompatTests` then reads that data with the current code: documents, chunks, metadata and its types, filters, tenant isolation, search, a re-ingest that changes nothing, and job states, including a queued job that must still run. `eng/compat/versions.txt` lists the versions; it only grows. Qdrant, Redis and the in-memory store use the same record format as the SQL stores.
