namespace RagDotNet.Hosting;

/// <summary>
/// One ingestion job as an <see cref="IIngestionJobStore"/> keeps it: the captured document, its scope, its status and its
/// scheduling. The durable queue writes and reads these; a store only persists them and never interprets the JSON columns.
/// </summary>
public sealed record StoredIngestionJob
{
    /// <summary>The job's id, unique within the store.</summary>
    public required string JobId { get; init; }

    /// <summary>Enqueue order, assigned by the store on insert (0 before); higher is newer.</summary>
    public long Sequence { get; init; }

    /// <summary>The document within its partition: jobs with the same key write the same document.</summary>
    public required string DocumentKey { get; init; }

    /// <summary>The document's id.</summary>
    public required string DocumentId { get; init; }

    /// <summary>The file name, used for format detection.</summary>
    public required string FileName { get; init; }

    /// <summary>The MIME content type, if known.</summary>
    public string? ContentType { get; init; }

    /// <summary>The title override, if any.</summary>
    public string? Title { get; init; }

    /// <summary>The document's metadata as JSON, with typed values.</summary>
    public required string MetadataJson { get; init; }

    /// <summary>The content of a stream source, read in full at enqueue; null for a file source and once the job has finished.</summary>
#pragma warning disable CA1819 // A row's content is a byte array; stores bind it directly.
    public byte[]? Content { get; init; }
#pragma warning restore CA1819

    /// <summary>The path of a file source; null for a stream source.</summary>
    public string? FilePath { get; init; }

    /// <summary>The caller's access scope as JSON (<see cref="RagJson.Options"/>); null means full access.</summary>
    public string? ScopeJson { get; init; }

    /// <summary>The job's state.</summary>
    public IngestionJobState State { get; init; }

    /// <summary>How many attempts have started.</summary>
    public int Attempts { get; init; }

    /// <summary>The ingest result as JSON, once the job has succeeded.</summary>
    public string? ResultJson { get; init; }

    /// <summary>The last attempt's error, as <c>"{ExceptionType}: {Message}"</c>.</summary>
    public string? Error { get; init; }

    /// <summary>When the status last changed.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>A queued job is not claimed before this time (the retry delay).</summary>
    public DateTimeOffset NotBefore { get; init; }

    /// <summary>The instance whose lease the job is running under, while running.</summary>
    public string? LeaseOwner { get; init; }

    /// <summary>When the running job's lease lapses unless renewed.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; init; }

    /// <summary>Whether a cancel was requested while the job was running.</summary>
    public bool CancelRequested { get; init; }
}

/// <summary>
/// A status a lease holder writes with <see cref="IIngestionJobStore.UpdateAsync"/>. A finished state (succeeded, failed or
/// cancelled) clears the job's content and lease; <see cref="IngestionJobState.Queued"/> clears the lease and sets
/// <see cref="NotBefore"/>.
/// </summary>
/// <param name="State">The new state.</param>
/// <param name="ResultJson">The result as JSON, for a succeeded job.</param>
/// <param name="Error">The error, or null.</param>
/// <param name="UpdatedAt">When the status changed.</param>
/// <param name="NotBefore">For a queued job, when it may be claimed again.</param>
public sealed record IngestionJobUpdate(
    IngestionJobState State, string? ResultJson, string? Error, DateTimeOffset UpdatedAt, DateTimeOffset NotBefore);

/// <summary>The outcome of <see cref="IIngestionJobStore.RenewAsync"/>.</summary>
public enum LeaseRenewal
{
    /// <summary>The lease was extended.</summary>
    Held,

    /// <summary>The lease was extended, and a cancel has been requested for the job.</summary>
    CancelRequested,

    /// <summary>The lease is no longer this owner's (it lapsed, or another instance claimed the job); nothing was changed.</summary>
    Lost,
}

/// <summary>The outcome of <see cref="IIngestionJobStore.RequestCancelAsync"/>.</summary>
public enum CancelRequestResult
{
    /// <summary>The job is unknown or already finished; nothing was changed.</summary>
    NotCancellable,

    /// <summary>The job was queued and is now cancelled.</summary>
    Cancelled,

    /// <summary>The job is running; its cancel flag is set for the instance running it.</summary>
    Requested,
}
