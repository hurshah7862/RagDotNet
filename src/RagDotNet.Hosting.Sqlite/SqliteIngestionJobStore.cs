namespace RagDotNet.Hosting;

/// <summary>An <see cref="IIngestionJobStore"/> on SQLite (stub).</summary>
public sealed class SqliteIngestionJobStore : IIngestionJobStore
{
    /// <summary>Creates the store (stub).</summary>
    /// <param name="connectionString">The connection string.</param>
    public SqliteIngestionJobStore(string connectionString) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <inheritdoc />
    public ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => throw new NotImplementedException();
}
