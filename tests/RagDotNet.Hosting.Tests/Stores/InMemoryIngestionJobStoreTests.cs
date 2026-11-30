namespace RagDotNet.Hosting.Tests.Stores;

public sealed class InMemoryIngestionJobStoreTests : IngestionJobStoreTests
{
    protected override async ValueTask<IIngestionJobStore> CreateStoreAsync()
    {
        var store = new InMemoryIngestionJobStore();
        await store.InitializeAsync(Ct);
        return store;
    }
}
