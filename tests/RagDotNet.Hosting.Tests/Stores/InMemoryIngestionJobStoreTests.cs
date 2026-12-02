namespace RagDotNet.Hosting.Tests.Stores;

public sealed class InMemoryIngestionJobStoreTests : IngestionJobStoreTests
{
    private InMemoryIngestionJobStore Memory => (InMemoryIngestionJobStore)Store;

    protected override ValueTask<int?> ReadSchemaVersionAsync() => new(Memory.SchemaVersion);

    protected override ValueTask WriteSchemaVersionAsync(int? version)
    {
        Memory.SchemaVersion = version;
        return default;
    }

    protected override async ValueTask<IIngestionJobStore> CreateStoreAsync()
    {
        var store = new InMemoryIngestionJobStore();
        await store.InitializeAsync(Ct);
        return store;
    }
}
