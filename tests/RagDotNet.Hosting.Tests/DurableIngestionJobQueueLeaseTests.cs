using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RagDotNet.Core.Tests.Fakes;

namespace RagDotNet.Hosting.Tests;

/// <summary>Records the peak number of concurrent embedding calls whose batch contains a word, with a short delay to widen the window.</summary>
internal sealed class ConcurrencyProbe(string word) : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly FakeEmbeddingGenerator _inner = new(64);
    private int _current;
    private int _peak;

    public int Peak => Volatile.Read(ref _peak);

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values.ToList();
        if (!list.Any(t => t.Contains(word, StringComparison.Ordinal))) return await _inner.GenerateAsync(list, options, cancellationToken);
        var now = Interlocked.Increment(ref _current);
        int peak;
        while (now > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, now, peak) != peak)
        {
        }

        try
        {
            await Task.Delay(50, cancellationToken);
            return await _inner.GenerateAsync(list, options, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _current);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

    public void Dispose() => _inner.Dispose();
}

public sealed partial class DurableIngestionJobQueueTests
{
    // A property, not a field: static field initializers in different partial files run in no defined order, so a field
    // could read Lease before it is set.
    private static TimeSpan Renewal => Lease / 3;

    /// <summary>Inserts a job straight into the store and claims it as an instance that then dies.</summary>
    private async Task ClaimAsDeadAsync(string jobId, string documentId)
    {
        await _store.InitializeAsync(Ct);
        await _store.InsertAsync(await JobRecords.CaptureAsync(Job(jobId, documentId), _time.GetUtcNow(), Ct), Ct);
        var now = _time.GetUtcNow();
        Assert.NotNull(await _store.TryClaimAsync("dead", now, now + Lease, Ct));
    }

    [Fact]
    public async Task Restart_mid_attempt_requeues_and_the_next_engine_runs_it()
    {
        var gated = Gated();
        var a = await EngineAsync(gated);
        await a.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await a.Queue.StopAsync(Ct);

        var row = (await _store.GetAsync("j1", Ct))!;
        Assert.Equal(IngestionJobState.Queued, row.State);
        Assert.Equal(0, row.Attempts);
        Assert.Null(row.LeaseOwner);

        var b = await EngineAsync();
        var done = await WaitForAsync(b.Queue, "j1", IngestionJobState.Succeeded, step: Poll);
        Assert.Equal(1, done.Attempts);
    }

    [Fact]
    public async Task Crashed_instance_lease_lapses_and_another_engine_reclaims()
    {
        await ClaimAsDeadAsync("j1", "d");

        var b = await EngineAsync();

        var done = await WaitForAsync(b.Queue, "j1", IngestionJobState.Succeeded, step: Poll);
        Assert.Equal(2, done.Attempts);
        Assert.True(_time.GetUtcNow() >= (await _store.GetAsync("j1", Ct))!.UpdatedAt);
    }

    [Fact]
    public async Task Lost_lease_drops_the_stale_result()
    {
        var gated = Gated();
        var a = await EngineAsync(gated);
        await a.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var taken = (await _store.GetAsync("j1", Ct))! with { LeaseOwner = "other", LeaseExpiresAt = _time.GetUtcNow().AddHours(1), Attempts = 2 };
        _store.Put(taken);

        gated.Gate.SetResult();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (a.Log.Entries)
                if (a.Log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message == "Ingestion job j1 lost its lease; its result is dropped.")) break;
            Assert.True(DateTime.UtcNow < deadline, "No lost-lease warning was logged.");
            await Task.Delay(10, Ct);
        }

        AssertRow(taken, await _store.GetAsync("j1", Ct));
    }

    private static void AssertRow(StoredIngestionJob expected, StoredIngestionJob? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected with { Content = null }, actual with { Content = null });
    }

    [Fact]
    public async Task Lease_is_renewed_while_an_attempt_runs()
    {
        _store.RenewLatency = TimeSpan.FromMilliseconds(100);
        var gated = Gated();
        var a = await EngineAsync(gated);
        var b = await EngineAsync(start: false);
        await a.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await b.Queue.StartAsync(Ct); // only now, so it cannot claim the job before A does

        for (var i = 0; i < 6; i++)
        {
            // Advance only once the engine waits for renewal i + 1; advancing earlier would schedule that wait from the
            // later time, and this advance would not end it.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (_timers.Created(Renewal) <= i)
            {
                Assert.True(DateTime.UtcNow < deadline, $"The engine did not wait for renewal {i + 1}. " + await DiagnosticsAsync("j1"));
                await Task.Delay(10, Ct);
            }

            _time.Advance(Renewal);
            deadline = DateTime.UtcNow.AddSeconds(10);
            while ((await _store.GetAsync("j1", Ct))!.LeaseExpiresAt <= _time.GetUtcNow() + Lease - Renewal)
            {
                Assert.True(DateTime.UtcNow < deadline, "The lease was not renewed. " + await DiagnosticsAsync("j1"));
                await Task.Delay(10, Ct);
            }
        }

        var row = (await _store.GetAsync("j1", Ct))!;
        Assert.Equal(a.Queue.InstanceId, row.LeaseOwner);
        Assert.Equal(1, row.Attempts);
        gated.Gate.SetResult();
        await WaitForAsync(a.Queue, "j1", IngestionJobState.Succeeded);
    }

    [Fact]
    public async Task Cancel_queued_job_never_runs()
    {
        var (queue, admin, _) = await EngineAsync(start: false);
        await queue.EnqueueAsync(Job("j1", "d"), Ct);

        Assert.True(await queue.CancelAsync("j1", Ct));
        await queue.StartAsync(Ct);
        _time.Advance(Poll);
        await Task.Delay(200, Ct);

        Assert.Equal(IngestionJobState.Cancelled, (await queue.GetStatusAsync("j1", Ct))!.State);
        Assert.Equal(0, await DocumentCountAsync(admin));
    }

    [Fact]
    public async Task Cancel_running_job_on_its_own_engine_stops_at_once()
    {
        var gated = Gated();
        var (queue, _, _) = await EngineAsync(gated);
        await queue.EnqueueAsync(Job("j1", "d"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(await queue.CancelAsync("j1", Ct));

        var cancelled = await WaitForAsync(queue, "j1", IngestionJobState.Cancelled);
        Assert.Equal(1, cancelled.Attempts);
    }

    [Fact]
    public async Task Cancel_running_job_on_another_engine_stops_at_the_next_renewal()
    {
        var gated = Gated();
        var a = await EngineAsync(gated);
        var b = await EngineAsync(start: false);
        await a.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(await b.Queue.CancelAsync("j1", Ct));
        await Task.Delay(100, Ct);
        Assert.Equal(IngestionJobState.Running, (await b.Queue.GetStatusAsync("j1", Ct))!.State);

        _time.Advance(Renewal);

        await WaitForAsync(b.Queue, "j1", IngestionJobState.Cancelled);
    }

    [Fact]
    public async Task Cancel_finished_job_returns_false()
    {
        var (queue, _, _) = await EngineAsync();
        await queue.EnqueueAsync(Job("j1", "d"), Ct);
        await WaitForAsync(queue, "j1", IngestionJobState.Succeeded);

        Assert.False(await queue.CancelAsync("j1", Ct));
        Assert.Equal(IngestionJobState.Succeeded, (await queue.GetStatusAsync("j1", Ct))!.State);
    }

    [Fact]
    public async Task Claimed_job_with_cancel_requested_ends_cancelled_without_running()
    {
        await ClaimAsDeadAsync("j1", "d");
        Assert.Equal(CancelRequestResult.Requested, await _store.RequestCancelAsync("j1", _time.GetUtcNow(), Ct));

        var (queue, admin, _) = await EngineAsync();

        await WaitForAsync(queue, "j1", IngestionJobState.Cancelled, step: Poll);
        Assert.Equal(0, await DocumentCountAsync(admin));
    }

    [Fact]
    public async Task Pause_on_one_engine_stops_claims_on_another_and_resume_lets_them_run()
    {
        var a = await EngineAsync();
        var b = await EngineAsync();

        await a.Queue.PauseAsync(Ct);
        await b.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(Poll);
            await Task.Delay(20, Ct);
        }

        var held = (await b.Queue.GetStatusAsync("j1", Ct))!;
        Assert.Equal(IngestionJobState.Queued, held.State);
        Assert.Equal(0, held.Attempts);

        await a.Queue.ResumeAsync(Ct);
        await WaitForAsync(b.Queue, "j1", IngestionJobState.Succeeded, step: Poll);
    }

    [Fact]
    public async Task PauseAsync_waits_for_an_attempt_running_on_another_engine()
    {
        var gated = Gated();
        var a = await EngineAsync(gated);
        var b = await EngineAsync(start: false);
        await a.Queue.EnqueueAsync(Job("j1", "d"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var pause = b.Queue.PauseAsync(Ct).AsTask();
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(Poll);
            await Task.Delay(20, Ct);
        }

        Assert.False(pause.IsCompleted);

        gated.Gate.SetResult();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!pause.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "PauseAsync did not return after the attempt finished.");
            _time.Advance(Poll);
            await Task.Delay(10, Ct);
        }

        await pause;
        Assert.Equal(IngestionJobState.Succeeded, (await b.Queue.GetStatusAsync("j1", Ct))!.State);
    }

    [Fact]
    public async Task PauseAsync_cancelled_leaves_the_queue_paused()
    {
        var gated = Gated("alpha");
        var a = await EngineAsync(gated);
        var b = await EngineAsync(start: false);
        await a.Queue.EnqueueAsync(Job("j1", "d1"), Ct);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await b.Queue.StartAsync(Ct);

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var pause = b.Queue.PauseAsync(cts.Token).AsTask();
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pause);
        }

        await b.Queue.EnqueueAsync(Job("j2", "d2", "delta epsilon"), Ct);
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(Poll);
            await Task.Delay(20, Ct);
        }

        Assert.Equal(IngestionJobState.Queued, (await b.Queue.GetStatusAsync("j2", Ct))!.State);
        gated.Gate.SetResult();
        await b.Queue.ResumeAsync(Ct);
        await WaitForAsync(b.Queue, "j2", IngestionJobState.Succeeded, step: Poll);
    }

    [Fact]
    public async Task Same_document_never_runs_on_two_engines_at_once()
    {
        var probe = new ConcurrencyProbe("sameword");
        var a = await EngineAsync(probe, o => o.Concurrency = 2);
        var b = await EngineAsync(probe, o => o.Concurrency = 2);

        for (var i = 0; i < 3; i++)
        {
            await a.Queue.EnqueueAsync(Job($"s{i}a", "same", $"sameword version {i}a"), Ct);
            await b.Queue.EnqueueAsync(Job($"o{i}", $"other{i}", $"otherword {i}"), Ct);
        }

        var ids = Enumerable.Range(0, 3).SelectMany(i => new[] { $"s{i}a", $"o{i}" }).ToList();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var states = await Task.WhenAll(ids.Select(async id => (await a.Queue.GetStatusAsync(id, Ct))!.State));
            if (states.All(s => s is IngestionJobState.Succeeded or IngestionJobState.Cancelled)) break;
            Assert.True(DateTime.UtcNow < deadline, "Jobs did not finish: " + string.Join(", ", states));
            _time.Advance(Poll);
            await Task.Delay(20, Ct);
        }

        Assert.Equal(1, probe.Peak);
        Assert.Equal(IngestionJobState.Succeeded, (await a.Queue.GetStatusAsync("s2a", Ct))!.State);
    }
}
