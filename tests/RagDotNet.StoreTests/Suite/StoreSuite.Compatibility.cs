using RagDotNet.Ingestion;
using RagDotNet.Storage;
using RagDotNet.StoreTests.Infrastructure;

namespace RagDotNet.StoreTests.Suite;

public abstract partial class StoreSuite<TFixture>
{
    /// <summary>
    /// A collection a 1.0.0 preview created, opened by this version: what docs/migrating-to-1.0.md (Stored data) tells users.
    /// A store with a fixed schema fails with its own missing-column error, which names the field, and users ingest again
    /// into new collections. Any other store reads the records as format 0, and keeps working.
    /// </summary>
    [Fact]
    public async Task A_preview_collection_behaves_as_documented()
    {
        var preview = Builder(store: new PreviewSchemaStore(Store)).Build();
        await preview.IngestAsync(Md("d1", "alpha beta gamma"), cancellationToken: Ct);

        var rag = Builder().Build();

        if (Fixture.FixedSchema)
        {
            var read = await Assert.ThrowsAnyAsync<Exception>(() => rag.RetrieveAsync("alpha beta gamma", cancellationToken: Ct));
            AssertMissingFormatVersion(read);
            var write = await Assert.ThrowsAnyAsync<Exception>(() => rag.IngestAsync(Md("d2", "delta epsilon"), cancellationToken: Ct));
            AssertMissingFormatVersion(write);
        }
        else
        {
            Assert.Equal("d1", Assert.Single(await rag.RetrieveAsync("alpha beta gamma", cancellationToken: Ct)).DocumentId);
            var r = await rag.IngestAsync(Md("d2", "delta epsilon"), cancellationToken: Ct);
            Assert.Equal(IngestStatus.Created, r.Status);
        }
    }

    private static void AssertMissingFormatVersion(Exception e)
    {
        Assert.IsNotType<RagFormatException>(e);
        var messages = new List<string>();
        for (var x = e; x is not null; x = x.InnerException) messages.Add($"{x.GetType().Name}: {x.Message}");
        Assert.True(
            messages.Exists(m => m.Contains(PreviewSchemaStore.FormatVersionField, StringComparison.OrdinalIgnoreCase)),
            "Expected the store's missing-column error naming the field, got:\n" + string.Join('\n', messages));
    }
}
