using System.Text;
using System.Text.Json;
using RagDotNet.Access;
using RagDotNet.Core.Tests.Fakes;
using RagDotNet.Documents;
using RagDotNet.Ingestion;

namespace RagDotNet.Hosting.Tests;

public sealed class JobRecordsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static DocumentSource Stream(string id, string text = "# Hello\n\nworld") =>
        new(id, new MemoryStream(Encoding.UTF8.GetBytes(text)), id + ".md");

    private static async Task<string> ReadAllAsync(DocumentSource source)
    {
        using var reader = new StreamReader(source.Stream!);
        return await reader.ReadToEndAsync(Ct);
    }

    [Fact]
    public async Task Metadata_round_trips_every_supported_type()
    {
        var date = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));
        var source = Stream("d");
        source.Metadata["s"] = "x";
        source.Metadata["i"] = 5;
        source.Metadata["l"] = 5L;
        source.Metadata["b"] = true;
        source.Metadata["d"] = date;
        source.Metadata["a"] = new[] { "p", "q" };
        source.Metadata["n"] = null;

        var rebuilt = JobRecords.Rebuild(await JobRecords.CaptureAsync(new IngestionJob("j", source, null), T0, Ct));
        var m = rebuilt.Metadata;

        Assert.Equal("x", Assert.IsType<string>(m["s"]));
        Assert.Equal(5, Assert.IsType<int>(m["i"]));
        Assert.Equal(5L, Assert.IsType<long>(m["l"]));
        Assert.True(Assert.IsType<bool>(m["b"]));
        var d = Assert.IsType<DateTimeOffset>(m["d"]);
        Assert.Equal(date, d);
        Assert.Equal(TimeSpan.FromHours(2), d.Offset);
        Assert.Equal(["p", "q"], Assert.IsType<string[]>(m["a"]));
        Assert.True(m.ContainsKey("n"));
        Assert.Null(m["n"]);
    }

    [Fact]
    public async Task Unsupported_metadata_type_throws_at_capture()
    {
        var source = Stream("d");
        source.Metadata["score"] = 1.5;

        var e = await Assert.ThrowsAsync<ArgumentException>(() => JobRecords.CaptureAsync(new IngestionJob("j", source, null), T0, Ct).AsTask());
        Assert.Contains("score", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stream_source_is_copied_and_rebuilt_fresh_each_time()
    {
        var source = Stream("d", "content");
        source.Title = "T";
        var row = await JobRecords.CaptureAsync(new IngestionJob("j", source, null), T0, Ct);
        await source.Stream!.DisposeAsync();

        var first = JobRecords.Rebuild(row);
        var second = JobRecords.Rebuild(row);

        Assert.Equal("content", await ReadAllAsync(first));
        Assert.Equal("content", await ReadAllAsync(second));
        Assert.Equal("d", first.DocumentId);
        Assert.Equal("d.md", first.FileName);
        Assert.Equal("T", first.Title);
        Assert.Null(row.FilePath);
        Assert.Equal(IngestionJobState.Queued, row.State);
        Assert.Equal(T0, row.NotBefore);
        Assert.Equal(T0, row.UpdatedAt);
    }

    [Fact]
    public async Task File_source_keeps_its_path_and_no_content()
    {
        var row = await JobRecords.CaptureAsync(new IngestionJob("j", DocumentSource.FromFile("/data/a.md", "doc"), null), T0, Ct);

        Assert.Null(row.Content);
        Assert.Equal("/data/a.md", row.FilePath);
        var rebuilt = JobRecords.Rebuild(row);
        Assert.Equal("/data/a.md", rebuilt.FilePath);
        Assert.Equal("doc", rebuilt.DocumentId);
    }

    [Fact]
    public async Task Scope_round_trips_and_null_is_full_access()
    {
        var scope = TestScopes.Tenant("acme", permissions: RagPermissions.Read | RagPermissions.Write);
        var scoped = await JobRecords.CaptureAsync(new IngestionJob("j", Stream("d"), scope), T0, Ct);
        var full = await JobRecords.CaptureAsync(new IngestionJob("k", Stream("d"), null), T0, Ct);

        var read = JobRecords.ReadScope(scoped)!;
        Assert.Equal("acme", read.Partition["tenant"]);
        Assert.Equal(RagPermissions.Read | RagPermissions.Write, read.Permissions);
        Assert.Null(full.ScopeJson);
        Assert.Null(JobRecords.ReadScope(full));
    }

    [Fact]
    public async Task Damaged_scope_throws_JsonException()
    {
        var row = await JobRecords.CaptureAsync(new IngestionJob("j", Stream("d"), null), T0, Ct) with { ScopeJson = "{}" };

        Assert.ThrowsAny<JsonException>(() => JobRecords.ReadScope(row));
    }

    [Fact]
    public async Task Result_round_trips_with_warnings()
    {
        var result = new IngestResult("d", IngestStatus.Updated, 3, [new IngestWarning(IngestWarningCodes.PageWithoutText, "m", 2)]);
        var row = await JobRecords.CaptureAsync(new IngestionJob("j", Stream("d"), null), T0, Ct) with
        {
            State = IngestionJobState.Succeeded,
            Attempts = 1,
            ResultJson = JobRecords.WriteResult(result),
        };

        var status = JobRecords.ToStatus(row);

        Assert.Equal("j", status.JobId);
        Assert.Equal("d", status.DocumentId);
        Assert.Equal(IngestionJobState.Succeeded, status.State);
        Assert.Equal(1, status.Attempts);
        Assert.Equal("d", status.Result!.DocumentId);
        Assert.Equal(IngestStatus.Updated, status.Result.Status);
        Assert.Equal(3, status.Result.ChunkCount);
        Assert.Equal(new IngestWarning(IngestWarningCodes.PageWithoutText, "m", 2), Assert.Single(status.Result.Warnings));
    }

    // The formula InMemoryIngestionJobQueue used before DocumentKeys existed: partition pairs sorted by key, then "*" for
    // full access (or "" for a scope), then the document id, joined with NUL.
    private static string Expected(AccessScope? scope, string documentId) => string.Join(
        "\0",
        (scope?.Partition ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)
            .Append(scope is null ? "*" : "").Append(documentId));

    [Fact]
    public void Document_key_matches_the_default_queue()
    {
        var ab = new AccessScope(new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "eu" });
        var ba = new AccessScope(new Dictionary<string, string> { ["region"] = "eu", ["tenant"] = "acme" });
        var empty = AccessScope.Unpartitioned();

        Assert.Equal(Expected(null, "d"), DocumentKeys.For("d", null));
        Assert.Equal(Expected(ab, "d"), DocumentKeys.For("d", ab));
        Assert.Equal(DocumentKeys.For("d", ab), DocumentKeys.For("d", ba));
        Assert.Equal(Expected(empty, "d"), DocumentKeys.For("d", empty));
        Assert.NotEqual(DocumentKeys.For("d", null), DocumentKeys.For("d", empty));
    }
}
