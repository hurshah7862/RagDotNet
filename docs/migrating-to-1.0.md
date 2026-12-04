# Migrating to 1.0

1.0.0-rc.1 is the last release that breaks the API. These are the changes from 1.0.0-preview.8, by package. Most apps need only a recompile.

## RagDotNet.Hosting, RagDotNet.Hosting.Sqlite, RagDotNet.Hosting.PostgreSql, RagDotNet.Hosting.SqlServer, RagDotNet.DataIngestion

- **Builder extensions moved to `Microsoft.Extensions.DependencyInjection`.** `AddIngestionQueue`, `UseIngestionJobStore`, `UseSqliteIngestionJobStore`, `UsePostgreSqlIngestionJobStore`, `UseSqlServerIngestionJobStore`, `AddDataIngestionReader` and `AddDataIngestionChunker` are now in the same namespace as `AddRag` and every other RagDotNet builder extension. ASP.NET Core and Worker Service projects import that namespace implicitly, so nothing changes there. Elsewhere, if the compiler can't find one of these methods, add `using Microsoft.Extensions.DependencyInjection;`.

## RagDotNet.Core

- **`DefaultRagPromptBuilder.NotAnsweredText` and `RagSearchTool.NoResultsText` are properties, not constants.** A constant's value is copied into your compiled app, so a later 1.x release could not tune the text without your comparisons silently going stale. Recompile. Code that used them where a constant is required (a `switch` case, an attribute) compares with `==` instead.
- **`DocumentSource.Title` is init-only.** Set it when you create the source: `new DocumentSource(id, stream, fileName) { Title = "..." }`, or `DocumentSource.FromFile(path, title: "...")` with the new `title` parameter. Code that assigned `source.Title` afterwards moves the value into one of these.
- **`IChunkContentStore`'s token parameter is named `cancellationToken`** (it was `ct`), like every other RagDotNet API. Only calls that pass it by name (`ct: token`) change; implementations may keep any parameter name.
- **`RagDotNet.Storage.ChunkKeys` is internal.** Record keys are a storage detail. Use the keys RagDotNet returns (`RetrievedChunk.ChunkKey`, `ChunkContent.ChunkKey`) instead of computing them. If your app needs to compute them, say so in the release candidate's feedback.

## Stored data

- **Ingest your documents again into new collections.** Records now carry a format version, so that data written by any 1.x release stays readable by later ones. Collections created by a preview lack the field: on SQLite, PostgreSQL and SQL Server, reading or writing them fails with the store's missing-column error. Delete both collections (the collection name and `<name>_documents`), or point `CollectionName` at a new one, and ingest again from your source documents. `IRagAdmin.ReindexAsync` cannot do this for you, because it reads the existing records. From rc.1 on, an update never requires this ([compatibility](compatibility.md)).
- **Durable job tables upgrade themselves.** Job tables created by 1.0.0-preview.8 (SQLite, PostgreSQL, SQL Server) gain a schema version column the first time a 1.0 instance starts. Queued and finished jobs are kept. On PostgreSQL and SQL Server, the app's database user needs `ALTER` on the queue table for that one start, or add the column yourself: `schema_version integer NOT NULL DEFAULT 1` on `ragdotnet_ingestion_queue`.
