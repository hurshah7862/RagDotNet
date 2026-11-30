using RagDotNet.Configuration;

namespace RagDotNet.Hosting;

/// <summary>Registers a durable job store for background ingestion.</summary>
public static class IngestionJobStoreBuilderExtensions
{
    /// <summary>Keeps ingestion jobs in a durable store (stub).</summary>
    /// <param name="builder">The RagDotNet builder.</param>
    /// <param name="factory">Creates the store.</param>
    /// <returns>The builder.</returns>
    public static IRagBuilder UseIngestionJobStore(this IRagBuilder builder, Func<IServiceProvider, IIngestionJobStore> factory) =>
        throw new NotImplementedException();
}
