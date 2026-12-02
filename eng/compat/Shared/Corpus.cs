// The compatibility corpus, shared by the writer (eng/compat/Writer, built against published RagDotNet packages) and
// RagDotNet.CompatTests (built from the current source). It uses only the public 1.x API, so the writer compiles against
// every 1.x release.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using RagDotNet.Configuration;
using RagDotNet.Content;

namespace RagDotNet.Compat;

/// <summary>A document of the corpus. The writer fills <see cref="ChunkCount"/> with what the ingest reported.</summary>
internal sealed record CorpusDocument(
    string Collection,
    string Id,
    string? Tenant,
    string Text,
    bool Deleted,
    int ChunkCount,
    string? Category,
    int? Year,
    long? Size,
    bool? Published,
    DateTimeOffset? Date,
    string[]? Tags);

/// <summary>A job the writer left in the job store, and the state it left it in.</summary>
internal sealed record CorpusJob(string JobId, string DocumentId, string State, string? Tenant);

/// <summary>What the writer wrote: <c>corpus.json</c>, next to the data.</summary>
internal sealed record CorpusManifest(string WriterVersion, string Store, IReadOnlyList<CorpusDocument> Documents, IReadOnlyList<CorpusJob> Jobs);

internal static class Corpus
{
    public const int Dimensions = 64;
    public const string ModelId = "compat-hash-v1";
    public const string ChunksCollection = "compat";
    public const string ExternalCollection = "compat_external";
    public const string JobsCollection = "compat_jobs";
    public const string ManifestFile = "corpus.json";
    public const string ContentFile = "content.json";
    public const string Tenant = "tenant";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>
    /// The options every collection of the corpus uses: one partition key and a field of every metadata type. SQL Server needs
    /// Guid keys and cosine distance (docs/vector-stores.md).
    /// </summary>
    public static void Configure(RagOptions o, string collection, string store)
    {
        o.CollectionName = collection;
        if (store == "sqlserver")
        {
            o.KeyType = RagDotNet.Storage.RagKeyType.Guid;
            o.DistanceFunction = Microsoft.Extensions.VectorData.DistanceFunction.CosineDistance;
        }
        o.EmbeddingDimensions = Dimensions;
        o.EmbeddingModelId = ModelId;
        o.Metadata
            .Add<string>(Tenant)
            .Add<string>("category")
            .Add<int>("year")
            .Add<long>("size")
            .Add<bool>("published")
            .Add<DateTimeOffset>("date")
            .Add<string[]>("tags");
        o.PartitionKeys.Add(Tenant);
    }

    /// <summary>The documents, before ingest.</summary>
    public static IReadOnlyList<CorpusDocument> Documents() =>
    [
        // The common area, with text outside ASCII, a date with an offset and sub-millisecond digits, and a size beyond int.
        new(ChunksCollection, "handbook", null,
            "# Handbook\n\n## Leave\n\nYou get 25 days of leave a year. Ask your manager first.\n\n## Café\n\nThe café serves crème brûlée, naïve 日本語 text and 🙂 on Fridays.\n",
            false, 0, "hr", 2024, 1_000_000_000_000L, true, new DateTimeOffset(2024, 3, 1, 9, 30, 15, TimeSpan.FromHours(2)).AddTicks(1234560), ["policy", "leave"]),

        // Tenant acme: a date before 1970, and a long document that splits into several chunks.
        new(ChunksCollection, "acme-pricing", "acme",
            "# Pricing\n\nThe acme price list: widgets cost 4 euros, gadgets cost 9 euros. Volume discounts start at 100 units.\n",
            false, 0, "sales", 2025, 42L, false, new DateTimeOffset(1969, 7, 20, 20, 17, 40, TimeSpan.Zero), ["pricing"]),
        new(ChunksCollection, "acme-onboarding", "acme", LongText(),
            false, 0, "hr", 2025, 7L, true, new DateTimeOffset(2025, 1, 6, 8, 0, 0, TimeSpan.Zero), ["onboarding", "policy"]),
        new(ChunksCollection, "acme-obsolete", "acme",
            "# Obsolete\n\nThis acme document was deleted after ingest and must not come back.\n",
            true, 0, "sales", 2023, 1L, false, new DateTimeOffset(2023, 5, 5, 0, 0, 0, TimeSpan.Zero), ["old"]),

        // Tenant globex: a negative size and an empty array; then a document that sets no field but the partition.
        new(ChunksCollection, "globex-roadmap", "globex",
            "# Roadmap\n\nThe globex roadmap ships the rocket in spring and the satellite in autumn.\n",
            false, 0, "product", 2026, -5L, false, new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.FromHours(-5)), []),
        new(ChunksCollection, "globex-notes", "globex",
            "# Notes\n\nLoose globex meeting notes about the satellite budget.\n",
            false, 0, null, null, null, null, null, null),

        // External content: the vector store keeps no text; the content store does.
        new(ExternalCollection, "external-manual", null,
            "# Manual\n\nThe external manual explains how to calibrate the telescope mirror.\n",
            false, 0, "manual", 2024, 3L, true, new DateTimeOffset(2024, 11, 11, 11, 11, 11, TimeSpan.Zero), ["telescope"]),
    ];

    /// <summary>A document's metadata as ingested: the fields it sets, nothing for the ones it omits.</summary>
    public static Dictionary<string, object?> Metadata(CorpusDocument d)
    {
        var m = new Dictionary<string, object?>();
        if (d.Tenant is not null) m[Tenant] = d.Tenant;
        if (d.Category is not null) m["category"] = d.Category;
        if (d.Year is { } year) m["year"] = year;
        if (d.Size is { } size) m["size"] = size;
        if (d.Published is { } published) m["published"] = published;
        if (d.Date is { } date) m["date"] = date;
        if (d.Tags is not null) m["tags"] = d.Tags;
        return m;
    }

    /// <summary>A document's partition: empty for the common area.</summary>
    public static Dictionary<string, string> Partition(string? tenant) =>
        tenant is null ? [] : new() { [Tenant] = tenant };

    private static string LongText()
    {
        var text = new StringBuilder("# Onboarding\n\n");
        for (var section = 1; section <= 12; section++)
        {
            text.Append("## Week ").Append(section).Append("\n\n");
            for (var paragraph = 1; paragraph <= 4; paragraph++)
            {
                text.Append("In week ").Append(section).Append(", step ").Append(paragraph)
                    .Append(", the new acme colleague meets the team, reads the handbook, sets up the laptop, learns the build, ")
                    .Append("pairs with a mentor on a small change, writes down every question, and reviews what went well and what did not. ")
                    .Append("The mentor answers the questions, explains the release process and the on-call rota, and checks in at the end of the day.\n\n");
            }
        }

        return text.ToString();
    }
}

/// <summary>A deterministic embedding: a bag of hashed words, normalized. Reports <see cref="Corpus.ModelId"/>.</summary>
internal sealed class HashEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly EmbeddingGeneratorMetadata _metadata = new("compat", null, Corpus.ModelId, Corpus.Dimensions);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values) result.Add(new Embedding<float>(Embed(value)));
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(_metadata) ? _metadata
        : serviceKey is null && serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    private static float[] Embed(string text)
    {
        var vector = new float[Corpus.Dimensions];
        vector[0] = 1f; // never a zero vector
        foreach (var token in text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var hash = 2166136261u;
            foreach (var b in Encoding.UTF8.GetBytes(token.Trim('.', ',', ':', ';', '#', '"'))) hash = (hash ^ b) * 16777619u;
            vector[1 + (hash % (uint)(Corpus.Dimensions - 1))] += 1f;
        }

        var norm = Math.Sqrt(vector.Sum(x => (double)x * x));
        for (var i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
        return vector;
    }
}

/// <summary>An app's content store for External content storage: chunk texts in a JSON file, keyed by chunk key.</summary>
internal sealed class FileContentStore(string path) : IChunkContentStore
{
    private readonly Dictionary<string, string> _texts = File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []
        : [];

    public Task UpsertAsync(IReadOnlyList<ChunkContent> chunks, CancellationToken cancellationToken)
    {
        foreach (var chunk in chunks) _texts[chunk.ChunkKey] = chunk.Text;
        Save();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> GetAsync(IReadOnlyList<string> chunkKeys, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(
            chunkKeys.Where(_texts.ContainsKey).ToDictionary(k => k, k => _texts[k]));

    public Task DeleteAsync(IReadOnlyList<string> chunkKeys, CancellationToken cancellationToken)
    {
        foreach (var key in chunkKeys) _texts.Remove(key);
        Save();
        return Task.CompletedTask;
    }

    private void Save() => File.WriteAllText(path, JsonSerializer.Serialize(_texts));
}
