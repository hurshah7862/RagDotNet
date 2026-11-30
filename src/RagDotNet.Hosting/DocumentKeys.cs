using System.Text;
using System.Text.Json;
using RagDotNet.Access;

namespace RagDotNet.Hosting;

/// <summary>The document within its scope's partition: jobs with the same key write the same document.</summary>
internal static class DocumentKeys
{
    /// <summary>
    /// A JSON array: each partition key and value, sorted by key, then <c>*</c> for full access (empty for a scope), then
    /// the document id. JSON escapes control characters, so the key holds no NUL and can be stored as text in any database.
    /// </summary>
    public static string For(string documentId, AccessScope? scope)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var (key, value) in (scope?.Partition ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                json.WriteStringValue(key);
                json.WriteStringValue(value);
            }
            json.WriteStringValue(scope is null ? "*" : "");
            json.WriteStringValue(documentId);
            json.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
