using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using RagDotNet.Core.Tests.Fakes;

namespace RagDotNet.Hosting.Tests;

/// <summary>Counts how often each text is embedded.</summary>
internal sealed class CountingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly FakeEmbeddingGenerator _inner = new(64);

    public ConcurrentDictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values.ToList();
        foreach (var v in list) Counts.AddOrUpdate(v, 1, (_, n) => n + 1);
        return _inner.GenerateAsync(list, options, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

    public void Dispose() => _inner.Dispose();
}
