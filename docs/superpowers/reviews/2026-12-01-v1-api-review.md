# RagDotNet 1.0 API review

Task 1 of `docs/superpowers/plans/2026-12-01-ragdotnet-v1-release.md`. Every `PublicAPI.Unshipped.txt` entry of the 13 packages (about 1,300) was checked against the spec's checklist (section 1), with the types behind them read where the entry alone did not settle it.

**The owner approves, edits or rejects each Break and Internalize finding.** Keep findings need no decision; they become rules in `docs/compatibility.md`.

**Approved by the owner on 2026-12-01: all of B1–B5 and I1.** Two notes from applying them (Task 2):

- **B2 needed no change.** `RagFilter` already has a `private protected` parameterless constructor. The `RagFilter.RagFilter(RagFilter! original)` entry is the record's compiler-generated copy constructor, which must stay protected and lets a derived type chain only from an existing filter instance.
- **B4 adds one parameter.** `DocumentSource.FromFile` is a factory, and an init-only `Title` can only be set in an object initializer after `new`. Without the change, file sources would lose their title, so `FromFile` gains an optional `title` parameter: `FromFile(path, documentId = null, title = null)`.

Overall: the API is in good shape. There are few breaks, and each one is small. The main risks for 1.x are not names but how types can grow, and the Keep rules below handle those without changing code.

## Break

| # | Package | Entries | Change | Why | Migration |
|---|---|---|---|---|---|
| B1 | Hosting, Hosting.Sqlite, Hosting.PostgreSql, Hosting.SqlServer, DataIngestion | `IngestionQueueBuilderExtensions`, `IngestionJobStoreBuilderExtensions`, `SqliteIngestionJobStoreBuilderExtensions`, `PostgreSqlIngestionJobStoreBuilderExtensions`, `SqlServerIngestionJobStoreBuilderExtensions` (all in `RagDotNet.Hosting`), `DataIngestionBuilderExtensions` (in `RagDotNet.DataIngestion`) | Move these classes to `Microsoft.Extensions.DependencyInjection` | Every other `IRagBuilder` extension (`AddRag`, the readers, OCR, Lucene, rerankers) is in that namespace, so `services.AddRag(...)` chains need no extra `using`. These six are the exceptions | Source-compatible for nearly every app: the methods are called as extensions, and `Microsoft.Extensions.DependencyInjection` is already imported (ASP.NET Core and Worker templates import it implicitly). Only code that names the class needs `using Microsoft.Extensions.DependencyInjection;`. Recompile against rc.1 |
| B2 | Core | `RagFilter` (abstract record) | Add a `private protected RagFilter()` constructor, so only RagDotNet can define filter kinds | Today an app can subclass `RagFilter`, and every store's translator would reject the subclass at query time. Closing the set lets 1.x add filter kinds (such as range filters) without breaking anyone's subclass | None for apps that build filters with `RagFilter.Eq`, `.In`, `.And` and the others. A custom `RagFilter` subclass must become a combination of the built-in filters |
| B3 | Core | `DefaultRagPromptBuilder.NotAnsweredText`, `RagSearchTool.NoResultsText` (both `const string`) | Make them `static string { get; }` | A `const` is copied into the caller at compile time. If 1.x tunes the prompt text, compiled apps would keep comparing against the old text, and `IsUnanswered`-style checks would silently stop matching | Recompile. Code that used them in a `switch` case or attribute (needs a constant) compares with `==` instead |
| B4 | Core | `DocumentSource.Title { get; set; }` | Make it `{ get; init; }` | It is the only settable property on an otherwise immutable input type. `Metadata` is already `init` | `source.Title = x` after construction becomes `new DocumentSource(...) { Title = x }` |
| B5 | Core | `IChunkContentStore.GetAsync` / `UpsertAsync` / `DeleteAsync`, the same on `InMemoryChunkContentStore` | Rename parameter `ct` to `cancellationToken` | Every other API names it `cancellationToken` | Only callers passing it by name (`ct: token`) change. Implementations may keep any parameter name |

## Internalize

| # | Package | Entries | Change | Why | Migration |
|---|---|---|---|---|---|
| I1 | Core | `RagDotNet.Storage.ChunkKeys` (`Chunk`, `Document`, `Partition`, `ToGuid`) | Make it internal | No package, sample or doc uses it outside Core. Keeping it public would freeze the record-key derivation as API on top of being a stored format. Keys still reach apps as values (`RetrievedChunk.ChunkKey`, `ChunkContent.ChunkKey`, `KeywordChunk.Partition`) | Code that computed keys to read records directly from the vector store should use `RetrieveAsync` or the `ChunkKey` values RagDotNet returns. If an app needs this, say so in the rc.1 feedback and it can be made public again (additive) |

## Keep (become rules in `docs/compatibility.md`)

| # | Entries | Finding | Rule |
|---|---|---|---|
| K1 | 35 positional records (`RetrievedChunk`, `RagAnswer`, `IngestResult`, `IngestionJobStatus`, `Citation`, `DocumentBlock`, `AccessScope`, ...) | A positional record's primary constructor and `Deconstruct` can't gain parameters without breaking callers. But a record can still gain init-only properties outside the parameter list, compatibly | In 1.x, these records gain fields only as init-only properties. Their primary constructors and `Deconstruct` are frozen |
| K2 | Interfaces RagDotNet implements: `IRagPipeline`, `IRagAdmin`, `IRagBuilder`, `IIngestionQueue` | Apps call these and may mock them in tests | They may gain members in a minor version. Mocks may need updating; implementing them in production code is not supported |
| K3 | Interfaces apps implement: `IDocumentReader`, `IChunker`, `IReranker`, `IQueryTransformer`, `IRagPromptBuilder`, `IKeywordIndex`, `IChunkContentStore`, `IAccessScope`, `IOcrProvider`, `IDocumentOcrProvider`, `IPageRenderer`, `IIngestionJobQueue`, `IIngestionJobStore` | Adding a member breaks every implementation | They gain members only with a default implementation (net8.0 and net10.0 support default interface members), so implementations keep compiling |
| K4 | `Task` and `ValueTask` mixed across interfaces (`IKeywordIndex` uses `Task`, `IIngestionJobStore` uses `ValueTask`) | Inconsistent, but each choice is reasonable for its call rate | Kept. Changing them would break every implementation for no user-visible gain |
| K5 | Dependency types in the public API: `Microsoft.ML.Tokenizers.Tokenizer` 2.0.1, Microsoft.Extensions.AI 10.11.0 types, Microsoft.Extensions.VectorData 10.8.2 types, Microsoft.Extensions.DataIngestion (preview package only) | All stable releases except DataIngestion, which is exempt | A 1.x minor may require newer *minor or patch* versions of these. A dependency's major version bump that changes these types comes only with a RagDotNet major |
| K6 | Persisted enum values and names: `IngestionJobState` (stored as int), `ContentStorageMode` (stored as name), `RagKeyType`, `BlockKind` | They are part of stored data | Frozen as storage formats under the data promise. New values may be added; existing ones never change |
| K7 | Option defaults (`RagOptions`, `ChunkingOptions`, `RetrievalOptions`, `OcrOptions`, `LlmRerankerOptions`, `IngestionQueueOptions`) | All reviewed; none to change. `KeyType = String` and `DistanceFunction = CosineSimilarity` need overriding for SQL Server, which is documented, and changing them would break existing collections | Defaults are part of 1.x behaviour. A changed default needs a major, unless it only affects new collections and the release notes say so |
| K8 | DI options are classes with `set` (`RagOptions`, `OcrOptions`, `LlmRerankerOptions`, `IngestionQueueOptions`, `TesseractOcrOptions`, `LuceneKeywordIndexOptions`, `SqliteVectorStoreOptions`); per-call options are records with `init` (`RetrievalOptions`, `AskOptions`, `IngestOptions`, `ChunkingOptions`) | Consistent with the options pattern | Kept |
| K9 | `RagJson`, `AccessScopeJsonConverter`, `RagFilterJsonConverter`, `IngestionJobRunner` | Documented in `docs/hosting.md` for apps that write their own durable queue. `RagJson.Options` is already read-only | Kept. Their JSON is a stored format (job tables) under the data promise |
| K10 | Exception constructors (`HybridSearchUnavailableException(string)`, `DocumentReadException(fileName, reason, inner)`, ...) | Not all have the standard three constructors | Kept. Adding constructors later is additive |
| K11 | Extension class names (`RagHybridBuilderExtensions` holds rerankers and keyword indexes; reader packages have one class per builder) | Inconsistent names, but apps call them as extension methods and almost never name the class | Kept. Renaming would be churn for no gain |
| K12 | The preview packages' API (`RagDotNet.Keyword.Lucene`, `RagDotNet.DataIngestion`) | Reviewed with the rest; B1 applies to DataIngestion's builder extensions | Exempt from both promises, as the spec says. B1 aligns DataIngestion anyway, because its extensions are on `IRagBuilder` |

## What approval means for Task 2

Each approved Break or Internalize finding becomes one commit, with its line in `docs/migrating-to-1.0.md`. Rejected findings move to Keep, with the owner's reason. Task 2 is then mechanical: B1–B5 and I1 touch about 20 public entries in total.
