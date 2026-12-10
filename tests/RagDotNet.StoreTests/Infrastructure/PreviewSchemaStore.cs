using System.Linq.Expressions;
using Microsoft.Extensions.VectorData;

namespace RagDotNet.StoreTests.Infrastructure;

/// <summary>
/// A view of a store as a 1.0.0 preview wrote it: collections are created without the <c>FormatVersion</c> field, and records
/// are written without it. That field is the only change to the stored schema between 1.0.0-preview.8 and 1.0.0-rc.1.
/// The wrapped store stays the caller's to dispose.
/// </summary>
internal sealed class PreviewSchemaStore(VectorStore inner) : VectorStore
{
    /// <summary>The field 1.0.0-rc.1 added to chunk and manifest records (RecordFormat.Field, internal to Core).</summary>
    public const string FormatVersionField = "FormatVersion";

    public override VectorStoreCollection<TKey, TRecord> GetCollection<TKey, TRecord>(string name, VectorStoreCollectionDefinition? definition = null) =>
        throw new NotSupportedException("RagDotNet uses dynamic collections only.");

    public override VectorStoreCollection<object, Dictionary<string, object?>> GetDynamicCollection(string name, VectorStoreCollectionDefinition definition)
    {
        var preview = new VectorStoreCollectionDefinition
        {
            Properties = definition.Properties.Where(p => p.Name != FormatVersionField).ToList(),
        };
        return new PreviewCollection(inner.GetDynamicCollection(name, preview));
    }

    public override IAsyncEnumerable<string> ListCollectionNamesAsync(CancellationToken cancellationToken = default) => inner.ListCollectionNamesAsync(cancellationToken);

    public override Task<bool> CollectionExistsAsync(string name, CancellationToken cancellationToken = default) => inner.CollectionExistsAsync(name, cancellationToken);

    public override Task EnsureCollectionDeletedAsync(string name, CancellationToken cancellationToken = default) => inner.EnsureCollectionDeletedAsync(name, cancellationToken);

    public override object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

    private sealed class PreviewCollection(VectorStoreCollection<object, Dictionary<string, object?>> c)
        : VectorStoreCollection<object, Dictionary<string, object?>>
    {
        public override string Name => c.Name;

        public override Task<bool> CollectionExistsAsync(CancellationToken cancellationToken = default) => c.CollectionExistsAsync(cancellationToken);

        public override Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => c.EnsureCollectionExistsAsync(cancellationToken);

        public override Task EnsureCollectionDeletedAsync(CancellationToken cancellationToken = default) => c.EnsureCollectionDeletedAsync(cancellationToken);

        public override Task<Dictionary<string, object?>?> GetAsync(object key, RecordRetrievalOptions? options = null, CancellationToken cancellationToken = default) =>
            c.GetAsync(key, options, cancellationToken);

        public override IAsyncEnumerable<Dictionary<string, object?>> GetAsync(IEnumerable<object> keys, RecordRetrievalOptions? options = null, CancellationToken cancellationToken = default) =>
            c.GetAsync(keys, options, cancellationToken);

        public override IAsyncEnumerable<Dictionary<string, object?>> GetAsync(Expression<Func<Dictionary<string, object?>, bool>> filter, int top, FilteredRecordRetrievalOptions<Dictionary<string, object?>>? options = null, CancellationToken cancellationToken = default) =>
            c.GetAsync(filter, top, options, cancellationToken);

        public override Task DeleteAsync(object key, CancellationToken cancellationToken = default) => c.DeleteAsync(key, cancellationToken);

        public override Task DeleteAsync(IEnumerable<object> keys, CancellationToken cancellationToken = default) => c.DeleteAsync(keys, cancellationToken);

        public override Task UpsertAsync(Dictionary<string, object?> record, CancellationToken cancellationToken = default) =>
            c.UpsertAsync(WithoutVersion(record), cancellationToken);

        public override Task UpsertAsync(IEnumerable<Dictionary<string, object?>> records, CancellationToken cancellationToken = default) =>
            c.UpsertAsync(records.Select(WithoutVersion).ToList(), cancellationToken);

        public override IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> SearchAsync<TInput>(TInput searchValue, int top, VectorSearchOptions<Dictionary<string, object?>>? options = null, CancellationToken cancellationToken = default) =>
            c.SearchAsync(searchValue, top, options, cancellationToken);

        public override object? GetService(Type serviceType, object? serviceKey = null) => c.GetService(serviceType, serviceKey);

        // A schemaless store keeps every key it is given, so the field has to go from the record as well as the definition.
        private static Dictionary<string, object?> WithoutVersion(Dictionary<string, object?> record) =>
            record.Where(kv => kv.Key != FormatVersionField).ToDictionary(kv => kv.Key, kv => kv.Value);
    }
}
