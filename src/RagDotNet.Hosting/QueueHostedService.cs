using Microsoft.Extensions.Hosting;

namespace RagDotNet.Hosting;

/// <summary>
/// Starts and stops the registered <see cref="IIngestionJobQueue"/> with the host, when it is a hosted service; otherwise does
/// nothing. More than one registered queue fails the start, rather than one silently winning.
/// </summary>
internal sealed class QueueHostedService(IEnumerable<IIngestionJobQueue> queues) : IHostedService
{
    private readonly IIngestionJobQueue[] _queues = queues.ToArray();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_queues.Length > 1)
        {
            var types = string.Join(", ", _queues.Select(q => q.GetType().Name));
            throw new InvalidOperationException(
                $"More than one IIngestionJobQueue is registered ({types}). UseIngestionJobStore replaces the queue; do not also register your own.");
        }

        return _queues.Length == 1 && _queues[0] is IHostedService hosted ? hosted.StartAsync(cancellationToken) : Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        _queues.Length == 1 && _queues[0] is IHostedService hosted ? hosted.StopAsync(cancellationToken) : Task.CompletedTask;
}
