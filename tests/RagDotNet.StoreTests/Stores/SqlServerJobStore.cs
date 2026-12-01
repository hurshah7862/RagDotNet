using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using RagDotNet.Configuration;
using RagDotNet.Hosting;
using RagDotNet.Hosting.Tests.Stores;
using RagDotNet.StoreTests.Infrastructure;
using RagDotNet.StoreTests.JobStores;

namespace RagDotNet.StoreTests.Stores;

/// <summary>The SQL Server job store on the run's shared container; each test gets its own schema.</summary>
internal static class SqlServerJobs
{
    public const string Name = "SqlServerJobs";

    /// <summary>The container's connection string; skips or fails the test (per the gate) when it is not available.</summary>
    public static async Task<string> ConnectionStringAsync()
    {
        var (connectionString, unavailableReason) = await Containers.SqlServer.GetAsync();
        StoreGate.Check(Name, unavailableReason, StoreGate.Required);
        return connectionString!;
    }

    public static string NewSchema() => "jobs_" + Guid.NewGuid().ToString("N")[..16];

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public static Task DropSchemaAsync(string connectionString, string schema) => ExecuteAsync(connectionString, $"""
        DROP TABLE IF EXISTS [{schema}].ragdotnet_ingestion_jobs;
        DROP TABLE IF EXISTS [{schema}].ragdotnet_ingestion_queue;
        DROP SCHEMA IF EXISTS [{schema}];
        """);
}

public sealed class SqlServerIngestionJobStoreTests : IngestionJobStoreTests
{
    private readonly List<string> _schemas = [];
    private string? _connectionString;
    private string? _schema;

    protected override async ValueTask<IIngestionJobStore> CreateStoreAsync()
    {
        _connectionString ??= await SqlServerJobs.ConnectionStringAsync();
        var schema = SqlServerJobs.NewSchema();
        _schemas.Add(schema);
        _schema ??= schema;
        var store = new SqlServerIngestionJobStore(_connectionString, schema);
        await store.InitializeAsync(Ct);
        return store;
    }

    protected override ValueTask<IIngestionJobStore> OpenSecondHandleAsync() => new(new SqlServerIngestionJobStore(_connectionString!, _schema!));

    private async Task<object?> ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    protected override async ValueTask<int?> ReadSchemaVersionAsync() =>
        await ExecuteAsync($"SELECT COL_LENGTH(N'[{_schema}].ragdotnet_ingestion_queue', N'schema_version');") is DBNull or null
            ? null
            : (int)(await ExecuteAsync($"SELECT schema_version FROM [{_schema}].ragdotnet_ingestion_queue WHERE id = 1;"))!;

    protected override async ValueTask WriteSchemaVersionAsync(int? version) =>
        await ExecuteAsync(version is { } v
            ? $"UPDATE [{_schema}].ragdotnet_ingestion_queue SET schema_version = {v} WHERE id = 1;"
            : $"""
              ALTER TABLE [{_schema}].ragdotnet_ingestion_queue DROP CONSTRAINT ragdotnet_ingestion_queue_schema_version;
              ALTER TABLE [{_schema}].ragdotnet_ingestion_queue DROP COLUMN schema_version;
              """);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_connectionString is null) return;
        foreach (var schema in _schemas) await SqlServerJobs.DropSchemaAsync(_connectionString, schema);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a.b")]
    [InlineData("a]b")]
    [InlineData("1a")]
    [InlineData("a-b")]
    public void Invalid_schema_names_throw(string schema) =>
        Assert.Throws<ArgumentException>(() => new SqlServerIngestionJobStore("Server=localhost", schema));

    [Fact]
    public void Schema_name_longer_than_128_characters_throws() =>
        Assert.Throws<ArgumentException>(() => new SqlServerIngestionJobStore("Server=localhost", new string('a', 129)));

    [Fact]
    public void Blank_connection_string_throws() => Assert.Throws<ArgumentException>(() => new SqlServerIngestionJobStore(" "));

    [Fact]
    public async Task Long_job_ids_and_document_keys_work()
    {
        // Longer than SQL Server's 1700-byte index key limit.
        var id = new string('j', 2000);
        var key = new string('k', 3000);
        await Store.InsertAsync(NewJob(id + "1", key), Ct);
        await Store.InsertAsync(NewJob(id + "2", key), Ct);

        Assert.Equal(key, (await Store.GetAsync(id + "1", Ct))!.DocumentKey);
        var claimed = await Store.TryClaimAsync("a", T0, T0.AddMinutes(1), Ct);
        Assert.Equal(id + "1", claimed!.JobId);
        Assert.Null(await Store.TryClaimAsync("b", T0, T0.AddMinutes(1), Ct)); // same document, still running
        await Assert.ThrowsAsync<ArgumentException>(() => Store.InsertAsync(NewJob(id + "1"), Ct).AsTask());
    }

    [Fact]
    public async Task Job_ids_differing_only_in_case_are_distinct()
    {
        // Many databases use a case-insensitive collation; job ids are compared ordinally, as in the other stores.
        await Store.InsertAsync(NewJob("Job", "k1"), Ct);
        await Store.InsertAsync(NewJob("job", "k2"), Ct);

        Assert.Equal("k1", (await Store.GetAsync("Job", Ct))!.DocumentKey);
        Assert.Equal("k2", (await Store.GetAsync("job", Ct))!.DocumentKey);
        Assert.Null(await Store.GetAsync("JOB", Ct));
    }

    [Fact]
    public async Task Initialize_uses_an_existing_schema_without_creating_it()
    {
        // A user who may not create schemas can still use one made for it: InitializeAsync must not try CREATE SCHEMA.
        var schema = SqlServerJobs.NewSchema();
        _schemas.Add(schema);
        var login = "l_" + Guid.NewGuid().ToString("N")[..12];
        const string password = "Rag-Jobs-Test-1!";
        await SqlServerJobs.ExecuteAsync(_connectionString!, $"""
            CREATE LOGIN [{login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF;
            CREATE USER [{login}] FOR LOGIN [{login}];
            GRANT CREATE TABLE TO [{login}];
            EXEC('CREATE SCHEMA [{schema}] AUTHORIZATION [{login}]');
            """);

        try
        {
            var asUser = new SqlConnectionStringBuilder(_connectionString) { UserID = login, Password = password, Pooling = false }.ConnectionString;
            var store = new SqlServerIngestionJobStore(asUser, schema);
            await store.InitializeAsync(Ct);
            await store.InsertAsync(NewJob("1"), Ct);
            Assert.NotNull(await store.GetAsync("1", Ct));
        }
        finally
        {
            await SqlServerJobs.DropSchemaAsync(_connectionString!, schema);
            await SqlServerJobs.ExecuteAsync(_connectionString!, $"DROP USER IF EXISTS [{login}]; DROP LOGIN [{login}];");
        }
    }
}

/// <summary>The durable queue end to end on SQL Server: two hosts on one schema, and a host restart.</summary>
public sealed class SqlServerDurableQueueTests : JobStoreHostTests
{
    private readonly string _schema = SqlServerJobs.NewSchema();
    private string? _connectionString;

    protected override async ValueTask InitializeStoreAsync() => _connectionString = await SqlServerJobs.ConnectionStringAsync();

    protected override IRagBuilder UseStore(IRagBuilder builder) => builder.UseSqlServerIngestionJobStore(_connectionString!, _schema);

    protected override async ValueTask DropStoreAsync()
    {
        if (_connectionString is not null) await SqlServerJobs.DropSchemaAsync(_connectionString, _schema);
    }
}
