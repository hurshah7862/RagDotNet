using RagDotNet.Configuration;

namespace RagDotNet.Hosting;

/// <summary>Registers the SQLite job store.</summary>
public static class SqliteIngestionJobStoreBuilderExtensions
{
    /// <summary>
    /// Keeps background ingestion jobs in a SQLite database, so they survive restarts and crashes. Call <c>AddIngestionQueue</c> as
    /// well, before or after this.
    /// </summary>
    /// <param name="builder">The RagDotNet builder.</param>
    /// <param name="connectionString">A Microsoft.Data.Sqlite connection string, such as <c>Data Source=jobs.db</c>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">The connection string is empty.</exception>
    public static IRagBuilder UseSqliteIngestionJobStore(this IRagBuilder builder, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseIngestionJobStore(_ => new SqliteIngestionJobStore(connectionString));
    }
}
