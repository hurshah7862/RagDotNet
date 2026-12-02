using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace RagDotNet.VectorData.Sqlite;

/// <summary>
/// One write turn per database file in this process, shared by every <see cref="SqliteVectorStore"/> on that file.
/// SQLite allows one writer at a time, and Microsoft.Data.Sqlite's busy wait is not fair: with many writers, one can be
/// passed over until its busy timeout ends and it fails with "database is locked". Writers in this process queue here
/// instead, so each asks SQLite for the lock only when no other writer from this process holds it. Writers in other
/// processes still rely on the busy timeout.
/// </summary>
internal static class WriteQueue
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>The queue for the database <paramref name="builder"/> names: its full path, or the connection string for an in-memory database.</summary>
    public static SemaphoreSlim For(SqliteConnectionStringBuilder builder, bool isFile) =>
        Turns.GetOrAdd(isFile ? Path.GetFullPath(builder.DataSource) : builder.ToString(), _ => new SemaphoreSlim(1, 1));
}
