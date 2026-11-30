using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RagDotNet.Access;
using RagDotNet.Ingestion;

namespace RagDotNet.Hosting;

/// <summary>
/// The durable queue: jobs live in an <see cref="IIngestionJobStore"/>, so they survive restarts and can be shared by several
/// instances. Workers claim jobs under a lease, renew it while an attempt runs, and release their jobs on shutdown; every rule is
/// here, and the store only makes each operation atomic.
/// </summary>
internal sealed class DurableIngestionJobQueue : BackgroundService, IIngestionJobQueue
{
    private readonly IIngestionJobStore _store;
    private readonly IngestionJobRunner _runner;
    private readonly IngestionQueueOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<DurableIngestionJobQueue> _logger;
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    private readonly object _initLock = new();
    private Task? _init;

    private TaskCompletionSource _wake = NewWake();
    private long _lastSweepTicks = long.MinValue;
    private volatile bool _stopped;

    public DurableIngestionJobQueue(
        IIngestionJobStore store, IngestionJobRunner runner, IOptions<IngestionQueueOptions> options, TimeProvider time, ILogger<DurableIngestionJobQueue> logger)
    {
        _store = store;
        _runner = runner;
        _options = options.Value;
        _time = time;
        _logger = logger;
        InstanceId = _options.InstanceId;
    }

    /// <summary>This instance's name as a lease owner.</summary>
    internal string InstanceId { get; }

    private TimeSpan Renewal => _options.LeaseDuration / 3;

    /// <summary>One attempt running on this instance.</summary>
    private sealed class Attempt(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;

        /// <summary>A cancel was asked for (here or, through the store, by another instance).</summary>
        public volatile bool CancelRequested;

        /// <summary>The lease was lost: another instance may own the job now, so this attempt writes nothing.</summary>
        public volatile bool LeaseLost;
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Wakes idle workers on this instance; workers on other instances find new work by polling.</summary>
    private void Wake() => Interlocked.Exchange(ref _wake, NewWake()).TrySetResult();

    /// <summary>Creates the store's schema once; a failed attempt is retried by the next call.</summary>
    private Task InitializeAsync(CancellationToken ct)
    {
        Task init;
        lock (_initLock)
        {
            if (_init is null || _init.IsFaulted || _init.IsCanceled) _init = _store.InitializeAsync(CancellationToken.None).AsTask();
            init = _init;
        }

        return init.WaitAsync(ct);
    }

    public async ValueTask EnqueueAsync(IngestionJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ThrowIfStopped();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        while (await _store.CountUnfinishedAsync(cancellationToken).ConfigureAwait(false) >= _options.Capacity)
            await Task.Delay(_options.PollInterval, _time, cancellationToken).ConfigureAwait(false);

        var row = await JobRecords.CaptureAsync(job, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await _store.InsertAsync(row, cancellationToken).ConfigureAwait(false);
        Wake();
    }

    public async ValueTask<IngestionJobStatus?> GetStatusAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await SweepAsync(cancellationToken).ConfigureAwait(false);
        var row = await _store.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : JobRecords.ToStatus(row);
    }

    public async ValueTask<bool> CancelAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var result = await _store.RequestCancelAsync(jobId, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (result == CancelRequestResult.Requested && _attempts.TryGetValue(jobId, out var attempt))
        {
            attempt.CancelRequested = true;
            await attempt.Cancel.CancelAsync().ConfigureAwait(false);
        }

        return result != CancelRequestResult.NotCancellable;
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _store.SetPausedAsync(true, cancellationToken).ConfigureAwait(false);
        while (await _store.CountRunningAsync(_time.GetUtcNow(), cancellationToken).ConfigureAwait(false) > 0)
            await Task.Delay(_options.PollInterval, _time, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _store.SetPausedAsync(false, cancellationToken).ConfigureAwait(false);
        Wake();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, _options.Concurrency).Select(_ => Task.Run(() => WorkAsync(stoppingToken), CancellationToken.None)));

    private async Task WorkAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Taken before the claim, so a job enqueued after an empty claim still wakes this worker.
            var wake = Volatile.Read(ref _wake).Task;
            try
            {
                await InitializeAsync(stoppingToken).ConfigureAwait(false);
                var now = _time.GetUtcNow();
                var row = await _store.TryClaimAsync(InstanceId, now, now + _options.LeaseDuration, stoppingToken).ConfigureAwait(false);
                if (row is not null)
                {
                    await ProcessAsync(row, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                await SweepAsync(stoppingToken).ConfigureAwait(false);
                await IdleAsync(wake, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Nothing may end a worker loop: a store error is logged, and the worker tries again after a poll.
            catch (Exception e)
#pragma warning restore CA1031
            {
                _logger.LogError(e, "The durable ingestion queue could not reach its job store; retrying in {Delay}.", _options.PollInterval);
                try
                {
                    await Task.Delay(_options.PollInterval, _time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Waits for a local wake-up or one poll interval, whichever comes first.</summary>
    private async Task IdleAsync(Task wake, CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var delay = Task.Delay(_options.PollInterval, _time, stop.Token);
        await Task.WhenAny(delay, wake).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        stoppingToken.ThrowIfCancellationRequested();
    }

    /// <summary>Deletes finished jobs older than the retention period, at most once per poll interval.</summary>
    private async Task SweepAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (last != long.MinValue && now.UtcTicks - last < _options.PollInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, now.UtcTicks, last) != last) return;
        await _store.DeleteFinishedBeforeAsync(now - _options.StatusRetention, ct).ConfigureAwait(false);
    }

    private async Task ProcessAsync(StoredIngestionJob row, CancellationToken stoppingToken)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var attempt = new Attempt(cancel);
        _attempts[row.JobId] = attempt;
        try
        {
            if (row.CancelRequested)
            {
                await FinishAsync(row, IngestionJobState.Cancelled, null, row.Error).ConfigureAwait(false);
                return;
            }

            AccessScope? scope;
            try
            {
                scope = JobRecords.ReadScope(row);
            }
            catch (JsonException e)
            {
                _logger.LogError("Ingestion job {JobId} for document {DocumentId} has a damaged scope; it fails without running.", row.JobId, row.DocumentId);
                await FinishAsync(row, IngestionJobState.Failed, null, $"InvalidScope: {e.Message}").ConfigureAwait(false);
                return;
            }

            if (await _store.FindNewerSucceededAsync(row.DocumentKey, row.Sequence, CancellationToken.None).ConfigureAwait(false) is { } newer)
            {
                await FinishAsync(row, IngestionJobState.Cancelled, null,
                    $"Superseded: job {newer}, enqueued later for the same document, has already succeeded.").ConfigureAwait(false);
                return;
            }

            await RunAttemptAsync(row, scope, attempt, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            _attempts.TryRemove(row.JobId, out _);
            Wake(); // another job for this document may be claimable now
        }
    }

    private async Task RunAttemptAsync(StoredIngestionJob row, AccessScope? scope, Attempt attempt, CancellationToken stoppingToken)
    {
        IngestResult? result = null;
        Exception? error = null;
        var cancelled = false;
        using (var stopRenewing = new CancellationTokenSource())
        {
            var renewing = RenewAsync(row.JobId, attempt, stopRenewing.Token);
            try
            {
                result = await _runner.RunAsync(new IngestionJob(row.JobId, JobRecords.Rebuild(row), scope), attempt.Cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt.Cancel.IsCancellationRequested)
            {
                cancelled = true;
            }
#pragma warning disable CA1031 // Any error ends the attempt; it is classified and recorded in the job's status.
            catch (Exception e)
#pragma warning restore CA1031
            {
                error = e;
            }
            finally
            {
                await stopRenewing.CancelAsync().ConfigureAwait(false);
                await renewing.ConfigureAwait(false);
            }
        }

        if (attempt.LeaseLost)
        {
            LogLostLease(row.JobId);
            return;
        }

        if (cancelled && !attempt.CancelRequested && stoppingToken.IsCancellationRequested)
        {
            // Shutdown, not a cancel: the job goes back to the queue, and this attempt does not count.
            if (!await _store.ReleaseAsync(row.JobId, InstanceId, _time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false))
                LogLostLease(row.JobId);
            return;
        }

        if (cancelled)
        {
            await FinishAsync(row, IngestionJobState.Cancelled, null, row.Error).ConfigureAwait(false);
            return;
        }

        if (error is null)
        {
            await FinishAsync(row, IngestionJobState.Succeeded, JobRecords.WriteResult(result!), null).ConfigureAwait(false);
            return;
        }

        var message = $"{error.GetType().Name}: {error.Message}";
        if (row.Attempts >= _options.MaxAttempts || !IsTransient(row.JobId, error))
        {
            _logger.LogError(
                "Ingestion job {JobId} for document {DocumentId} failed after {Attempts} attempt(s) with {ExceptionType}.",
                row.JobId, row.DocumentId, row.Attempts, error.GetType().Name);
            await FinishAsync(row, IngestionJobState.Failed, null, message).ConfigureAwait(false);
            return;
        }

        var delay = TimeSpan.FromTicks((long)Math.Min(
            _options.RetryDelay.Ticks * Math.Pow(2, row.Attempts - 1), InMemoryIngestionJobQueue.MaxRetryDelay.Ticks));
        _logger.LogWarning(
            "Ingestion job {JobId} for document {DocumentId} failed attempt {Attempt} with {ExceptionType}; retrying in {Delay}.",
            row.JobId, row.DocumentId, row.Attempts, error.GetType().Name, delay);
        var now = _time.GetUtcNow();
        if (!await _store.UpdateAsync(row.JobId, InstanceId, new IngestionJobUpdate(IngestionJobState.Queued, null, message, now, now + delay), CancellationToken.None)
                .ConfigureAwait(false))
            LogLostLease(row.JobId);
    }

    /// <summary>Renews the lease every third of its duration until stopped; a cancel request or a lost lease cancels the attempt.</summary>
    private async Task RenewAsync(string jobId, Attempt attempt, CancellationToken stop)
    {
        while (true)
        {
            try
            {
                await Task.Delay(Renewal, _time, stop).ConfigureAwait(false);
                var now = _time.GetUtcNow();
                var renewal = await _store.RenewAsync(jobId, InstanceId, now, now + _options.LeaseDuration, stop).ConfigureAwait(false);
                if (renewal == LeaseRenewal.Held) continue;
                if (renewal == LeaseRenewal.Lost) attempt.LeaseLost = true;
                else attempt.CancelRequested = true;
                await attempt.Cancel.CancelAsync().ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A failed renewal is retried at the next interval; if the store stays down, the lease lapses and the result is dropped.
            catch (Exception e)
#pragma warning restore CA1031
            {
                _logger.LogWarning("Could not renew the lease of ingestion job {JobId}: {Reason}", jobId, e.Message);
            }
        }
    }

    /// <summary>Writes a final status, unless the lease was lost meanwhile.</summary>
    private async Task FinishAsync(StoredIngestionJob row, IngestionJobState state, string? resultJson, string? error)
    {
        var now = _time.GetUtcNow();
        if (!await _store.UpdateAsync(row.JobId, InstanceId, new IngestionJobUpdate(state, resultJson, error, now, now), CancellationToken.None)
                .ConfigureAwait(false))
            LogLostLease(row.JobId);
    }

    private void LogLostLease(string jobId) => _logger.LogWarning("Ingestion job {JobId} lost its lease; its result is dropped.", jobId);

    /// <summary>The runner's classification; a classifier that throws makes the error permanent rather than ending the worker.</summary>
    private bool IsTransient(string jobId, Exception error)
    {
        try
        {
            return _runner.IsTransient(error);
        }
#pragma warning disable CA1031 // The app's IsTransient delegate threw; the job fails with its own error instead.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogError(
                "The IsTransient check threw {ExceptionType} for ingestion job {JobId}; the job's error is treated as permanent.",
                e.GetType().Name, jobId);
            return false;
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        return base.StopAsync(cancellationToken);
    }

    private void ThrowIfStopped()
    {
        if (_stopped) throw new InvalidOperationException("The ingestion queue has stopped.");
    }
}
