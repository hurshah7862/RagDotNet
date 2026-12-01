using Microsoft.Extensions.DependencyInjection;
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

    private async Task<object?> ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    protected override async ValueTask<int?> ReadSchemaVersionAsync()
    {
        var hasColumn = (bool)(await ExecuteAsync($"""
            SELECT EXISTS (SELECT 1 FROM information_schema.columns
                           WHERE table_schema = '{_schema}' AND table_name = 'ragdotnet_ingestion_queue' AND column_name = 'schema_version');
            """))!;
        return hasColumn ? (int)(await ExecuteAsync($"SELECT schema_version FROM \"{_schema}\".ragdotnet_ingestion_queue WHERE id = 1;"))! : null;
    }

    protected override async ValueTask WriteSchemaVersionAsync(int? version) =>
        await ExecuteAsync(version is { } v
            ? $"UPDATE \"{_schema}\".ragdotnet_ingestion_queue SET schema_version = {v} WHERE id = 1;"
            : $"ALTER TABLE \"{_schema}\".ragdotnet_ingestion_queue DROP COLUMN schema_version;");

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

    // PostgreSQL text cannot hold NUL: a value with one is refused clearly at enqueue, not with a database error.
    [Theory]
    [InlineData("JobId")]
    [InlineData("DocumentId")]
    [InlineData("FileName")]
    [InlineData("ContentType")]
    [InlineData("Title")]
    [InlineData("FilePath")]
    public async Task Insert_with_NUL_in_a_text_field_throws_ArgumentException(string field)
    {
        var job = NewJob("1");
        job = field switch
        {
            "JobId" => job with { JobId = "a\0b" },
            "DocumentId" => job with { DocumentId = "a\0b" },
            "FileName" => job with { FileName = "a\0b" },
            "ContentType" => job with { ContentType = "a\0b" },
            "Title" => job with { Title = "a\0b" },
            _ => job with { FilePath = "a\0b" },
        };

        var e = await Assert.ThrowsAsync<ArgumentException>(() => Store.InsertAsync(job, Ct).AsTask());
        Assert.Contains(field, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lookups_of_an_id_with_NUL_find_nothing()
    {
        Assert.Null(await Store.GetAsync("a\0b", Ct));
        Assert.Equal(CancelRequestResult.NotCancellable, await Store.RequestCancelAsync("a\0b", T0, Ct));
    }

    [Fact]
    public async Task Update_with_NUL_in_the_error_stores_a_replacement_character()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        Assert.NotNull(await Store.TryClaimAsync("a", T0, T0.AddMinutes(1), Ct));

        Assert.True(await Store.UpdateAsync("1", "a", new IngestionJobUpdate(IngestionJobState.Failed, null, "bad\0byte", T0, T0), Ct));

        Assert.Equal("bad�byte", (await Store.GetAsync("1", Ct))!.Error);
    }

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
