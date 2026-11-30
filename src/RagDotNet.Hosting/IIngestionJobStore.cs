namespace RagDotNet.Hosting;

/// <summary>
/// Where the durable ingestion queue keeps its jobs. Register one with <c>UseIngestionJobStore</c>, or use a ready-made store
/// such as <c>RagDotNet.Hosting.Sqlite</c>. The queue owns every rule (retries, leases, cancel, pause, supersede and retention);
/// a store persists rows and makes each operation atomic, because several app instances may share it.
/// </summary>
/// <remarks>
/// Times are passed in by the queue, so a store never reads a clock. A lease is live while <c>LeaseExpiresAt &gt; now</c>.
/// "Finished" means <see cref="IngestionJobState.Succeeded"/>, <see cref="IngestionJobState.Failed"/> or
/// <see cref="IngestionJobState.Cancelled"/>.
/// </remarks>
public interface IIngestionJobStore
{
    /// <summary>Creates the store's schema if it is missing. Idempotent, and safe to call from several instances at once.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the store is ready.</returns>
    ValueTask InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Inserts a new job, ignoring its <see cref="StoredIngestionJob.Sequence"/> and assigning a higher one than any before.</summary>
    /// <param name="job">The job.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The assigned sequence.</returns>
    /// <exception cref="ArgumentException">A job with the same id exists.</exception>
    ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default);

    /// <summary>Gets a job.</summary>
    /// <param name="jobId">The job id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The job, or null if unknown.</returns>
    ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>Counts the jobs that are queued or running.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The count.</returns>
    ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims the next job: the lowest sequence among jobs that are queued with <c>NotBefore &lt;= now</c>, or running
    /// with a lapsed lease, whose document key has no other job running with a live lease, and only while the queue is not paused.
    /// The claim sets the job running, increments its attempts, and gives <paramref name="owner"/> the lease until
    /// <paramref name="leaseUntil"/>, in one step: two claimers never get the same job. Ordered against
    /// <see cref="SetPausedAsync"/>: a claim that returns a job after a pause has been set is impossible, and a claim that
    /// raced it is counted by any <see cref="CountRunningAsync"/> that starts after the pause returns.
    /// </summary>
    /// <param name="owner">The claiming instance.</param>
    /// <param name="now">The current time.</param>
    /// <param name="leaseUntil">When the lease lapses unless renewed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The claimed job as stored after the claim, or null when none is ready.</returns>
    ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);

    /// <summary>Extends a live lease held by <paramref name="owner"/>, and reports whether a cancel was requested.</summary>
    /// <param name="jobId">The job id.</param>
    /// <param name="owner">The instance that holds the lease.</param>
    /// <param name="now">The current time; a lease that lapsed at or before it is lost.</param>
    /// <param name="leaseUntil">The new lapse time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="LeaseRenewal.Lost"/> if the job is not running under a live lease of this owner.</returns>
    ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a running job's new status, only if it is still running under <paramref name="owner"/>'s lease (live or not, as long
    /// as nobody claimed it since). A finished state clears the content and the lease; a queued state clears the lease and sets
    /// <c>NotBefore</c>. Attempts are unchanged.
    /// </summary>
    /// <param name="jobId">The job id.</param>
    /// <param name="owner">The instance that holds the lease.</param>
    /// <param name="update">The new status.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if written; false if the job is no longer this owner's.</returns>
    ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a queued job (it becomes cancelled, with its content cleared and <c>UpdatedAt</c> set to <paramref name="now"/>), or
    /// sets the cancel flag of a running one.
    /// </summary>
    /// <param name="jobId">The job id.</param>
    /// <param name="now">The current time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What happened.</returns>
    ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Finds a succeeded job for the same document key with a higher sequence.</summary>
    /// <param name="documentKey">The document key.</param>
    /// <param name="sequence">The sequence to compare with.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>That job's id, or null.</returns>
    ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default);

    /// <summary>Pauses or resumes claiming for every instance sharing the store. See <see cref="TryClaimAsync"/> for the ordering a pause needs.</summary>
    /// <param name="paused">True to pause.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the change is stored.</returns>
    ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default);

    /// <summary>Counts the jobs running under a live lease.</summary>
    /// <param name="now">The current time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The count.</returns>
    ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a running job held by <paramref name="owner"/> back in the queue, as if its current attempt had not started: queued,
    /// attempts decremented, lease cleared, <c>NotBefore</c> and <c>UpdatedAt</c> set to <paramref name="now"/>. Used on shutdown.
    /// </summary>
    /// <param name="jobId">The job id.</param>
    /// <param name="owner">The instance that holds the lease.</param>
    /// <param name="now">The current time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if released; false if the job is no longer this owner's.</returns>
    ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Deletes finished jobs whose <c>UpdatedAt</c> is at or before <paramref name="cutoff"/>.</summary>
    /// <param name="cutoff">The cutoff.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How many were deleted.</returns>
    ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);
}
