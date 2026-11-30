using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using OllamaSharp;
using RagDotNet.Configuration;
using RagDotNet.Documents;
using RagDotNet.Pipeline;
using RagDotNet.Retrieval;

namespace RagDotNet.IntegrationTests;

/// <summary>
/// End-to-end tests against real models served by Ollama: <c>llama3.2:3b</c> for chat and <c>nomic-embed-text</c> for
/// embeddings. They are skipped unless <c>RAGDOTNET_INTEGRATION=1</c>; once that is set, an unreachable Ollama is a
/// failure, not a skip, so a run that was meant to test something cannot pass without testing it.
/// </summary>
public class OllamaEndToEndTests
{
    private const string ChatModel = "llama3.2:3b";
    private const string EmbeddingModel = "nomic-embed-text";

    private static readonly Uri Endpoint = new(Environment.GetEnvironmentVariable("OLLAMA_ENDPOINT") ?? "http://127.0.0.1:11434");

    [Fact]
    public async Task Ask_over_sample_corpus_with_Ollama_cites_install_guide()
    {
        var ct = TestContext.Current.CancellationToken;
        await RequireOllamaAsync(ct);
        var pipeline = await IngestCorpusAsync(new OllamaApiClient(Endpoint, ChatModel), ct);

        var answer = await pipeline.AskAsync("How do I install on Linux?", cancellationToken: ct);

        Assert.True(answer.IsAnswered, answer.Text);
        Assert.Contains(answer.Citations, c => c.Chunk.DocumentId.EndsWith("install-guide.md", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Model_calls_the_search_tool_and_cites_what_it_found()
    {
        var ct = TestContext.Current.CancellationToken;
        await RequireOllamaAsync(ct);
        IChatClient ollama = new OllamaApiClient(Endpoint, ChatModel);
        var pipeline = await IngestCorpusAsync(ollama, ct);
        var search = pipeline.AsSearchTool(new RagSearchToolOptions { Description = "Searches the Quill documentation." });
        using var client = new ChatClientBuilder(ollama).UseFunctionInvocation().Build();

        List<ChatMessage> messages =
        [
            new(ChatRole.System,
                "You answer questions about Quill. Always call the search_documents tool before answering, and answer only from what it returns. " +
                "Cite the passages you use with their id in square brackets, like [1]."),
            new(ChatRole.User, "What command installs Quill on Ubuntu?"),
        ];
        var response = await client.GetResponseAsync(messages, new ChatOptions { Tools = [search], Temperature = 0, Seed = 1 }, ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"Answer: {response.Text}");
        TestContext.Current.TestOutputHelper?.WriteLine($"Passages returned: {string.Join(", ", search.Sources.Select(s => s.ChunkKey))}");

        Assert.Contains(search.Sources, s => s.DocumentId.EndsWith("install-guide.md", StringComparison.Ordinal));
        Assert.Contains("apt install quill", response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(search.GetCitations(response.Text), c => c.Chunk.DocumentId.EndsWith("install-guide.md", StringComparison.Ordinal));
    }

    private static async Task RequireOllamaAsync(CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("RAGDOTNET_INTEGRATION") != "1")
        {
            Assert.Skip("Set RAGDOTNET_INTEGRATION=1 to run the Ollama integration tests.");
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await http.GetAsync(new Uri(Endpoint, "/api/tags"), ct);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Assert.Fail($"RAGDOTNET_INTEGRATION=1 is set but Ollama is not reachable at {Endpoint} ({ex.GetType().Name}). Run 'ollama serve' and pull {ChatModel} and {EmbeddingModel}.");
        }
    }

    private static async Task<IRagPipeline> IngestCorpusAsync(IChatClient chat, CancellationToken ct)
    {
        var pipeline = new RagPipelineBuilder()
            .UseChatClient(chat)
            .UseEmbeddingGenerator(new OllamaApiClient(Endpoint, EmbeddingModel))
            .UseVectorStore(new InMemoryVectorStore(), "integration", 768)
            .Build();

        var corpus = Path.Combine(AppContext.BaseDirectory, "TestAssets", "markdown");
        foreach (var file in Directory.EnumerateFiles(corpus, "*.md"))
        {
            await pipeline.IngestAsync(DocumentSource.FromFile(file), cancellationToken: ct);
        }

        return pipeline;
    }
}
