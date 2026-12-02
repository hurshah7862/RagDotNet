using System.Linq.Expressions;
using Microsoft.Extensions.VectorData;
using RagDotNet.Configuration;

namespace RagDotNet.Storage;

internal sealed class ChunkStore(VectorStore store, RagOptions options)
{
    private readonly VectorStoreCollection<object, Dictionary<string, object?>> _collection =
        StoreCollections.Open(store, options.CollectionName, RecordDefinitions.Chunks(options), options);

    /// <summary>The collection's native hybrid search, when it offers one.</summary>
    public IKeywordHybridSearchable<Dictionary<string, object?>>? Hybrid => _collection as IKeywordHybridSearchable<Dictionary<string, object?>>;

    internal VectorStoreCollection<object, Dictionary<string, object?>> Collection => _collection;

    /// <summary>Writes the records at the current format version (rewriting an older record upgrades it).</summary>
    public Task UpsertAsync(IReadOnlyList<Dictionary<string, object?>> records, CancellationToken ct)
    {
        if (records.Count == 0) return Task.CompletedTask;
        foreach (var r in records) RecordFormat.Stamp(r);
        return _collection.UpsertAsync(records, ct);
    }

    public async Task DeleteAsync(IEnumerable<string> keys, CancellationToken ct)
    {
        var converted = keys.Select(ConvertKey).ToList();
        if (converted.Count > 0) await _collection.DeleteAsync(converted, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetAsync(IEnumerable<string> keys, bool includeVectors, CancellationToken ct)
    {
        var converted = keys.Select(ConvertKey).ToList();
        var result = new List<Dictionary<string, object?>>();
        if (converted.Count == 0) return result;
        await foreach (var r in _collection.GetAsync(converted, new RecordRetrievalOptions { IncludeVectors = includeVectors }, ct).ConfigureAwait(false))
            result.Add(RecordFormat.Check(r, _collection.Name));
        return result;
    }

    public IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> SearchAsync(
        ReadOnlyMemory<float> vector, int top, Expression<Func<Dictionary<string, object?>, bool>>? filter, CancellationToken ct) =>
        Checked(_collection.SearchAsync(vector, top, new VectorSearchOptions<Dictionary<string, object?>> { Filter = filter }, ct));

    /// <summary>The store's own hybrid search over the full-text indexed Text property.</summary>
    public IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> HybridSearchAsync(
        ReadOnlyMemory<float> vector, ICollection<string> keywords, int top, Expression<Func<Dictionary<string, object?>, bool>>? filter, CancellationToken ct) =>
        Checked(Hybrid!.HybridSearchAsync(vector, keywords, top, new HybridSearchOptions<Dictionary<string, object?>> { Filter = filter, AdditionalProperty = r => r["Text"] }, ct));

    private async IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> Checked(IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> results)
    {
        await foreach (var hit in results.ConfigureAwait(false))
        {
            RecordFormat.Check(hit.Record, _collection.Name);
            yield return hit;
        }
    }

    private object ConvertKey(string key) => options.KeyType == RagKeyType.Guid ? ChunkKeys.ToGuid(key) : key;
}
