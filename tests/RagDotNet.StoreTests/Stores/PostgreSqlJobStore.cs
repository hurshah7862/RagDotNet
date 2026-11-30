using Npgsql;
using RagDotNet.Configuration;
using RagDotNet.Hosting;
using RagDotNet.Hosting.Tests.Stores;
using RagDotNet.StoreTests.JobStores;
using RagDotNet.StoreTests.Infrastructure;

namespace RagDotNet.StoreTests.Stores;

/// <summary>The PostgreSQL job store on the run's shared container; each test gets its own schema.</summary>
internal static class PostgreSqlJobs
{
    public const string Name = "PostgreSqlJobs";

    /// <summary>The container's connection string; skips or fails the test (per the gate) when it is not available.</summary>
    public static async Task<string> ConnectionStringAsync()
    {
        var (connectionString, unavailableReason) = await Containers.Postgres.GetAsync();
        StoreGate.Check(Name, unavailableReason, StoreGate.Required);
        return connectionString!;
    }

    public static string NewSchema() => "jobs_" + Guid.NewGuid().ToString("N")[..16];

    public static async Task DropSchemaAsync(string connectionString, string schema)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;", connection);
        await drop.ExecuteNonQueryAsync();
    }
}

public sealed class PostgreSqlIngestionJobStoreTests : IngestionJobStoreTests
{
    private readonly List<string> _schemas = [];
    private string? _connectionString;
    private string? _schema;

    protected override async ValueTask<IIngestionJobStore> CreateStoreAsync()
    {
        _connectionString ??= await PostgreSqlJobs.ConnectionStringAsync();
        var schema = PostgreSqlJobs.NewSchema();
        _schemas.Add(schema);
        _schema ??= schema;
        var store = new PostgreSqlIngestionJobStore(_connectionString, schema);
        await store.InitializeAsync(Ct);
        return store;
    }

    protected override ValueTask<IIngestionJobStore> OpenSecondHandleAsync() => new(new PostgreSqlIngestionJobStore(_connectionString!, _schema!));

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_connectionString is null) return;
        foreach (var schema in _schemas) await PostgreSqlJobs.DropSchemaAsync(_connectionString, schema);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a.b")]
    [InlineData("a\"b")]
    [InlineData("1a")]
    [InlineData("a-b")]
    public void Invalid_schema_names_throw(string schema) =>
        Assert.Throws<ArgumentException>(() => new PostgreSqlIngestionJobStore("Host=localhost", schema));

    [Fact]
    public void Schema_name_longer_than_63_characters_throws() =>
        Assert.Throws<ArgumentException>(() => new PostgreSqlIngestionJobStore("Host=localhost", new string('a', 64)));

    [Fact]
    public void Blank_connection_string_throws() => Assert.Throws<ArgumentException>(() => new PostgreSqlIngestionJobStore(" "));

    [Fact]
    public async Task Initialize_uses_an_existing_schema_owned_by_another_role_without_creating_it()
    {
        // A role with no CREATE on the database can still use a schema made for it: InitializeAsync must not try CREATE SCHEMA.
        var schema = PostgreSqlJobs.NewSchema();
        _schemas.Add(schema);
        var role = "r_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(_connectionString))
        {
            await admin.OpenAsync(Ct);
            // The new role has no CREATE on the database (PUBLIC never gets it by default).
            await using var setup = new NpgsqlCommand($"""
                CREATE ROLE {role} LOGIN PASSWORD 'pw';
                CREATE SCHEMA "{schema}" AUTHORIZATION {role};
                """, admin);
            await setup.ExecuteNonQueryAsync(Ct);
        }

        try
        {
            var asRole = new NpgsqlConnectionStringBuilder(_connectionString) { Username = role, Password = "pw", Pooling = false }.ConnectionString;
            var store = new PostgreSqlIngestionJobStore(asRole, schema);
            await store.InitializeAsync(Ct);
            await store.InsertAsync(NewJob("1"), Ct);
            Assert.NotNull(await store.GetAsync("1", Ct));
        }
        finally
        {
            await using var admin = new NpgsqlConnection(_connectionString);
            await admin.OpenAsync(CancellationToken.None);
            await using var cleanup = new NpgsqlCommand($"""
                DROP SCHEMA IF EXISTS "{schema}" CASCADE;
                DROP ROLE IF EXISTS {role};
                """, admin);
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

/// <summary>The durable queue end to end on PostgreSQL: two hosts on one schema, and a host restart.</summary>
public sealed class PostgreSqlDurableQueueTests : JobStoreHostTests
{
    private readonly string _schema = PostgreSqlJobs.NewSchema();
    private string? _connectionString;

    protected override async ValueTask InitializeStoreAsync() => _connectionString = await PostgreSqlJobs.ConnectionStringAsync();

    protected override IRagBuilder UseStore(IRagBuilder builder) => builder.UsePostgreSqlIngestionJobStore(_connectionString!, _schema);

    protected override async ValueTask DropStoreAsync()
    {
        if (_connectionString is not null) await PostgreSqlJobs.DropSchemaAsync(_connectionString, _schema);
    }
}
