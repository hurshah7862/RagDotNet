using System.Globalization;
using System.Text.Json;
using RagDotNet.Access;
using RagDotNet.Documents;
using RagDotNet.Ingestion;

namespace RagDotNet.Hosting;

/// <summary>Converts between jobs and the rows an <see cref="IIngestionJobStore"/> keeps.</summary>
internal static class JobRecords
{
    /// <summary>
    /// Captures a job as a new queued row: a stream source is read in full, so the caller may dispose it; metadata and scope are
    /// serialized, so the caller's later changes cannot alter what runs.
    /// </summary>
    /// <exception cref="ArgumentException">A metadata value has a type RagDotNet does not store.</exception>
    public static async ValueTask<StoredIngestionJob> CaptureAsync(IngestionJob job, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var source = job.Source;
        var metadata = WriteMetadata(source.Metadata);

        byte[]? content = null;
        if (source.Stream is { } stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, ct).ConfigureAwait(false);
            content = copy.ToArray();
        }

        return new StoredIngestionJob
        {
            JobId = job.JobId,
            DocumentKey = DocumentKeys.For(source.DocumentId, job.Scope),
            DocumentId = source.DocumentId,
            FileName = source.FileName,
            ContentType = source.ContentType,
            Title = source.Title,
            MetadataJson = metadata,
            Content = content,
            FilePath = content is null ? source.FilePath : null,
            ScopeJson = job.Scope is null ? null : JsonSerializer.Serialize(job.Scope, RagJson.Options),
            State = IngestionJobState.Queued,
            UpdatedAt = now,
            NotBefore = now,
        };
    }

    /// <summary>A fresh source for one attempt: a new stream over the stored content, or the stored file path.</summary>
    public static DocumentSource Rebuild(StoredIngestionJob row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var source = row.Content is { } content
            ? new DocumentSource(row.DocumentId, new MemoryStream(content, writable: false), row.FileName, row.ContentType) { Title = row.Title }
            : DocumentSource.FromFile(
                row.FilePath ?? throw new InvalidOperationException($"Ingestion job {row.JobId} has neither content nor a file path."),
                row.DocumentId,
                row.Title);
        foreach (var (key, value) in ReadMetadata(row.MetadataJson)) source.Metadata[key] = value;
        return source;
    }

    /// <summary>The stored scope, or null for full access.</summary>
    /// <exception cref="JsonException">The stored scope is damaged.</exception>
    public static AccessScope? ReadScope(StoredIngestionJob row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.ScopeJson is null
            ? null
            : JsonSerializer.Deserialize<AccessScope>(row.ScopeJson, RagJson.Options) ?? throw new JsonException("The stored scope is null.");
    }

    public static IngestionJobStatus ToStatus(StoredIngestionJob row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var result = row.ResultJson is null ? null : JsonSerializer.Deserialize<IngestResult>(row.ResultJson, ResultOptions);
        return new IngestionJobStatus(row.JobId, row.DocumentId, row.State, row.Attempts, result, row.Error, row.UpdatedAt);
    }

    public static string WriteResult(IngestResult result) => JsonSerializer.Serialize(result, ResultOptions);

    private static readonly JsonSerializerOptions ResultOptions = CreateResultOptions();

    private static JsonSerializerOptions CreateResultOptions()
    {
        var options = new JsonSerializerOptions();
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    // Metadata: {"field": {"string": "x"} | {"int": 5} | {"long": 5} | {"bool": true} | {"date": "<O>"} | {"strings": [...]} | null}

    private static string WriteMetadata(IDictionary<string, object?> metadata)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in metadata)
            {
                writer.WritePropertyName(key);
                if (value is null)
                {
                    writer.WriteNullValue();
                    continue;
                }

                writer.WriteStartObject();
                switch (value)
                {
                    case string s:
                        writer.WriteString("string", s);
                        break;
                    case int i:
                        writer.WriteNumber("int", i);
                        break;
                    case long l:
                        writer.WriteNumber("long", l);
                        break;
                    case bool b:
                        writer.WriteBoolean("bool", b);
                        break;
                    case DateTimeOffset d:
                        writer.WriteString("date", d.ToString("O", CultureInfo.InvariantCulture));
                        break;
                    case string[] a:
                        writer.WriteStartArray("strings");
                        foreach (var item in a) writer.WriteStringValue(item);
                        writer.WriteEndArray();
                        break;
                    default:
                        throw new ArgumentException(
                            $"Metadata field '{key}' has a value of type {value.GetType().Name}, which the durable queue cannot store; the supported types are string, int, long, bool, DateTimeOffset and string[].",
                            nameof(metadata));
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static Dictionary<string, object?> ReadMetadata(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in doc.RootElement.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Null)
            {
                result[field.Name] = null;
                continue;
            }

            var tagged = field.Value.EnumerateObject().First();
            result[field.Name] = tagged.Name switch
            {
                "string" => tagged.Value.GetString(),
                "int" => tagged.Value.GetInt32(),
                "long" => tagged.Value.GetInt64(),
                "bool" => tagged.Value.GetBoolean(),
                "date" => DateTimeOffset.ParseExact(tagged.Value.GetString()!, "O", CultureInfo.InvariantCulture, DateTimeStyles.None),
                "strings" => tagged.Value.EnumerateArray().Select(e => e.GetString()!).ToArray(),
                _ => throw new JsonException($"Unknown metadata value type '{tagged.Name}'."),
            };
        }

        return result;
    }
}
