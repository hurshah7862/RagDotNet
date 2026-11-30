using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.VectorData;
using RagDotNet.Configuration;
using RagDotNet.Core.Tests.Fakes;
using RagDotNet.Hosting;
using RagDotNet.Hosting.Tests;
using static RagDotNet.Core.Tests.Fakes.TestRag;

namespace RagDotNet.StoreTests.JobStores;

/// <summary>
/// The durable queue end to end on a shared job store, through the public host API, with the real clock. A subclass binds a store:
/// it gets the store ready in <see cref="InitializeStoreAsync"/>, registers it in <see cref="UseStore"/>, and drops its data after.
/// </summary>
public abstract class JobStoreHostTests : IAsyncLifetime
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<IHost> _hosts = [];

    /// <summary>Gets the store's service (skipping or failing per the gate) and picks this test's empty place in it.</summary>
    protected abstract ValueTask InitializeStoreAsync();

    /// <summary>Registers the job store on the test's place.</summary>
    protected abstract IRagBuilder UseStore(IRagBuilder builder);

    /// <summary>Drops what the test stored.</summary>
    protected abstract ValueTask DropStoreAsync();

    public ValueTask InitializeAsync() => InitializeStoreAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts)
        {
            await h.StopAsync(CancellationToken.None);
            h.Dispose();
        }

        await DropStoreAsync();
        GC.SuppressFinalize(this);
    }

    private IHost BuildHost(IEmbeddingGenerator<string, Embedding<float>> embedder, VectorStore vectors, int concurrency = 1)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(embedder);
        builder.Services.AddSingleton(vectors);
        UseStore(builder.Services.AddRag(o => o.EmbeddingDimensions = 64)
            .AddIngestionQueue(o =>
            {
                o.Concurrency = concurrency;
                o.PollInterval = TimeSpan.FromMilliseconds(50);
                o.LeaseDuration = TimeSpan.FromSeconds(10);
            }));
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
    public async Task Two_hosts_share_one_store_and_each_job_runs_once()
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
            // Read through the other host: statuses are shared.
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
