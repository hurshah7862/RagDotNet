using RagDotNet.Access;
using RagDotNet.Documents;
using RagDotNet.Ingestion;

namespace RagDotNet.Hosting;

/// <summary>Converts between jobs and the rows an <see cref="IIngestionJobStore"/> keeps.</summary>
internal static class JobRecords
{
    public static ValueTask<StoredIngestionJob> CaptureAsync(IngestionJob job, DateTimeOffset now, CancellationToken ct) =>
        throw new NotImplementedException();

    public static DocumentSource Rebuild(StoredIngestionJob row) => throw new NotImplementedException();

    public static AccessScope? ReadScope(StoredIngestionJob row) => throw new NotImplementedException();

    public static IngestionJobStatus ToStatus(StoredIngestionJob row) => throw new NotImplementedException();

    public static string WriteResult(IngestResult result) => throw new NotImplementedException();
}

/// <summary>The document within its scope's partition: jobs with the same key write the same document.</summary>
internal static class DocumentKeys
{
    public static string For(string documentId, AccessScope? scope) => throw new NotImplementedException();
}
