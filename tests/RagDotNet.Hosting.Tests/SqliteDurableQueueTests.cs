using System.Collections.Concurrent;
using CommunityToolkit.VectorData.InMemory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;
using RagDotNet.Configuration;
using RagDotNet.Core.Tests.Fakes;
using static RagDotNet.Core.Tests.Fakes.TestRag;

namespace RagDotNet.Hosting.Tests;

/// <summary>Counts how often each text is embedded.</summary>
internal sealed class CountingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly FakeEmbeddingGenerator _inner = new(64);

    public ConcurrentDictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values.ToList();
        foreach (var v in list) Counts.AddOrUpdate(v, 1, (_, n) => n + 1);
        return _inner.GenerateAsync(list, options, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

    public void Dispose() => _inner.Dispose();
}

/// <summary>The durable queue end to end on a real SQLite file, with the real clock.</summary>
public sealed class SqliteDurableQueueTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ragdotnet-sqlite-queue-" + Guid.NewGuid().ToString("N"));
    private readonly List<IHostedService> _started = [];
    private readonly List<IHost> _hosts = [];

    private string ConnectionString
    {
        get
        {
            Directory.CreateDirectory(_dir);
            return new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "jobs.db"), Pooling = false }.ToString();
        }
    }

    public ValueTask InitializeAsync() => default;

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _started) await s.StopAsync(CancellationToken.None);
        foreach (var h in _hosts)
        {
            await h.StopAsync(CancellationToken.None);
            h.Dispose();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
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
    public async Task Two_engines_share_one_database_and_each_job_runs_once()
    {
        var embedder = new CountingEmbeddingGenerator();
        var vectors = new InMemoryVectorStore();
        var queues = new List<DurableIngestionJobQueue>();
        for (var i = 0; i < 2; i++)
        {
            var admin = new RagPipelineBuilder().UseEmbeddingGenerator(embedder).UseChatClient(new FakeChatClient()).UseVectorStore(vectors, "test", 64).BuildAdmin();
            var options = Options.Create(new IngestionQueueOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(50), LeaseDuration = TimeSpan.FromSeconds(10), Concurrency = 2, InstanceId = "engine-" + i,
            });
            var queue = new DurableIngestionJobQueue(
                new SqliteIngestionJobStore(ConnectionString), new IngestionJobRunner(admin, options), options, TimeProvider.System,
                NullLogger<DurableIngestionJobQueue>.Instance);
            await queue.StartAsync(Ct);
            _started.Add(queue);
            queues.Add(queue);
        }

        for (var i = 0; i < 20; i++) await queues[i % 2].EnqueueAsync(new IngestionJob($"j{i}", Md($"d{i}", $"uniqueword{i} body"), null), Ct);

        for (var i = 0; i < 20; i++)
        {
            var status = await WaitForAsync(queues[0], $"j{i}", s => s.State is IngestionJobState.Succeeded or IngestionJobState.Failed);
            Assert.Equal(IngestionJobState.Succeeded, status.State);
            Assert.Equal(1, status.Attempts);
        }

        for (var i = 0; i < 20; i++)
            Assert.Equal(1, embedder.Counts.Where(c => c.Key.Contains($"uniqueword{i} ", StringComparison.Ordinal)).Sum(c => c.Value));
    }

    private IHost BuildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new FakeEmbeddingGenerator(64));
        builder.Services.AddSingleton<VectorStore>(new InMemoryVectorStore());
        builder.Services.AddRag(o => o.EmbeddingDimensions = 64)
            .AddIngestionQueue(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(50);
                o.LeaseDuration = TimeSpan.FromSeconds(10);
            })
            .UseSqliteIngestionJobStore(ConnectionString);
        return builder.Build();
    }

    [Fact]
    public async Task Jobs_survive_a_restart_of_the_host()
    {
        var ids = new List<string>();
        using (var first = BuildHost())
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

        var second = BuildHost();
        _hosts.Add(second);
        await second.StartAsync(Ct);
        var jobs = second.Services.GetRequiredService<IIngestionJobQueue>();
        Assert.IsType<DurableIngestionJobQueue>(jobs);
        foreach (var id in ids) Assert.Equal(IngestionJobState.Queued, (await jobs.GetStatusAsync(id, Ct))!.State);

        await jobs.ResumeAsync(Ct);

        foreach (var id in ids) await WaitForAsync(jobs, id, s => s.State == IngestionJobState.Succeeded);
    }
}
