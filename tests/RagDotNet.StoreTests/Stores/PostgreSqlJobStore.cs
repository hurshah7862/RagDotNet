using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.VectorData;
using CommunityToolkit.VectorData.InMemory;
using Npgsql;
using RagDotNet.Configuration;
using RagDotNet.Core.Tests.Fakes;
using RagDotNet.Hosting;
using RagDotNet.Hosting.Tests;
using RagDotNet.Hosting.Tests.Stores;
using RagDotNet.StoreTests.Infrastructure;
using static RagDotNet.Core.Tests.Fakes.TestRag;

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

/// <summary>The durable queue end to end on PostgreSQL, through the public host API, with the real clock.</summary>
public sealed class PostgreSqlDurableQueueTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<IHost> _hosts = [];
    private readonly string _schema = PostgreSqlJobs.NewSchema();
    private string _connectionString = "";

    public async ValueTask InitializeAsync() => _connectionString = await PostgreSqlJobs.ConnectionStringAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts)
        {
            await h.StopAsync(CancellationToken.None);
            h.Dispose();
        }

        if (_connectionString.Length > 0) await PostgreSqlJobs.DropSchemaAsync(_connectionString, _schema);
    }

    private IHost BuildHost(IEmbeddingGenerator<string, Embedding<float>> embedder, VectorStore vectors, int concurrency = 1)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(embedder);
        builder.Services.AddSingleton(vectors);
        builder.Services.AddRag(o => o.EmbeddingDimensions = 64)
            .AddIngestionQueue(o =>
            {
                o.Concurrency = concurrency;
                o.PollInterval = TimeSpan.FromMilliseconds(50);
                o.LeaseDuration = TimeSpan.FromSeconds(10);
            })
            .UsePostgreSqlIngestionJobStore(_connectionString, _schema);
        return builder.Build();
    }

    private static async Task<IngestionJobStatus> WaitForAsync(IIngestionJobQueue queue, string jobId, Func<IngestionJobStatus, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var status = await queue.GetStatusAsync(jobId, Ct);
            if (status is not null && done(status)) return status;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Job {jobId} is {status?.State.ToString() ?? "unknown"} ({status?.Error}).");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task Two_hosts_share_one_schema_and_each_job_runs_once()
    {
        var embedder = new CountingEmbeddingGenerator();
        var vectors = new InMemoryVectorStore();
        var queues = new List<IIngestionJobQueue>();
        for (var i = 0; i < 2; i++)
        {
            var host = BuildHost(embedder, vectors, concurrency: 2);
            _hosts.Add(host);
            await host.StartAsync(Ct);
            queues.Add(host.Services.GetRequiredService<IIngestionJobQueue>());
        }

        for (var i = 0; i < 20; i++) await queues[i % 2].EnqueueAsync(new IngestionJob($"j{i}", Md($"d{i}", $"uniqueword{i} body"), null), Ct);

        for (var i = 0; i < 20; i++)
        {
            var status = await WaitForAsync(queues[1 - (i % 2)], $"j{i}", s => s.State is IngestionJobState.Succeeded or IngestionJobState.Failed);
            Assert.Equal(IngestionJobState.Succeeded, status.State);
            Assert.Equal(1, status.Attempts);
        }

        for (var i = 0; i < 20; i++)
            Assert.Equal(1, embedder.Counts.Where(c => c.Key.Contains($"uniqueword{i} ", StringComparison.Ordinal)).Sum(c => c.Value));
    }

    [Fact]
    public async Task Jobs_survive_a_restart_of_the_host()
    {
        var ids = new List<string>();
        using (var first = BuildHost(new FakeEmbeddingGenerator(64), new InMemoryVectorStore()))
        {
            await first.StartAsync(Ct);
            await first.Services.GetRequiredService<IIngestionJobQueue>().PauseAsync(Ct);
            await using (var request = first.Services.CreateAsyncScope())
            {
                var queue = request.ServiceProvider.GetRequiredService<IIngestionQueue>();
                for (var i = 0; i < 3; i++) ids.Add(await queue.EnqueueAsync(Md($"d{i}", $"alpha {i}"), Ct));
            }

            await first.StopAsync(Ct);
        }

        var second = BuildHost(new FakeEmbeddingGenerator(64), new InMemoryVectorStore());
        _hosts.Add(second);
        await second.StartAsync(Ct);
        var jobs = second.Services.GetRequiredService<IIngestionJobQueue>();
        foreach (var id in ids) Assert.Equal(IngestionJobState.Queued, (await jobs.GetStatusAsync(id, Ct))!.State);

        await jobs.ResumeAsync(Ct);

        foreach (var id in ids) await WaitForAsync(jobs, id, s => s.State == IngestionJobState.Succeeded);
    }
}
