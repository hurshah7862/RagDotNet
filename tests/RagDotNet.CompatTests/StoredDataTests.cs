using System.Text;
using System.Text.Json;
using CommunityToolkit.VectorData.PgVector;
using CommunityToolkit.VectorData.SqlServer;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.VectorData;
using RagDotNet.Access;
using RagDotNet.Compat;
using RagDotNet.Configuration;
using RagDotNet.Content;
using RagDotNet.Documents;
using RagDotNet.Filtering;
using RagDotNet.Hosting;
using RagDotNet.Ingestion;
using RagDotNet.Pipeline;
using RagDotNet.Retrieval;
using RagDotNet.VectorData.Sqlite;

namespace RagDotNet.CompatTests;

/// <summary>
/// Reads the corpus eng/compat/Writer wrote with an older RagDotNet (RAGDOTNET_COMPAT_DIR, plus RAGDOTNET_COMPAT_CONNECTION for
/// PostgreSQL and SQL Server) and checks it against the writer's corpus.json.
/// </summary>
public sealed class StoredDataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir;
    private readonly string? _connection;
    private readonly CorpusManifest _manifest;

    public StoredDataTests()
    {
        var dir = Environment.GetEnvironmentVariable("RAGDOTNET_COMPAT_DIR");
        if (string.IsNullOrEmpty(dir)) Assert.Skip("Set RAGDOTNET_COMPAT_DIR to a folder eng/compat/Writer wrote; eng/compat/run.ps1 does.");
        _dir = dir;
        _connection = Environment.GetEnvironmentVariable("RAGDOTNET_COMPAT_CONNECTION");
        _manifest = JsonSerializer.Deserialize<CorpusManifest>(File.ReadAllText(Path.Combine(dir, Corpus.ManifestFile)), Corpus.Json)
            ?? throw new InvalidOperationException("corpus.json is empty.");
        TestContext.Current.SendDiagnosticMessage($"Reading the {_manifest.Store} corpus written by RagDotNet {_manifest.WriterVersion}");
    }

    private IEnumerable<CorpusDocument> Live(string collection) =>
        _manifest.Documents.Where(d => d.Collection == collection && !d.Deleted);

    [Fact]
    public async Task Stats_count_each_partitions_documents_and_chunks()
    {
        var (_, admin) = Chunks();
        var stats = await admin.GetStatsAsync(Ct);

        var expected = Live(Corpus.ChunksCollection)
            .GroupBy(d => d.Tenant ?? "")
            .ToDictionary(g => g.Key, g => (Documents: g.Count(), Chunks: g.Sum(d => d.ChunkCount)));
        var actual = stats.Partitions.ToDictionary(
            p => p.Partition.TryGetValue(Corpus.Tenant, out var tenant) ? tenant : "",
            p => (Documents: p.DocumentCount, Chunks: p.ChunkCount));
        Assert.Equal(expected.OrderBy(e => e.Key), actual.OrderBy(a => a.Key));
        Assert.Equal(new[] { Corpus.ModelId }, stats.EmbeddingModelIds);
    }

    [Fact]
    public async Task Every_document_reads_back_with_its_chunks_text_and_metadata()
    {
        var (rag, _) = Chunks();
        foreach (var doc in Live(Corpus.ChunksCollection))
        {
            var chunks = await ChunksOf(rag, doc.Id);
            Assert.Equal(doc.ChunkCount, chunks.Count);
            Assert.Equal(Enumerable.Range(0, doc.ChunkCount), chunks.Select(c => c.ChunkIndex).Order());
            Assert.Contains(Opening(doc), Normalize(chunks.Single(c => c.ChunkIndex == 0).Text), StringComparison.Ordinal);
            foreach (var chunk in chunks) AssertMetadata(doc, chunk.Metadata);
        }
    }

    [Fact]
    public async Task Text_outside_ascii_reads_back_unchanged()
    {
        var (rag, _) = Chunks();
        var text = string.Join(' ', (await ChunksOf(rag, "handbook")).Select(c => c.Text));
        Assert.Contains("crème brûlée", text, StringComparison.Ordinal);
        Assert.Contains("naïve 日本語", text, StringComparison.Ordinal);
        Assert.Contains("🙂", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deleted_document_stays_deleted()
    {
        var (rag, _) = Chunks();
        foreach (var doc in _manifest.Documents.Where(d => d.Deleted))
            Assert.Empty(await ChunksOf(rag, doc.Id));
    }

    [Fact]
    public async Task A_filter_on_each_metadata_type_finds_the_documents_that_match()
    {
        var (rag, _) = Chunks();
        var pricing = _manifest.Documents.Single(d => d.Id == "acme-pricing");
        var handbook = _manifest.Documents.Single(d => d.Id == "handbook");
        (RagFilter Filter, Func<CorpusDocument, bool> Matches)[] cases =
        [
            (RagFilter.Eq(Corpus.Tenant, "globex"), d => d.Tenant == "globex"),
            (RagFilter.Eq("category", "hr"), d => d.Category == "hr"),
            (RagFilter.Eq("year", 2025), d => d.Year == 2025),
            (RagFilter.Eq("size", handbook.Size!.Value), d => d.Size == handbook.Size),
            (RagFilter.Eq("size", -5L), d => d.Size == -5L),
            (RagFilter.Eq("published", true), d => d.Published == true),
            (RagFilter.Eq("date", pricing.Date!.Value), d => d.Date == pricing.Date),
            (RagFilter.Eq("date", handbook.Date!.Value), d => d.Date == handbook.Date),
            (RagFilter.Contains("tags", "policy"), d => d.Tags?.Contains("policy") == true),
        ];

        foreach (var (filter, matches) in cases)
        {
            var hits = await rag.RetrieveAsync("the", new RetrievalOptions { TopK = 100, Filter = filter, Hybrid = HybridMode.Off }, Ct);
            var expected = Live(Corpus.ChunksCollection).Where(matches).Select(d => d.Id).Order();
            Assert.Equal(expected, hits.Select(h => h.DocumentId).Distinct().Order());
        }
    }

    [Fact]
    public async Task A_tenant_sees_its_own_partition_and_the_common_area()
    {
        var (_, admin) = Chunks();
        var acme = admin.ForScope(new AccessScope(Corpus.Partition("acme")));

        var withCommon = await acme.RetrieveAsync("the", new RetrievalOptions { TopK = 100, Hybrid = HybridMode.Off }, Ct);
        var expected = Live(Corpus.ChunksCollection).Where(d => d.Tenant is "acme" or null).Select(d => d.Id).Order();
        Assert.Equal(expected, withCommon.Select(h => h.DocumentId).Distinct().Order());

        var ownOnly = await acme.RetrieveAsync("the", new RetrievalOptions { TopK = 100, IncludeCommon = false, Hybrid = HybridMode.Off }, Ct);
        Assert.Equal(
            Live(Corpus.ChunksCollection).Where(d => d.Tenant == "acme").Select(d => d.Id).Order(),
            ownOnly.Select(h => h.DocumentId).Distinct().Order());
    }

    [Theory]
    [InlineData(HybridMode.Off)]
    [InlineData(HybridMode.Auto)]
    public async Task Search_ranks_the_matching_document_first(HybridMode hybrid)
    {
        var (rag, _) = Chunks();
        var options = new RetrievalOptions { TopK = 3, Hybrid = hybrid };
        Assert.Equal("acme-pricing", (await rag.RetrieveAsync("widgets gadgets price list", options, Ct))[0].DocumentId);
        Assert.Equal("globex-roadmap", (await rag.RetrieveAsync("roadmap rocket satellite spring autumn", options, Ct))[0].DocumentId);
    }

    [Fact]
    public async Task Ingesting_the_same_documents_again_changes_nothing()
    {
        var (rag, _) = Chunks();
        foreach (var doc in Live(Corpus.ChunksCollection))
            Assert.Equal(IngestStatus.Unchanged, (await rag.IngestAsync(Source(doc), cancellationToken: Ct)).Status);

        var external = External();
        foreach (var doc in Live(Corpus.ExternalCollection))
            Assert.Equal(IngestStatus.Unchanged, (await external.IngestAsync(Source(doc), cancellationToken: Ct)).Status);
    }

    [Fact]
    public async Task External_content_reads_back_from_the_content_store()
    {
        var rag = External();
        foreach (var doc in Live(Corpus.ExternalCollection))
        {
            var chunks = await ChunksOf(rag, doc.Id);
            Assert.Equal(doc.ChunkCount, chunks.Count);
            Assert.Contains(Opening(doc), Normalize(chunks.Single(c => c.ChunkIndex == 0).Text), StringComparison.Ordinal);
            foreach (var chunk in chunks) AssertMetadata(doc, chunk.Metadata);
        }
    }

    [Fact]
    public async Task Jobs_keep_their_states_and_a_queued_job_runs()
    {
        using var host = JobsHost();
        var queue = host.Services.GetRequiredService<IIngestionJobQueue>();

        foreach (var job in _manifest.Jobs)
        {
            var status = await queue.GetStatusAsync(job.JobId, Ct);
            Assert.NotNull(status);
            Assert.Equal(job.DocumentId, status.DocumentId);
            Assert.Equal(job.State, status.State.ToString());
            switch (status.State)
            {
                case IngestionJobState.Succeeded:
                    Assert.Equal(IngestStatus.Created, status.Result?.Status);
                    Assert.True(status.Result?.ChunkCount > 0);
                    break;
                case IngestionJobState.Failed:
                    Assert.False(string.IsNullOrEmpty(status.Error));
                    break;
                case IngestionJobState.Running:
                    Assert.Equal(1, status.Attempts);
                    break;
            }
        }

        // The queued job, enqueued by the writer under acme's scope, runs on this version: its content, metadata and scope all read back.
        var queued = _manifest.Jobs.Single(j => j.State == nameof(IngestionJobState.Queued));
        await host.StartAsync(Ct);
        try
        {
            await queue.ResumeAsync(Ct);
            IngestionJobStatus? status = null;
            for (var deadline = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < deadline; await Task.Delay(100, Ct))
            {
                status = await queue.GetStatusAsync(queued.JobId, Ct);
                if (status?.State is IngestionJobState.Succeeded or IngestionJobState.Failed or IngestionJobState.Cancelled) break;
            }

            Assert.True(status?.State == IngestionJobState.Succeeded, $"The queued job ended {status?.State}: {status?.Error}");

            var admin = host.Services.GetRequiredService<IRagAdmin>();
            var chunks = await ChunksOf(admin.ForScope(new AccessScope(Corpus.Partition(queued.Tenant!), null, RagPermissions.All)), queued.DocumentId, includeCommon: false);
            Assert.NotEmpty(chunks);
            var onboarding = _manifest.Documents.Single(d => d.Id == "acme-onboarding");
            foreach (var chunk in chunks) AssertMetadata(onboarding, chunk.Metadata);

            // The running job's lease is still live, so nothing else claimed it.
            var running = _manifest.Jobs.Single(j => j.State == nameof(IngestionJobState.Running));
            Assert.Equal(IngestionJobState.Running, (await queue.GetStatusAsync(running.JobId, Ct))?.State);
        }
        finally
        {
            await host.StopAsync(Ct);
        }
    }

    private (IRagPipeline Rag, IRagAdmin Admin) Chunks()
    {
        var builder = new RagPipelineBuilder()
            .UseEmbeddingGenerator(new HashEmbeddingGenerator())
            .UseVectorStore(OpenVectorStore(), Corpus.ChunksCollection, Corpus.Dimensions)
            .Configure(o => Corpus.Configure(o, Corpus.ChunksCollection, _manifest.Store));
        return (builder.Build(), builder.BuildAdmin());
    }

    private IRagPipeline External() =>
        new RagPipelineBuilder()
            .UseEmbeddingGenerator(new HashEmbeddingGenerator())
            .UseVectorStore(OpenVectorStore(), Corpus.ExternalCollection, Corpus.Dimensions)
            .UseContentStore(new FileContentStore(Path.Combine(_dir, Corpus.ContentFile)))
            .Configure(o =>
            {
                Corpus.Configure(o, Corpus.ExternalCollection, _manifest.Store);
                o.ContentStorage = ContentStorageMode.External;
            })
            .Build();

    private IHost JobsHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HashEmbeddingGenerator());
        builder.Services.AddSingleton(OpenVectorStore());
        var rag = builder.Services.AddRag(o => Corpus.Configure(o, Corpus.JobsCollection, _manifest.Store))
            .AddIngestionQueue(o => o.PollInterval = TimeSpan.FromMilliseconds(100));
        _ = _manifest.Store switch
        {
            "sqlite" => rag.UseSqliteIngestionJobStore($"Data Source={Path.Combine(_dir, "jobs.db")};Pooling=False"),
            "postgres" => rag.UsePostgreSqlIngestionJobStore(Connection()),
            _ => rag.UseSqlServerIngestionJobStore(Connection()),
        };
        return builder.Build();
    }

    private VectorStore OpenVectorStore() => _manifest.Store switch
    {
        "sqlite" => new SqliteVectorStore($"Data Source={Path.Combine(_dir, "rag.db")};Pooling=False"),
        "postgres" => new PostgresVectorStore(Connection()),
        _ => new SqlServerVectorStore(Connection()),
    };

    private string Connection() =>
        _connection ?? throw new InvalidOperationException($"Set RAGDOTNET_COMPAT_CONNECTION for the {_manifest.Store} corpus.");

    private static async Task<IReadOnlyList<RetrievedChunk>> ChunksOf(IRagPipeline rag, string documentId, bool includeCommon = true) =>
        await rag.RetrieveAsync("the", new RetrievalOptions { TopK = 100, Filter = RagFilter.Eq("DocumentId", documentId), IncludeCommon = includeCommon, Hybrid = HybridMode.Off }, Ct);

    private static void AssertMetadata(CorpusDocument doc, IReadOnlyDictionary<string, object?> actual)
    {
        var expected = Corpus.Metadata(doc);
        foreach (var field in new[] { Corpus.Tenant, "category", "year", "size", "published", "date", "tags" })
        {
            var value = actual.GetValueOrDefault(field);
            if (!expected.TryGetValue(field, out var want))
            {
                // Ingest stores an omitted array as empty, so a Contains filter never meets null.
                if (field == "tags") Assert.True(value is string[] { Length: 0 }, $"{doc.Id}.{field}: expected an empty array, got {value}");
                else Assert.True(value is null, $"{doc.Id}.{field}: expected no value, got {value}");
                continue;
            }

            if (value is null) Assert.Fail($"{doc.Id}.{field}: missing");
            Assert.True(want!.GetType() == value.GetType(), $"{doc.Id}.{field}: {value.GetType()}, expected {want.GetType()}");
            switch (want)
            {
                case string[] tags:
                    Assert.Equal(tags, (string[])value);
                    break;
                case DateTimeOffset date:
                    Assert.Equal(date.UtcDateTime, ((DateTimeOffset)value).UtcDateTime);
                    Assert.Equal(TimeSpan.Zero, ((DateTimeOffset)value).Offset);
                    break;
                default:
                    Assert.Equal(want, value);
                    break;
            }
        }
    }

    private static DocumentSource Source(CorpusDocument doc) =>
        new(doc.Id, new MemoryStream(Encoding.UTF8.GetBytes(doc.Text)), doc.Id + ".md", "text/markdown") { Metadata = Corpus.Metadata(doc) };

    // The first words of the first paragraph, which the first chunk holds; whitespace collapsed, since chunking may re-wrap.
    private static string Opening(CorpusDocument doc) =>
        string.Join(' ', Normalize(doc.Text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).First(p => !p.StartsWith('#'))).Split(' ').Take(8));

    private static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
