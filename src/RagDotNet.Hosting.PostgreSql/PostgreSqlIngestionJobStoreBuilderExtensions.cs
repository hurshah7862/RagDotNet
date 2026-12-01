using RagDotNet.Configuration;
using RagDotNet.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the PostgreSQL job store.</summary>
public static class PostgreSqlIngestionJobStoreBuilderExtensions
{
    /// <summary>
    /// Keeps background ingestion jobs in a PostgreSQL database, so they survive restarts and crashes and several app instances
    /// can share them. Call <c>AddIngestionQueue</c> as well, before or after this.
    /// </summary>
    /// <param name="builder">The RagDotNet builder.</param>
    /// <param name="connectionString">An Npgsql connection string.</param>
    /// <param name="schema">The schema that holds the job tables; it is created if missing.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">The connection string is empty, or the schema is not a plain identifier.</exception>
    public static IRagBuilder UsePostgreSqlIngestionJobStore(this IRagBuilder builder, string connectionString, string schema = "public")
    {
        ArgumentNullException.ThrowIfNull(builder);
        var store = new PostgreSqlIngestionJobStore(connectionString, schema); // validates now, at registration
        return builder.UseIngestionJobStore(_ => store);
    }
}
