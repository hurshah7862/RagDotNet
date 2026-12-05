using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using RagDotNet.Access;
using RagDotNet.Configuration;
using RagDotNet.Core.Tests.Fakes;
using RagDotNet.Documents;
using RagDotNet.Filtering;
using RagDotNet.Hosting.Tests.Stores;
using RagDotNet.Ingestion;
using RagDotNet.Pipeline;
using RagDotNet.Retrieval;
using static RagDotNet.Core.Tests.Fakes.TestRag;

namespace RagDotNet.Hosting.Tests;

/// <summary>Collects log messages, for the tests that check a warning.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
    }
}

public sealed partial class DurableIngestionJobQueueTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ragdotnet-durable-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly TimerCountingTimeProvider _timers;
    private readonly InMemoryIngestionJobStore _store = new();
    private readonly InMemoryVectorStore _vectors = new();
    private readonly List<DurableIngestionJobQueue> _queues = [];
    private readonly List<ListLogger<DurableIngestionJobQueue>> _logs = [];

    public DurableIngestionJobQueueTests() => _timers = new(_time);

    public ValueTask InitializeAsync() => default;

    public async ValueTask DisposeAsync()
    {
        foreach (var q in _queues)
        {
            await q.StopAsync(CancellationToken.None);
            q.Dispose();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private sealed record Engine(DurableIngestionJobQueue Queue, IRagAdmin Admin, ListLogger<DurableIngestionJobQueue> Log);

    /// <summary>An engine on the shared job store and vector store, like one app instance.</summary>
    private async Task<Engine> EngineAsync(
        IEmbeddingGenerator<string, Embedding<float>>? embedder = null, Action<IngestionQueueOptions>? configure = null,
        Action<RagOptions>? rag = null, bool start = true, string? instance = null)
    {
        var builder = new RagPipelineBuilder()
            .UseEmbeddingGenerator(embedder ?? new FakeEmbeddingGenerator(64))
            .UseChatClient(new FakeChatClient())
            .UseVectorStore(_vectors, "test", 64);
        if (rag is not null) builder.Configure(rag);
        var admin = builder.BuildAdmin();
        var options = new IngestionQueueOptions { PollInterval = Poll, LeaseDuration = Lease, InstanceId = instance ?? "engine-" + _queues.Count };
        configure?.Invoke(options);
        var wrapped = Options.Create(options);
        var log = new ListLogger<DurableIngestionJobQueue>();
        _logs.Add(log);
        var queue = new DurableIngestionJobQueue(_store, new IngestionJobRunner(admin, wrapped), wrapped, _timers, log);
        _queues.Add(queue);
        if (start) await queue.StartAsync(Ct);
        return new Engine(queue, admin, log);
    }

    private static GatedEmbeddingGenerator Gated(string word = "") =>
        new(new FakeEmbeddingGenerator(64), batch => batch.Any(t => t.Contains(word, StringComparison.Ordinal)));

    private static IngestionJob Job(string id, string documentId, string text = "alpha beta gamma", AccessScope? scope = null) =>
        new(id, Md(documentId, text), scope);

    /// <summary>
    /// Polls a job's status until it matches, advancing the fake clock by <paramref name="step"/> (default: no advance) between
    /// polls, so workers idling on <c>PollInterval</c> and retry waits move on.
    /// </summary>
    private async Task<IngestionJobStatus> WaitForAsync(
        IIngestionJobQueue queue, string jobId, IngestionJobState state, Func<IngestionJobStatus, bool>? also = null, TimeSpan? step = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var status = await queue.GetStatusAsync(jobId, Ct);
            if (status is not null && status.State == state && (also is null || also(status))) return status;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Job {jobId} did not reach {state}; it is {status?.State.ToString() ?? "unknown"} after {status?.Attempts} attempt(s) ({status?.Error}). {await DiagnosticsAsync(jobId)}");
            if (step is { } s) _time.Advance(s);
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>The job's row, the fake clock and every engine's log, for a timeout message.</summary>
    private async Task<string> DiagnosticsAsync(string jobId)
    {
        var row = await _store.GetAsync(jobId, CancellationToken.None);
        var logs = _logs.Select((l, i) =>
        {
            lock (l.Entries) return $"engine-{i}: " + string.Join(" | ", l.Entries.Select(e => $"{e.Level}: {e.Message}"));
        });
        return $"Now {_time.GetUtcNow():O}. Row: {(row is null ? "none" : (row with { Content = null }).ToString())}. Logs: {string.Join(" || ", logs)}";
    }

    private static async Task<int> DocumentCountAsync(IRagAdmin admin) => (await admin.GetStatsAsync(Ct)).Partitions.Sum(p => p.DocumentCount);

    private static async Task<IReadOnlyList<RetrievedChunk>> FindAsync(IRagAdmin admin, string query, AccessScope? scope = null) =>
        await admin.ForScope(scope).RetrieveAsync(query, cancellationToken: Ct);

    [Fact]
    public async Task Enqueued_stream_job_succeeds_with_its_result()
    {
        var (queue, admin, _) = await EngineAsync();

        await queue.EnqueueAsync(Job("j1", "d"), Ct);

        var status = await WaitForAsync(queue, "j1", IngestionJobState.Succeeded);
        Assert.Equal(1, status.Attempts);
        Assert.Equal("d", status.DocumentId);
        Assert.Equal(IngestStatus.Created, status.Result!.Status);
        Assert.True(status.Result.ChunkCount > 0);
        Assert.Null(status.Error);
        Assert.Equal("d", Assert.Single(await FindAsync(admin, "alpha")).DocumentId);
    }

    [Fact]
    public async Task Unknown_job_has_no_status_and_cannot_be_cancelled()
    {
        var (queue, _, _) = await EngineAsync();

        Assert.Null(await queue.GetStatusAsync("nope", Ct));
        Assert.False(await queue.CancelAsync("nope", Ct));
    }

    [Fact]
    public async Task File_job_reads_its_path_when_it_runs()
    {
        var (queue, admin, _) = await EngineAsync();
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "doc.md");
        await File.WriteAllTextAsync(path, "# Doc\n\nalpha beta gamma", Ct);

        await queue.EnqueueAsync(new IngestionJob("j1", DocumentSource.FromFile(path, "d"), null), Ct);

        await WaitForAsync(queue, "j1", IngestionJobState.Succeeded);
        Assert.Null((await _store.GetAsync("j1", Ct))!.Content);
        Assert.Equal("d", Assert.Single(await FindAsync(admin, "alpha")).DocumentId);
    }

    [Fact]
    public async Task Enqueue_before_start_initializes_the_store()
    {
        var (queue, _, _) = await EngineAsync(start: false);

        await queue.EnqueueAsync(Job("j1", "d"), Ct);
        await queue.StartAsync(Ct);

        await WaitForAsync(queue, "j1", IngestionJobState.Succeeded, step: Poll);
    }

    [Fact]
    public async Task Captured_content_and_metadata_ignore_later_changes()
    {
        var (queue, admin, _) = await EngineAsync(start: false, rag: o => o.Metadata.Add<string>("tag"));
        var source = Md("d", "alpha beta gamma", new Dictionary<string, object?> { ["tag"] = "x" });

        await queue.EnqueueAsync(new IngestionJob("j1", source, null), Ct);
        source.Metadata["tag"] = "y";
        await source.Stream!.DisposeAsync();
        await queue.StartAsync(Ct);

        await WaitForAsync(queue, "j1", IngestionJobState.Succeeded, step: Poll);
        var hit = Assert.Single(await FindAsync(admin, "alpha", AccessScope.Unpartitioned(RagFilter.Eq("tag", "x"))));
        Assert.Equal("d", hit.DocumentId);
    }

    [Fact]
    public async Task Transient_error_retries_with_doubling_delay()
    {
        var (queue, _, _) = await EngineAsync(new FlakyEmbeddingGenerator(2));

        await queue.EnqueueAsync(Job("j1", "d"), Ct);

        var first = await WaitForAsync(queue, "j1", IngestionJobState.Queued, s => s.Attempts == 1);
        Assert.StartsWith("HttpRequestException:", first.Error);
        var row = (await _store.GetAsync("j1", Ct))!;
        Assert.Equal(TimeSpan.FromSeconds(1), row.NotBefore - row.UpdatedAt);

        await WaitForAsync(queue, "j1", IngestionJobState.Queued, s => s.Attempts == 2, step: Poll);
        row = (await _store.GetAsync("j1", Ct))!;
        Assert.Equal(TimeSpan.FromSeconds(2), row.NotBefore - row.UpdatedAt);

        var done = await WaitForAsync(queue, "j1", IngestionJobState.Succeeded, step: Poll);
        Assert.Equal(3, done.Attempts);
    }

    [Fact]
    public async Task Permanent_error_fails_after_one_attempt()
    {
        var (queue, _, _) = await EngineAsync();

        await queue.EnqueueAsync(new IngestionJob("j1", new DocumentSource("d", new MemoryStream([1, 2, 3]), "d.xyz"), null), Ct);

        var failed = await WaitForAsync(queue, "j1", IngestionJobState.Failed);
        Assert.Equal(1, failed.Attempts);
        Assert.StartsWith("UnsupportedDocumentException: ", failed.Error);
        Assert.Null((await _store.GetAsync("j1", Ct))!.Content);
    }

    [Fact]
    public async Task Transient_error_on_the_last_attempt_fails()
    {
        var (queue, _, _) = await EngineAsync(new FlakyEmbeddingGenerator(int.MaxValue), o => o.MaxAttempts = 2);

        await queue.EnqueueAsync(Job("j1", "d"), Ct);

        var failed = await WaitForAsync(queue, "j1", IngestionJobState.Failed, step: Poll);
        Assert.Equal(2, failed.Attempts);
        Assert.StartsWith("HttpRequestException:", failed.Error);
    }

    [Fact]
    public async Task Throwing_IsTransient_fails_with_the_original_error()
    {
        var (queue, _, log) = await EngineAsync(new FlakyEmbeddingGenerator(1), o => o.IsTransient = _ => throw new InvalidOperationException("boom"));

        await queue.EnqueueAsync(Job("j1", "d"), Ct);

        var failed = await WaitForAsync(queue, "j1", IngestionJobState.Failed);
        Assert.Equal(1, failed.Attempts);
        Assert.StartsWith("HttpRequestException:", failed.Error);
        lock (log.Entries) Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("IsTransient", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Retry_wait_survives_a_restart()
    {
        var a = await EngineAsync(new FlakyEmbeddingGenerator(1), o => o.RetryDelay = TimeSpan.FromMinutes(1));
        await a.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        await WaitForAsync(a.Queue, "j1", IngestionJobState.Queued, s => s.Attempts == 1);
        await a.Queue.StopAsync(Ct);

        var b = await EngineAsync(configure: o => o.RetryDelay = TimeSpan.FromMinutes(1));
        var done = await WaitForAsync(b.Queue, "j1", IngestionJobState.Succeeded, step: TimeSpan.FromSeconds(10));

        Assert.Equal(2, done.Attempts);
        Assert.Equal("d", Assert.Single(await FindAsync(b.Admin, "alpha")).DocumentId);
    }

    [Fact]
    public async Task Damaged_scope_fails_without_running()
    {
        var row = await JobRecords.CaptureAsync(Job("j1", "d"), _time.GetUtcNow(), Ct) with { ScopeJson = "{}" };
        await _store.InitializeAsync(Ct);
        await _store.InsertAsync(row, Ct);

        var (queue, admin, _) = await EngineAsync();

        var failed = await WaitForAsync(queue, "j1", IngestionJobState.Failed, step: Poll);
        Assert.StartsWith("InvalidScope: ", failed.Error);
        Assert.Equal(0, await DocumentCountAsync(admin));
    }

    [Fact]
    public async Task Job_runs_under_its_stored_scope()
    {
        var (queue, admin, _) = await EngineAsync(rag: o =>
        {
            o.Metadata.Add<string>("tenant");
            o.PartitionKeys.Add("tenant");
        });

        await queue.EnqueueAsync(Job("j1", "d", scope: TestScopes.Tenant("acme")), Ct);

        await WaitForAsync(queue, "j1", IngestionJobState.Succeeded);
        Assert.Single(await FindAsync(admin, "alpha", TestScopes.Tenant("acme")));
        Assert.Empty(await FindAsync(admin, "alpha", TestScopes.Tenant("other")));
    }

    [Fact]
    public async Task Newer_succeeded_supersedes_older_retrying_job()
    {
        var (queue, admin, _) = await EngineAsync(new FlakyEmbeddingGenerator(1), o => o.RetryDelay = TimeSpan.FromMinutes(1));

        await queue.EnqueueAsync(Job("old", "d", "alpha old text"), Ct);
        await WaitForAsync(queue, "old", IngestionJobState.Queued, s => s.Attempts == 1);
        await queue.EnqueueAsync(Job("new", "d", "alpha new text"), Ct);
        await WaitForAsync(queue, "new", IngestionJobState.Succeeded);

        var superseded = await WaitForAsync(queue, "old", IngestionJobState.Cancelled, step: TimeSpan.FromSeconds(10));
        Assert.Equal("Superseded: job new, enqueued later for the same document, has already succeeded.", superseded.Error);
        Assert.Contains("new", Assert.Single(await FindAsync(admin, "alpha")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Finished_job_clears_content_and_expires_after_retention()
    {
        var (queue, _, _) = await EngineAsync(configure: o => o.StatusRetention = TimeSpan.FromMinutes(1));

        await queue.EnqueueAsync(Job("j1", "d"), Ct);
        await WaitForAsync(queue, "j1", IngestionJobState.Succeeded);
        Assert.Null((await _store.GetAsync("j1", Ct))!.Content);

        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(await queue.GetStatusAsync("j1", Ct));
        Assert.Null(await _store.GetAsync("j1", Ct));
    }

    [Fact]
    public async Task Full_queue_waits_for_room_and_honours_cancellation()
    {
        var (queue, _, _) = await EngineAsync(configure: o => o.Capacity = 1, start: false);
        await queue.EnqueueAsync(Job("j1", "d1"), Ct);

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var cancelled = queue.EnqueueAsync(Job("j2", "d2"), cts.Token).AsTask();
            await Task.Delay(100, Ct);
            Assert.False(cancelled.IsCompleted);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }

        Assert.Null(await queue.GetStatusAsync("j2", Ct));

        var waiting = queue.EnqueueAsync(Job("j3", "d3"), Ct).AsTask();
        await Task.Delay(100, Ct);
        Assert.False(waiting.IsCompleted);
        Assert.True(await queue.CancelAsync("j1", Ct));
        while (!waiting.IsCompleted)
        {
            _time.Advance(Poll);
            await Task.Delay(10, Ct);
        }

        await waiting;
        Assert.Equal(IngestionJobState.Queued, (await queue.GetStatusAsync("j3", Ct))!.State);
    }

    [Fact]
    public async Task Duplicate_job_id_throws_ArgumentException()
    {
        var (queue, _, _) = await EngineAsync(start: false);
        await queue.EnqueueAsync(Job("j1", "d"), Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => queue.EnqueueAsync(Job("j1", "d"), Ct).AsTask());
    }

    [Fact]
    public async Task Enqueue_after_stop_throws_InvalidOperationException()
    {
        var (queue, _, _) = await EngineAsync();
        await queue.StopAsync(Ct);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(Job("j1", "d"), Ct).AsTask());
        Assert.Equal("The ingestion queue has stopped.", e.Message);
    }
}
