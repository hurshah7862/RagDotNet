using Microsoft.Extensions.VectorData;
using RagDotNet.Configuration;
using RagDotNet.Core.Tests.Fakes;
using RagDotNet.Storage;

namespace RagDotNet.Core.Tests;

/// <summary>Stored records carry a format version; a newer one than this build knows is refused, never misread.</summary>
public class RecordFormatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly RagOptions Raw = new() { EmbeddingDimensions = 64 };

    private static async Task<(Pipeline.IRagPipeline Pipeline, VectorStoreCollection<object, Dictionary<string, object?>> Chunks, VectorStoreCollection<object, Dictionary<string, object?>> Manifests)> IngestedAsync()
    {
        var (pipeline, _, _, _, store) = TestRag.Create();
        await pipeline.IngestAsync(TestRag.Md("d1", "# Leave\n\nalpha beta gamma"), cancellationToken: Ct);
        return (pipeline,
            store.GetDynamicCollection("test", RecordDefinitions.Chunks(Raw)),
            store.GetDynamicCollection("test_documents", RecordDefinitions.Manifests(Raw)));
    }

    private static async Task SetVersionAsync(VectorStoreCollection<object, Dictionary<string, object?>> collection, string key, int version)
    {
        var record = await collection.GetAsync(key, new RecordRetrievalOptions { IncludeVectors = true }, Ct);
        Assert.NotNull(record);
        record["FormatVersion"] = version;
        await collection.UpsertAsync(record, Ct);
    }

    [Fact]
    public async Task Records_are_written_with_the_current_format_version()
    {
        var (_, chunks, manifests) = await IngestedAsync();

        Assert.Equal(1, (await chunks.GetAsync("d1:0", cancellationToken: Ct))!["FormatVersion"]);
        Assert.Equal(1, (await manifests.GetAsync("d1", cancellationToken: Ct))!["FormatVersion"]);
    }

    [Fact]
    public async Task Reading_a_newer_manifest_throws_RagFormatException()
    {
        var (pipeline, _, manifests) = await IngestedAsync();
        await SetVersionAsync(manifests, "d1", 2);

        var e = await Assert.ThrowsAsync<RagFormatException>(() => pipeline.IngestAsync(TestRag.Md("d1", "# Leave\n\nalpha beta gamma"), cancellationToken: Ct));

        Assert.Equal(2, e.Found);
        Assert.Equal(1, e.Known);
        Assert.Contains("newer version of RagDotNet (format 2; this version reads up to 1)", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reading_a_newer_chunk_from_search_throws_RagFormatException()
    {
        var (pipeline, chunks, _) = await IngestedAsync();
        await SetVersionAsync(chunks, "d1:0", 2);

        await Assert.ThrowsAsync<RagFormatException>(() => pipeline.RetrieveAsync("alpha", cancellationToken: Ct));
    }

    [Fact]
    public async Task Records_of_an_older_format_are_read()
    {
        var (pipeline, chunks, manifests) = await IngestedAsync();
        await SetVersionAsync(chunks, "d1:0", 0);
        await SetVersionAsync(manifests, "d1", 0);

        var hit = Assert.Single(await pipeline.RetrieveAsync("alpha", cancellationToken: Ct));
        Assert.Equal("d1", hit.DocumentId);
        Assert.Equal(Ingestion.IngestStatus.Unchanged, (await pipeline.IngestAsync(TestRag.Md("d1", "# Leave\n\nalpha beta gamma"), cancellationToken: Ct)).Status);
    }
}
