using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace RagDotNet.Hosting;

/// <summary>The durable queue: jobs live in an <see cref="IIngestionJobStore"/>, so they survive restarts and can be shared by several instances.</summary>
internal sealed class DurableIngestionJobQueue : BackgroundService, IIngestionJobQueue
{
#pragma warning disable IDE0052, CA1823 // Stub: fields used once implemented.
    private readonly IIngestionJobStore _store;
#pragma warning restore IDE0052, CA1823

    public DurableIngestionJobQueue(
        IIngestionJobStore store, IngestionJobRunner runner, IOptions<IngestionQueueOptions> options, TimeProvider time, ILogger<DurableIngestionJobQueue> logger)
    {
        _store = store;
        InstanceId = options.Value.InstanceId;
    }

    internal string InstanceId { get; }

    public ValueTask EnqueueAsync(IngestionJob job, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public ValueTask<IngestionJobStatus?> GetStatusAsync(string jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public ValueTask<bool> CancelAsync(string jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public ValueTask PauseAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
}
