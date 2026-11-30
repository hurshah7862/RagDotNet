namespace RagDotNet.Hosting.Tests.Stores;

/// <summary>A test store: every operation under one lock. The engine tests use it, and it runs the shared store suite.</summary>
internal sealed class InMemoryIngestionJobStore : IIngestionJobStore
{
    /// <summary>Overwrites a row directly, to plant a foreign lease or damage a field.</summary>
    public void Put(StoredIngestionJob row) => throw new NotImplementedException();

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => throw new NotImplementedException();
}
