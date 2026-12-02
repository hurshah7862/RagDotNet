// Writes the compatibility corpus with the RagDotNet packages this app was restored against (a published 1.x version, or
// the build under test), so RagDotNet.CompatTests can check that the current source still reads it.
// Usage: dotnet run -- <out-dir> sqlite
//        dotnet run -- <out-dir> postgres|sqlserver <connection string>
// For PostgreSQL and SQL Server, the database the connection string names is dropped and created again.
using System.Reflection;
using System.Text;
using System.Text.Json;
using CommunityToolkit.VectorData.PgVector;
using CommunityToolkit.VectorData.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.VectorData;
using Npgsql;
using RagDotNet.Access;
using RagDotNet.Compat;
using RagDotNet.Configuration;
using RagDotNet.Content;
using RagDotNet.Documents;
using RagDotNet.Filtering;
using RagDotNet.Hosting;
using RagDotNet.VectorData.Sqlite;

if (args.Length < 2 || args[1] is not ("sqlite" or "postgres" or "sqlserver") || (args[1] != "sqlite" && args.Length != 3))
{
    Console.Error.WriteLine("Usage: Writer <out-dir> sqlite | Writer <out-dir> postgres|sqlserver <connection string>");
    return 2;
}

var outDir = Directory.CreateDirectory(args[0]).FullName;
var store = args[1];
var connection = args.Length == 3 ? args[2] : null;
var version = typeof(RagPipelineBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
Console.WriteLine($"Writing the {store} corpus with RagDotNet {version} to {outDir}");

foreach (var file in new[] { "rag.db", "jobs.db", Corpus.ContentFile, Corpus.ManifestFile })
{
    foreach (var stale in Directory.EnumerateFiles(outDir, file + "*")) File.Delete(stale);
}

if (store == "postgres") await RecreatePostgresAsync(connection!);
if (store == "sqlserver") await RecreateSqlServerAsync(connection!);

VectorStore OpenVectorStore() => store switch
{
    "sqlite" => new SqliteVectorStore($"Data Source={Path.Combine(outDir, "rag.db")};Pooling=False"),
    "postgres" => new PostgresVectorStore(connection!),
    _ => new SqlServerVectorStore(connection!),
};

var embedder = new HashEmbeddingGenerator();
var documents = new List<CorpusDocument>();

// Chunks and manifests: every metadata type, two tenants and the common area, a deleted document.
{
    var builder = new RagPipelineBuilder()
        .UseEmbeddingGenerator(embedder)
        .UseVectorStore(OpenVectorStore(), Corpus.ChunksCollection, Corpus.Dimensions)
        .Configure(o => Corpus.Configure(o, Corpus.ChunksCollection, store));
    var rag = builder.Build();
    var admin = builder.BuildAdmin();
    foreach (var doc in Corpus.Documents().Where(d => d.Collection == Corpus.ChunksCollection))
    {
        var result = await rag.IngestAsync(Source(doc));
        Console.WriteLine($"  {doc.Id}: {result.Status}, {result.ChunkCount} chunks");
        if (doc.Deleted && !await admin.DeleteDocumentAsync(doc.Id, Corpus.Partition(doc.Tenant)))
            throw new InvalidOperationException($"{doc.Id} was not deleted.");
        documents.Add(doc with { ChunkCount = result.ChunkCount });
    }
}

// External content storage: the vector store keeps no text.
{
    var rag = new RagPipelineBuilder()
        .UseEmbeddingGenerator(embedder)
        .UseVectorStore(OpenVectorStore(), Corpus.ExternalCollection, Corpus.Dimensions)
        .UseContentStore(new FileContentStore(Path.Combine(outDir, Corpus.ContentFile)))
        .Configure(o =>
        {
            Corpus.Configure(o, Corpus.ExternalCollection, store);
            o.ContentStorage = ContentStorageMode.External;
        })
        .Build();
    foreach (var doc in Corpus.Documents().Where(d => d.Collection == Corpus.ExternalCollection))
    {
        var result = await rag.IngestAsync(Source(doc));
        Console.WriteLine($"  {doc.Id}: {result.Status}, {result.ChunkCount} chunks");
        documents.Add(doc with { ChunkCount = result.ChunkCount });
    }
}

// Jobs in every state, written by the durable queue: succeeded, failed, cancelled, running (claimed with a long lease) and
// queued (with a captured access scope and every metadata type), with the queue left paused.
var jobs = new List<CorpusJob>();
{
    var scope = new SwitchableScope();
    var builder = Host.CreateApplicationBuilder();
    builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder);
    builder.Services.AddSingleton(OpenVectorStore());
    builder.Services.AddSingleton<IAccessScope>(scope);
    var rag = builder.Services.AddRag(o => Corpus.Configure(o, Corpus.JobsCollection, store))
        .AddIngestionQueue(o => o.PollInterval = TimeSpan.FromMilliseconds(100));
    _ = store switch
    {
        "sqlite" => rag.UseSqliteIngestionJobStore($"Data Source={Path.Combine(outDir, "jobs.db")};Pooling=False"),
        "postgres" => rag.UsePostgreSqlIngestionJobStore(connection!),
        _ => rag.UseSqlServerIngestionJobStore(connection!),
    };

    using var host = builder.Build();
    await host.StartAsync();
    var jobStore = host.Services.GetRequiredService<IIngestionJobStore>();
    string running, queued;
    await using (var services = host.Services.CreateAsyncScope())
    {
        var queue = services.ServiceProvider.GetRequiredService<IIngestionQueue>();

        async Task<string> Finished(string documentId, DocumentSource source, IngestionJobState expected)
        {
            var id = await queue.EnqueueAsync(source);
            IngestionJobStatus? status = null;
            for (var deadline = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < deadline; await Task.Delay(100))
            {
                status = await queue.GetStatusAsync(id);
                if (status?.State is IngestionJobState.Succeeded or IngestionJobState.Failed or IngestionJobState.Cancelled) break;
            }

            if (status?.State != expected) throw new InvalidOperationException($"{documentId} ended {status?.State}, expected {expected}: {status?.Error}");
            jobs.Add(new CorpusJob(id, documentId, expected.ToString(), null));
            return id;
        }

        await Finished("job-succeeded", Markdown("job-succeeded", "# Succeeded\n\nThis queued document was ingested.\n"), IngestionJobState.Succeeded);
        await Finished("job-failed", new DocumentSource("job-failed", new MemoryStream([1, 2, 3]), "data.bin", "application/octet-stream"), IngestionJobState.Failed);

        await queue.PauseAsync();
        var cancelled = await queue.EnqueueAsync(Markdown("job-cancelled", "# Cancelled\n\nThis job was cancelled before it ran.\n"));
        if (!await queue.CancelAsync(cancelled)) throw new InvalidOperationException("job-cancelled was not cancelled.");
        jobs.Add(new CorpusJob(cancelled, "job-cancelled", nameof(IngestionJobState.Cancelled), null));

        running = await queue.EnqueueAsync(Markdown("job-running", "# Running\n\nThis job was claimed and is still running.\n"));

        scope.Current = new AccessScope(Corpus.Partition("acme"), RagFilter.Eq("category", "hr"), RagPermissions.All);
        var queuedDoc = Corpus.Documents().First(d => d.Id == "acme-onboarding") with { Id = "job-queued", Text = "# Queued\n\nThis acme job waits in the paused queue.\n" };
        queued = await queue.EnqueueAsync(Source(queuedDoc));
        scope.Current = null;
    }

    await host.StopAsync();

    // The lowest ready sequence is job-running's: claim it the way an instance does, with a lease that never lapses in a test run.
    var now = DateTimeOffset.UtcNow;
    await jobStore.SetPausedAsync(false);
    var claimed = await jobStore.TryClaimAsync("compat-writer", now, now.AddYears(50));
    await jobStore.SetPausedAsync(true);
    if (claimed?.JobId != running) throw new InvalidOperationException($"Claimed {claimed?.JobId}, expected {running}.");
    jobs.Add(new CorpusJob(running, "job-running", nameof(IngestionJobState.Running), null));
    jobs.Add(new CorpusJob(queued, "job-queued", nameof(IngestionJobState.Queued), "acme"));
}

var manifest = new CorpusManifest(version, store, documents, jobs);
await File.WriteAllTextAsync(Path.Combine(outDir, Corpus.ManifestFile), JsonSerializer.Serialize(manifest, Corpus.Json));
Console.WriteLine($"Wrote {documents.Count} documents and {jobs.Count} jobs.");
return 0;

static DocumentSource Source(CorpusDocument doc) =>
    new(doc.Id, new MemoryStream(Encoding.UTF8.GetBytes(doc.Text)), doc.Id + ".md", "text/markdown") { Metadata = Corpus.Metadata(doc) };

static DocumentSource Markdown(string id, string text) =>
    new(id, new MemoryStream(Encoding.UTF8.GetBytes(text)), id + ".md", "text/markdown");

static async Task RecreatePostgresAsync(string connection)
{
    var target = new NpgsqlConnectionStringBuilder(connection);
    var database = target.Database ?? throw new ArgumentException("The connection string names no database.");
    var server = new NpgsqlConnectionStringBuilder(connection) { Database = "postgres", Pooling = false };
    await using (var c = new NpgsqlConnection(server.ConnectionString))
    {
        await c.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);", c);
        await drop.ExecuteNonQueryAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\";", c);
        await create.ExecuteNonQueryAsync();
    }

    await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString))
    {
        await c.OpenAsync();
        await using var extension = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector;", c);
        await extension.ExecuteNonQueryAsync();
    }
}

static async Task RecreateSqlServerAsync(string connection)
{
    var database = new SqlConnectionStringBuilder(connection).InitialCatalog;
    if (string.IsNullOrEmpty(database)) throw new ArgumentException("The connection string names no database.");
    var master = new SqlConnectionStringBuilder(connection) { InitialCatalog = "master", Pooling = false };
    await using var c = new SqlConnection(master.ConnectionString);
    await c.OpenAsync();
    await using var command = new SqlCommand(
        $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END; CREATE DATABASE [{database}];", c);
    await command.ExecuteNonQueryAsync();
}

/// <summary>The access scope of whoever enqueues next; null is full access.</summary>
internal sealed class SwitchableScope : IAccessScope
{
    public AccessScope? Current { get; set; }

    public ValueTask<AccessScope?> GetScopeAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Current);
}
