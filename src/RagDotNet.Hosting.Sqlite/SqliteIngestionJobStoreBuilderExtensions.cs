using RagDotNet.Configuration;

namespace RagDotNet.Hosting;

/// <summary>Registers the SQLite job store.</summary>
public static class SqliteIngestionJobStoreBuilderExtensions
{
    /// <summary>Keeps ingestion jobs in SQLite (stub).</summary>
    /// <param name="builder">The RagDotNet builder.</param>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>The builder.</returns>
    public static IRagBuilder UseSqliteIngestionJobStore(this IRagBuilder builder, string connectionString) => throw new NotImplementedException();
}
