namespace RagDotNet.Hosting.Tests.Stores;

/// <summary>
/// The <see cref="IIngestionJobStore"/> contract, run against every store. A subclass supplies a fresh, empty, initialized
/// store per test, and a second handle on the same data for the race tests.
/// </summary>
public abstract class IngestionJobStoreTests : IAsyncLifetime
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private IIngestionJobStore? _store;

    protected IIngestionJobStore Store => _store ?? throw new InvalidOperationException("Not initialized.");

    /// <summary>A fresh, empty, initialized store.</summary>
    protected abstract ValueTask<IIngestionJobStore> CreateStoreAsync();

    /// <summary>A second store object on the same data as <see cref="Store"/>; the in-memory store returns the same instance.</summary>
    protected virtual ValueTask<IIngestionJobStore> OpenSecondHandleAsync() => new(Store);

    /// <summary>The schema version <see cref="Store"/> recorded, read directly rather than through the contract; null when none is recorded.</summary>
    protected abstract ValueTask<int?> ReadSchemaVersionAsync();

    /// <summary>Sets the recorded schema version directly; null removes it, as in tables created by 1.0.0-preview.8.</summary>
    protected abstract ValueTask WriteSchemaVersionAsync(int? version);

    public virtual async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public virtual ValueTask DisposeAsync() => (_store as IAsyncDisposable)?.DisposeAsync() ?? default;

    protected static StoredIngestionJob NewJob(string id, string documentKey = "k", DateTimeOffset? notBefore = null) => new()
    {
        JobId = id,
        DocumentKey = documentKey,
        DocumentId = "doc-" + id,
        FileName = id + ".md",
        ContentType = "text/markdown",
        Title = "Title " + id,
        MetadataJson = """{"a":{"int":1}}""",
        Content = [1, 2, 3],
        ScopeJson = """{"partition":{},"permissions":"All"}""",
        State = IngestionJobState.Queued,
        UpdatedAt = T0,
        NotBefore = notBefore ?? T0,
    };

    private async Task<StoredIngestionJob> ClaimAsync(string owner = "a", DateTimeOffset? now = null, IIngestionJobStore? store = null)
    {
        var at = now ?? T0;
        return await (store ?? Store).TryClaimAsync(owner, at, at + Lease, Ct) ?? throw new Xunit.Sdk.XunitException("Nothing was claimed.");
    }

    /// <summary>Rows are equal field by field; content is compared by its bytes, since a store may return a new array.</summary>
    protected static void AssertSameRow(StoredIngestionJob expected, StoredIngestionJob? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected with { Content = null }, actual with { Content = null });
        Assert.Equal(expected.Content, actual.Content);
    }

    private static IngestionJobUpdate Finished(IngestionJobState state, DateTimeOffset at) => new(state, state == IngestionJobState.Succeeded ? "{}" : null, null, at, at);

    [Fact]
    public async Task Insert_assigns_increasing_sequences()
    {
        var s1 = await Store.InsertAsync(NewJob("1"), Ct);
        var s2 = await Store.InsertAsync(NewJob("2"), Ct);
        var s3 = await Store.InsertAsync(NewJob("3"), Ct);

        Assert.True(s1 < s2 && s2 < s3);
        Assert.Equal(s2, (await Store.GetAsync("2", Ct))!.Sequence);
    }

    [Fact]
    public async Task Insert_stores_every_field()
    {
        var job = NewJob("1") with { FilePath = null, Error = null };
        await Store.InsertAsync(job, Ct);

        var row = (await Store.GetAsync("1", Ct))!;

        AssertSameRow(job with { Sequence = row.Sequence }, row);
    }

    [Fact]
    public async Task Insert_duplicate_job_id_throws_ArgumentException()
    {
        await Store.InsertAsync(NewJob("1"), Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => Store.InsertAsync(NewJob("1"), Ct).AsTask());
    }

    [Fact]
    public async Task Get_unknown_returns_null() => Assert.Null(await Store.GetAsync("nope", Ct));

    [Fact]
    public async Task Claim_takes_lowest_sequence_ready_job()
    {
        await Store.InsertAsync(NewJob("1", "k1"), Ct);
        await Store.InsertAsync(NewJob("2", "k2"), Ct);

        var claimed = await ClaimAsync();

        Assert.Equal("1", claimed.JobId);
        Assert.Equal(IngestionJobState.Running, claimed.State);
        Assert.Equal(1, claimed.Attempts);
        Assert.Equal("a", claimed.LeaseOwner);
        Assert.Equal(T0 + Lease, claimed.LeaseExpiresAt);
        AssertSameRow(claimed, await Store.GetAsync("1", Ct));
    }

    [Fact]
    public async Task Claim_skips_job_before_NotBefore()
    {
        await Store.InsertAsync(NewJob("1", notBefore: T0.AddSeconds(10)), Ct);

        Assert.Null(await Store.TryClaimAsync("a", T0, T0 + Lease, Ct));
        Assert.Equal("1", (await ClaimAsync(now: T0.AddSeconds(10))).JobId);
    }

    [Fact]
    public async Task Claim_skips_document_with_a_live_running_job()
    {
        await Store.InsertAsync(NewJob("1", "k"), Ct);
        await Store.InsertAsync(NewJob("2", "k"), Ct);
        await ClaimAsync();

        Assert.Null(await Store.TryClaimAsync("b", T0.AddSeconds(30), T0.AddSeconds(30) + Lease, Ct));

        await Store.InsertAsync(NewJob("3", "other"), Ct);
        Assert.Equal("3", (await ClaimAsync("b", T0.AddSeconds(30))).JobId);
    }

    [Fact]
    public async Task Claim_takes_running_job_with_lapsed_lease()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync("a");

        Assert.Null(await Store.TryClaimAsync("b", T0.AddSeconds(59), T0.AddSeconds(59) + Lease, Ct));
        var reclaimed = await ClaimAsync("b", T0 + Lease);

        Assert.Equal("1", reclaimed.JobId);
        Assert.Equal(2, reclaimed.Attempts);
        Assert.Equal("b", reclaimed.LeaseOwner);
        Assert.Equal(T0 + Lease + Lease, reclaimed.LeaseExpiresAt);
    }

    [Fact]
    public async Task Claim_returns_null_while_paused_and_resumes()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await Store.SetPausedAsync(true, Ct);

        Assert.Null(await Store.TryClaimAsync("a", T0, T0 + Lease, Ct));

        await Store.SetPausedAsync(false, Ct);
        Assert.Equal("1", (await ClaimAsync()).JobId);
    }

    [Fact]
    public async Task Concurrent_claims_never_return_the_same_job()
    {
        for (var i = 0; i < 20; i++) await Store.InsertAsync(NewJob($"j{i}", $"k{i}"), Ct);
        var second = await OpenSecondHandleAsync();

        async Task<List<string>> Claimer(IIngestionJobStore store, string owner)
        {
            var ids = new List<string>();
            while (await store.TryClaimAsync(owner, T0, T0 + Lease, Ct) is { } job) ids.Add(job.JobId);
            return ids;
        }

        var results = await Task.WhenAll(
            Task.Run(() => Claimer(Store, "a"), Ct), Task.Run(() => Claimer(second, "b"), Ct),
            Task.Run(() => Claimer(Store, "c"), Ct), Task.Run(() => Claimer(second, "d"), Ct));
        var all = results.SelectMany(r => r).ToList();

        Assert.Equal(20, all.Count);
        Assert.Equal(20, all.Distinct().Count());
    }

    [Fact]
    public async Task Claim_racing_pause_is_visible_to_CountRunning()
    {
        var second = await OpenSecondHandleAsync();
        for (var round = 0; round < 50; round++)
        {
            await Store.InsertAsync(NewJob($"j{round}", $"k{round}"), Ct);
            var claim = Task.Run(() => second.TryClaimAsync("a", T0, T0 + Lease, Ct).AsTask(), Ct);
            await Task.Run(() => Store.SetPausedAsync(true, Ct).AsTask(), Ct);
            var running = await Store.CountRunningAsync(T0, Ct);
            var claimed = await claim;

            if (claimed is not null)
            {
                Assert.Equal(1, running);
                Assert.True(await Store.UpdateAsync(claimed.JobId, "a", Finished(IngestionJobState.Succeeded, T0), Ct));
            }
            else
            {
                Assert.Equal(0, running);
                await Store.RequestCancelAsync($"j{round}", T0, Ct);
            }

            Assert.Null(await second.TryClaimAsync("a", T0, T0 + Lease, Ct));
            await Store.SetPausedAsync(false, Ct);
        }
    }

    [Fact]
    public async Task Renew_extends_the_owners_lease()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.Equal(LeaseRenewal.Held, await Store.RenewAsync("1", "a", T0.AddSeconds(20), T0.AddSeconds(20) + Lease, Ct));
        Assert.Equal(T0.AddSeconds(20) + Lease, (await Store.GetAsync("1", Ct))!.LeaseExpiresAt);
    }

    [Fact]
    public async Task Renew_by_another_owner_is_Lost()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.Equal(LeaseRenewal.Lost, await Store.RenewAsync("1", "b", T0, T0 + Lease, Ct));
        Assert.Equal(T0 + Lease, (await Store.GetAsync("1", Ct))!.LeaseExpiresAt);
    }

    [Fact]
    public async Task Renew_after_lapse_is_Lost()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.Equal(LeaseRenewal.Lost, await Store.RenewAsync("1", "a", T0 + Lease, T0 + Lease + Lease, Ct));
    }

    [Fact]
    public async Task Renew_of_unknown_job_is_Lost() =>
        Assert.Equal(LeaseRenewal.Lost, await Store.RenewAsync("nope", "a", T0, T0 + Lease, Ct));

    [Fact]
    public async Task Renew_reports_CancelRequested()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();
        await Store.RequestCancelAsync("1", T0, Ct);

        Assert.Equal(LeaseRenewal.CancelRequested, await Store.RenewAsync("1", "a", T0, T0 + Lease, Ct));
    }

    [Fact]
    public async Task Update_applies_only_for_the_lease_owner()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        var claimed = await ClaimAsync();

        Assert.False(await Store.UpdateAsync("1", "b", Finished(IngestionJobState.Succeeded, T0.AddSeconds(1)), Ct));
        AssertSameRow(claimed, await Store.GetAsync("1", Ct));
    }

    [Fact]
    public async Task Update_of_a_queued_job_is_refused()
    {
        await Store.InsertAsync(NewJob("1"), Ct);

        Assert.False(await Store.UpdateAsync("1", "a", Finished(IngestionJobState.Succeeded, T0), Ct));
        Assert.Equal(IngestionJobState.Queued, (await Store.GetAsync("1", Ct))!.State);
    }

    [Fact]
    public async Task Update_to_a_finished_state_clears_content_and_lease()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.True(await Store.UpdateAsync("1", "a", new IngestionJobUpdate(IngestionJobState.Succeeded, """{"r":1}""", null, T0.AddSeconds(5), T0.AddSeconds(5)), Ct));

        var row = (await Store.GetAsync("1", Ct))!;
        Assert.Equal(IngestionJobState.Succeeded, row.State);
        Assert.Equal("""{"r":1}""", row.ResultJson);
        Assert.Equal(T0.AddSeconds(5), row.UpdatedAt);
        Assert.Equal(1, row.Attempts);
        Assert.Null(row.Content);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
    }

    [Fact]
    public async Task Update_to_Queued_clears_lease_and_sets_NotBefore()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.True(await Store.UpdateAsync("1", "a", new IngestionJobUpdate(IngestionJobState.Queued, null, "HttpRequestException: 429", T0.AddSeconds(1), T0.AddSeconds(3)), Ct));

        var row = (await Store.GetAsync("1", Ct))!;
        Assert.Equal(IngestionJobState.Queued, row.State);
        Assert.Equal("HttpRequestException: 429", row.Error);
        Assert.Equal(T0.AddSeconds(3), row.NotBefore);
        Assert.Equal([1, 2, 3], row.Content);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
        Assert.Null(await Store.TryClaimAsync("a", T0.AddSeconds(2), T0.AddSeconds(2) + Lease, Ct));
        Assert.Equal(2, (await ClaimAsync(now: T0.AddSeconds(3))).Attempts);
    }

    [Fact]
    public async Task Cancel_queued_job_ends_Cancelled()
    {
        await Store.InsertAsync(NewJob("1"), Ct);

        Assert.Equal(CancelRequestResult.Cancelled, await Store.RequestCancelAsync("1", T0.AddSeconds(7), Ct));

        var row = (await Store.GetAsync("1", Ct))!;
        Assert.Equal(IngestionJobState.Cancelled, row.State);
        Assert.Equal(T0.AddSeconds(7), row.UpdatedAt);
        Assert.Null(row.Content);
        Assert.Null(await Store.TryClaimAsync("a", T0.AddSeconds(7), T0.AddSeconds(7) + Lease, Ct));
    }

    [Fact]
    public async Task Cancel_running_job_sets_the_flag()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.Equal(CancelRequestResult.Requested, await Store.RequestCancelAsync("1", T0, Ct));

        var row = (await Store.GetAsync("1", Ct))!;
        Assert.Equal(IngestionJobState.Running, row.State);
        Assert.True(row.CancelRequested);
    }

    [Fact]
    public async Task Cancel_finished_or_unknown_is_NotCancellable()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();
        await Store.UpdateAsync("1", "a", Finished(IngestionJobState.Failed, T0), Ct);

        Assert.Equal(CancelRequestResult.NotCancellable, await Store.RequestCancelAsync("1", T0, Ct));
        Assert.Equal(CancelRequestResult.NotCancellable, await Store.RequestCancelAsync("nope", T0, Ct));
    }

    [Fact]
    public async Task FindNewerSucceeded_returns_a_later_succeeded_job_for_the_key()
    {
        var older = await Store.InsertAsync(NewJob("old", "k"), Ct);
        await Store.InsertAsync(NewJob("other", "x"), Ct);
        var middle = await Store.InsertAsync(NewJob("mid", "k"), Ct);
        await Store.InsertAsync(NewJob("new", "k"), Ct);

        foreach (var id in new[] { "old", "other", "mid", "new" })
        {
            var job = await Store.GetAsync(id, Ct);
            await Store.TryClaimAsync("a", T0, T0 + Lease, Ct); // claims each in sequence order, one per key at a time
            await Store.UpdateAsync(job!.JobId, "a",
                Finished(id == "new" ? IngestionJobState.Failed : IngestionJobState.Succeeded, T0), Ct);
        }

        Assert.Equal("mid", await Store.FindNewerSucceededAsync("k", older, Ct));
        Assert.Null(await Store.FindNewerSucceededAsync("k", middle, Ct)); // "new" failed
        Assert.Null(await Store.FindNewerSucceededAsync("missing", 0, Ct));
    }

    [Fact]
    public async Task CountRunning_counts_only_live_leases()
    {
        await Store.InsertAsync(NewJob("1", "k1"), Ct);
        await Store.InsertAsync(NewJob("2", "k2"), Ct);
        await Store.InsertAsync(NewJob("3", "k3"), Ct);
        await ClaimAsync(now: T0);
        await ClaimAsync(now: T0.AddSeconds(30));

        Assert.Equal(2, await Store.CountRunningAsync(T0.AddSeconds(59), Ct));
        Assert.Equal(1, await Store.CountRunningAsync(T0 + Lease, Ct));
    }

    [Fact]
    public async Task CountUnfinished_counts_queued_and_running()
    {
        await Store.InsertAsync(NewJob("1", "k1"), Ct);
        await Store.InsertAsync(NewJob("2", "k2"), Ct);
        await Store.InsertAsync(NewJob("3", "k3"), Ct);
        await ClaimAsync();
        await Store.RequestCancelAsync("3", T0, Ct);

        Assert.Equal(2, await Store.CountUnfinishedAsync(Ct));
    }

    [Fact]
    public async Task Release_requeues_with_one_attempt_less_for_the_owner_only()
    {
        await Store.InsertAsync(NewJob("1"), Ct);
        await ClaimAsync();

        Assert.False(await Store.ReleaseAsync("1", "b", T0.AddSeconds(5), Ct));
        Assert.True(await Store.ReleaseAsync("1", "a", T0.AddSeconds(5), Ct));

        var row = (await Store.GetAsync("1", Ct))!;
        Assert.Equal(IngestionJobState.Queued, row.State);
        Assert.Equal(0, row.Attempts);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
        Assert.Equal(T0.AddSeconds(5), row.NotBefore);
        Assert.Equal(T0.AddSeconds(5), row.UpdatedAt);
        Assert.Equal([1, 2, 3], row.Content);
    }

    [Fact]
    public async Task DeleteFinishedBefore_removes_only_old_finished_jobs()
    {
        await Store.InsertAsync(NewJob("old", "k1"), Ct);
        await Store.InsertAsync(NewJob("recent", "k2"), Ct);
        await Store.InsertAsync(NewJob("queued", "k3", notBefore: T0.AddHours(1)), Ct);
        await Store.RequestCancelAsync("old", T0, Ct);
        await Store.RequestCancelAsync("recent", T0.AddMinutes(10), Ct);

        Assert.Equal(1, await Store.DeleteFinishedBeforeAsync(T0.AddMinutes(5), Ct));

        Assert.Null(await Store.GetAsync("old", Ct));
        Assert.NotNull(await Store.GetAsync("recent", Ct));
        Assert.NotNull(await Store.GetAsync("queued", Ct));
    }

    [Fact]
    public async Task Initialize_is_idempotent_and_safe_in_parallel()
    {
        var fresh = await CreateStoreAsync();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fresh.InitializeAsync(Ct).AsTask(), Ct)));
            await fresh.InitializeAsync(Ct);
            await fresh.InsertAsync(NewJob("1"), Ct);
            Assert.NotNull(await fresh.GetAsync("1", Ct));
        }
        finally
        {
            if (fresh is IAsyncDisposable d) await d.DisposeAsync();
        }
    }

    [Fact]
    public async Task Initialize_records_schema_version_1() => Assert.Equal(1, await ReadSchemaVersionAsync());

    [Fact]
    public async Task Initialize_refuses_a_newer_schema_version()
    {
        await WriteSchemaVersionAsync(2);
        var again = await OpenSecondHandleAsync();

        var e = await Assert.ThrowsAsync<RagDotNet.Storage.RagFormatException>(() => again.InitializeAsync(Ct).AsTask());

        Assert.Equal(2, e.Found);
        Assert.Equal(1, e.Known);
        Assert.Equal(2, await ReadSchemaVersionAsync()); // refused, not overwritten
    }

    [Fact]
    public async Task Initialize_upgrades_tables_without_a_schema_version()
    {
        // Tables created by 1.0.0-preview.8 have no version; their rows are already in format 1.
        await Store.InsertAsync(NewJob("1"), Ct);
        await WriteSchemaVersionAsync(null);
        var again = await OpenSecondHandleAsync();

        await again.InitializeAsync(Ct);

        Assert.Equal(1, await ReadSchemaVersionAsync());
        Assert.NotNull(await again.GetAsync("1", Ct));
    }
}
