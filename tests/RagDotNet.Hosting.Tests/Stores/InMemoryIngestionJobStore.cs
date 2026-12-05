namespace RagDotNet.Hosting.Tests.Stores;

/// <summary>A test store: every operation under one lock. The engine tests use it, and it runs the shared store suite.</summary>
internal sealed class InMemoryIngestionJobStore : IIngestionJobStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, StoredIngestionJob> _rows = new(StringComparer.Ordinal);
    private long _sequence;
    private bool _paused;
    private bool _initialized;

    /// <summary>The recorded schema version; null when none is recorded.</summary>
    public int? SchemaVersion { get; set; }

    private static bool IsFinished(IngestionJobState state) =>
        state is IngestionJobState.Succeeded or IngestionJobState.Failed or IngestionJobState.Cancelled;

    private static bool IsLive(StoredIngestionJob row, DateTimeOffset now) =>
        row.State == IngestionJobState.Running && row.LeaseExpiresAt > now;

    /// <summary>Overwrites a row directly, to plant a foreign lease or damage a field.</summary>
    public void Put(StoredIngestionJob row)
    {
        lock (_gate) _rows[row.JobId] = row;
    }

    private void Check()
    {
        if (!_initialized) throw new InvalidOperationException("The store is not initialized.");
    }

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (SchemaVersion > 1) throw new RagDotNet.Storage.RagFormatException("The in-memory test job store", SchemaVersion.Value, 1);
            SchemaVersion = 1;
            _initialized = true;
        }

        return default;
    }

    public ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            if (_rows.ContainsKey(job.JobId)) throw new ArgumentException($"A job with id '{job.JobId}' exists.", nameof(job));
            var sequence = ++_sequence;
            _rows[job.JobId] = job with { Sequence = sequence };
            return new(sequence);
        }
    }

    public ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            return new(_rows.GetValueOrDefault(jobId));
        }
    }

    public ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            return new(_rows.Values.Count(r => !IsFinished(r.State)));
        }
    }

    public ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            if (_paused) return new((StoredIngestionJob?)null);
            var next = _rows.Values
                .Where(r => (r.State == IngestionJobState.Queued && r.NotBefore <= now)
                            || (r.State == IngestionJobState.Running && r.LeaseExpiresAt <= now))
                .Where(r => !_rows.Values.Any(o => o.JobId != r.JobId && o.DocumentKey == r.DocumentKey && IsLive(o, now)))
                .OrderBy(r => r.Sequence)
                .FirstOrDefault();
            if (next is null) return new((StoredIngestionJob?)null);
            var claimed = next with
            {
                State = IngestionJobState.Running, Attempts = next.Attempts + 1, LeaseOwner = owner, LeaseExpiresAt = leaseUntil, UpdatedAt = now,
            };
            _rows[claimed.JobId] = claimed;
            return new(claimed);
        }
    }

    /// <summary>
    /// Real time a renewal takes to return after its write is visible, as a database round trip does; zero by default. A test
    /// sets it to make sure it does not race the engine, which starts waiting for the next renewal only once this returns.
    /// </summary>
    public TimeSpan RenewLatency { get; set; }

    public ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        LeaseRenewal result;
        lock (_gate)
        {
            Check();
            if (!_rows.TryGetValue(jobId, out var row) || row.LeaseOwner != owner || !IsLive(row, now)) return new(LeaseRenewal.Lost);
            _rows[jobId] = row with { LeaseExpiresAt = leaseUntil };
            result = row.CancelRequested ? LeaseRenewal.CancelRequested : LeaseRenewal.Held;
        }

        return RenewLatency <= TimeSpan.Zero ? new(result) : AfterLatencyAsync(result, cancellationToken);
    }

    private async ValueTask<LeaseRenewal> AfterLatencyAsync(LeaseRenewal result, CancellationToken cancellationToken)
    {
        await Task.Delay(RenewLatency, cancellationToken);
        return result;
    }

    public ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            if (!_rows.TryGetValue(jobId, out var row) || row.State != IngestionJobState.Running || row.LeaseOwner != owner) return new(false);
            var finished = IsFinished(update.State);
            _rows[jobId] = row with
            {
                State = update.State,
                ResultJson = update.ResultJson,
                Error = update.Error,
                UpdatedAt = update.UpdatedAt,
                NotBefore = update.NotBefore,
                Content = finished ? null : row.Content,
                LeaseOwner = null,
                LeaseExpiresAt = null,
            };
            return new(true);
        }
    }

    public ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            if (!_rows.TryGetValue(jobId, out var row) || IsFinished(row.State)) return new(CancelRequestResult.NotCancellable);
            if (row.State == IngestionJobState.Queued)
            {
                _rows[jobId] = row with { State = IngestionJobState.Cancelled, UpdatedAt = now, Content = null };
                return new(CancelRequestResult.Cancelled);
            }

            _rows[jobId] = row with { CancelRequested = true };
            return new(CancelRequestResult.Requested);
        }
    }

    public ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            return new(_rows.Values
                .Where(r => r.DocumentKey == documentKey && r.Sequence > sequence && r.State == IngestionJobState.Succeeded)
                .OrderBy(r => r.Sequence)
                .Select(r => r.JobId)
                .FirstOrDefault());
        }
    }

    public ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            _paused = paused;
        }

        return default;
    }

    public ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            return new(_rows.Values.Count(r => IsLive(r, now)));
        }
    }

    public ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            if (!_rows.TryGetValue(jobId, out var row) || row.State != IngestionJobState.Running || row.LeaseOwner != owner) return new(false);
            _rows[jobId] = row with
            {
                State = IngestionJobState.Queued, Attempts = row.Attempts - 1, LeaseOwner = null, LeaseExpiresAt = null, NotBefore = now, UpdatedAt = now,
            };
            return new(true);
        }
    }

    public ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Check();
            var old = _rows.Values.Where(r => IsFinished(r.State) && r.UpdatedAt <= cutoff).Select(r => r.JobId).ToList();
            foreach (var id in old) _rows.Remove(id);
            return new(old.Count);
        }
    }
}
