using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;
using RagDotNet.Configuration;
using RagDotNet.Core.Tests.Fakes;
using RagDotNet.Hosting.Tests.Stores;
using static RagDotNet.Core.Tests.Fakes.TestRag;

namespace RagDotNet.Hosting.Tests;

public sealed class DurableQueueRegistrationTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<IHost> _hosts = [];

    public ValueTask InitializeAsync() => default;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            try
            {
                await host.StopAsync(CancellationToken.None);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentNullException)
            {
                // The host never started (a test expected its start to fail); stopping it has nothing to do.
            }

            host.Dispose();
        }
    }

    private sealed class OwnQueue : IIngestionJobQueue
    {
        public ValueTask EnqueueAsync(IngestionJob job, CancellationToken cancellationToken = default) => default;

        public ValueTask<IngestionJobStatus?> GetStatusAsync(string jobId, CancellationToken cancellationToken = default) => new((IngestionJobStatus?)null);

        public ValueTask<bool> CancelAsync(string jobId, CancellationToken cancellationToken = default) => new(false);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => default;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => default;
    }

    public enum Order { StoreFirst, QueueFirst }

    private IHost BuildHost(Order order, bool store = true, Action<IServiceCollection>? services = null, Action<IngestionQueueOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new FakeEmbeddingGenerator(64));
        builder.Services.AddSingleton<VectorStore>(new InMemoryVectorStore());
        services?.Invoke(builder.Services);
        var rag = builder.Services.AddRag(o => o.EmbeddingDimensions = 64);
        void Configure(IngestionQueueOptions o)
        {
            o.PollInterval = TimeSpan.FromMilliseconds(50);
            o.LeaseDuration = TimeSpan.FromSeconds(10);
            configure?.Invoke(o);
        }

        if (store && order == Order.StoreFirst) rag.UseIngestionJobStore(_ => new InMemoryIngestionJobStore());
        rag.AddIngestionQueue(Configure);
        if (store && order == Order.QueueFirst) rag.UseIngestionJobStore(_ => new InMemoryIngestionJobStore());
        var host = builder.Build();
        _hosts.Add(host);
        return host;
    }

    private static async Task<IngestionJobStatus> WaitForStateAsync(IHost host, string jobId, IngestionJobState state)
    {
        var queue = host.Services.GetRequiredService<IIngestionJobQueue>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var status = await queue.GetStatusAsync(jobId, Ct);
            if (status?.State == state) return status;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Job {jobId} is {status?.State.ToString() ?? "unknown"} ({status?.Error}).");
            await Task.Delay(10, Ct);
        }
    }

    [Theory]
    [InlineData(Order.StoreFirst)]
    [InlineData(Order.QueueFirst)]
    public async Task A_store_in_either_order_uses_the_durable_queue(Order order)
    {
        var host = BuildHost(order);
        await host.StartAsync(Ct);

        Assert.IsType<DurableIngestionJobQueue>(host.Services.GetRequiredService<IIngestionJobQueue>());
        string jobId;
        await using (var request = host.Services.CreateAsyncScope())
            jobId = await request.ServiceProvider.GetRequiredService<IIngestionQueue>().EnqueueAsync(Md("d", "alpha beta gamma"), Ct);

        await WaitForStateAsync(host, jobId, IngestionJobState.Succeeded);
    }

    [Theory]
    [InlineData(Order.StoreFirst)]
    [InlineData(Order.QueueFirst)]
    public async Task Own_queue_and_a_store_throw_at_start(Order order)
    {
        var host = BuildHost(order, services: s => s.AddSingleton<IIngestionJobQueue, OwnQueue>());

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Ct));

        Assert.Contains(nameof(OwnQueue), e.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(DurableIngestionJobQueue), e.Message, StringComparison.Ordinal);
        Assert.Contains("UseIngestionJobStore", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_store_the_queue_stays_in_memory()
    {
        var host = BuildHost(Order.QueueFirst, store: false);
        await host.StartAsync(Ct);

        Assert.IsType<InMemoryIngestionJobQueue>(host.Services.GetRequiredService<IIngestionJobQueue>());
    }

    [Theory]
    [InlineData(5, 1, false)]       // lease below 10 seconds
    [InlineData(300, 120, false)]   // lease below 3 × poll
    [InlineData(300, 10, true)]
    [InlineData(30, 10, true)]      // exactly 3 × poll
    [InlineData(300, 0, false)]     // poll must be positive
    public async Task Lease_options_are_validated_at_start(int leaseSeconds, int pollSeconds, bool valid)
    {
        var host = BuildHost(Order.QueueFirst, configure: o =>
        {
            o.LeaseDuration = TimeSpan.FromSeconds(leaseSeconds);
            o.PollInterval = TimeSpan.FromSeconds(pollSeconds);
        });

        if (valid)
        {
            await host.StartAsync(Ct);
            return;
        }

        var e = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));
        Assert.Contains("PollInterval must be positive, and LeaseDuration must be at least 10 seconds and at least 3 × PollInterval", e.Message, StringComparison.Ordinal);
    }
}
