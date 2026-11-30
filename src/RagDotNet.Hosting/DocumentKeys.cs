using RagDotNet.Access;

namespace RagDotNet.Hosting;

/// <summary>The document within its scope's partition: jobs with the same key write the same document.</summary>
internal static class DocumentKeys
{
    /// <summary>Partition pairs sorted by key, then <c>*</c> for full access (empty for a scope), then the document id, joined with NUL.</summary>
    public static string For(string documentId, AccessScope? scope) => string.Join(
        "\0",
        (scope?.Partition ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)
            .Append(scope is null ? "*" : "").Append(documentId));
}
