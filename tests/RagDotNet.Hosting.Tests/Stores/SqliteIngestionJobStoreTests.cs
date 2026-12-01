using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RagDotNet.Configuration;

namespace RagDotNet.Hosting.Tests.Stores;

public sealed class SqliteIngestionJobStoreTests : IngestionJobStoreTests
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ragdotnet-sqlite-jobs-" + Guid.NewGuid().ToString("N"));
    private string? _connectionString;

    private string NewConnectionString()
    {
        Directory.CreateDirectory(_dir);
        return new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db"), Pooling = false }.ToString();
    }

    protected override async ValueTask<IIngestionJobStore> CreateStoreAsync()
    {
        var connectionString = NewConnectionString();
        _connectionString ??= connectionString;
        var store = new SqliteIngestionJobStore(connectionString);
        await store.InitializeAsync(Ct);
        return store;
    }

    protected override ValueTask<IIngestionJobStore> OpenSecondHandleAsync() => new(new SqliteIngestionJobStore(_connectionString!));

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [Fact]
    public void Blank_connection_string_throws() => Assert.Throws<ArgumentException>(() => new SqliteIngestionJobStore(" "));

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=jobs;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=")]
    public void Connection_strings_that_are_not_durable_throw(string connectionString)
    {
        var e = Assert.Throws<ArgumentException>(() => new SqliteIngestionJobStore(connectionString));
        Assert.Contains("file", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registration_rejects_an_in_memory_database() =>
        Assert.Throws<ArgumentException>(() =>
            new ServiceCollection().AddRag(o => o.EmbeddingDimensions = 8)
                .UseSqliteIngestionJobStore("Data Source=:memory:"));
}
