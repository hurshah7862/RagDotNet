using Microsoft.Data.Sqlite;
using RagDotNet.Storage;

namespace RagDotNet.Hosting;

/// <summary>
/// An <see cref="IIngestionJobStore"/> on SQLite, for one machine: several processes may share the database file on a local disk
/// (not a network file system). It creates its tables on first use and switches the database to write-ahead logging.
/// </summary>
/// <remarks>
/// Every write runs in an immediate transaction, so SQLite's single writer lock orders claims, pauses and cancels across processes.
/// Tables: <c>ragdotnet_ingestion_jobs</c> and <c>ragdotnet_ingestion_queue</c>.
/// </remarks>
public sealed class SqliteIngestionJobStore : IIngestionJobStore
{
    private const string Jobs = "ragdotnet_ingestion_jobs";
    private const string Queue = "ragdotnet_ingestion_queue";

    private const string Columns =
        "sequence, job_id, document_key, document_id, file_name, content_type, title, metadata_json, content, file_path, scope_json, " +
        "state, attempts, result_json, error, updated_at, not_before, lease_owner, lease_expires_at, cancel_requested";

    /// <summary>The table layout this build writes and the newest it reads.</summary>
    private const int SchemaVersion = 1;

    private const int Queued = (int)IngestionJobState.Queued;
    private const int Running = (int)IngestionJobState.Running;
    private const string FinishedStates = "(2, 3, 4)";

    private readonly string _connectionString;

    /// <summary>Creates a store on a SQLite database.</summary>
    /// <param name="connectionString">A Microsoft.Data.Sqlite connection string, such as <c>Data Source=jobs.db</c>.</param>
    /// <exception cref="ArgumentException">
    /// The connection string is empty, or names an in-memory or temporary database (<c>:memory:</c>, <c>Mode=Memory</c> or an empty
    /// data source), which would lose every job when the app stops.
    /// </exception>
    public SqliteIngestionJobStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var parsed = new SqliteConnectionStringBuilder(connectionString);
        if (parsed.Mode == SqliteOpenMode.Memory || string.IsNullOrEmpty(parsed.DataSource) || parsed.DataSource == ":memory:")
            throw new ArgumentException(
                "The job store needs a database file, such as \"Data Source=jobs.db\": an in-memory or temporary database loses every job when the app stops.",
                nameof(connectionString));
        _connectionString = connectionString;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Built only from constants in this class; values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static long Ticks(DateTimeOffset value) => value.UtcTicks;

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);

    /// <summary>Runs <paramref name="body"/> in an immediate (write-locked) transaction and commits it.</summary>
    private async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> body, CancellationToken ct)
    {
        var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = connection.BeginTransaction(deferred: false);
            await using (transaction.ConfigureAwait(false))
            {
                var result = await body(connection, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
        }
    }

    private async Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> body, CancellationToken ct)
    {
        var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
            return await body(connection).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using (var wal = Command(connection, null, "PRAGMA journal_mode = WAL;"))
                await wal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            var transaction = connection.BeginTransaction(deferred: false);
            await using (transaction.ConfigureAwait(false))
            {
                using var create = Command(connection, transaction, $"""
                    CREATE TABLE IF NOT EXISTS {Jobs} (
                        sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                        job_id TEXT NOT NULL UNIQUE,
                        document_key TEXT NOT NULL,
                        document_id TEXT NOT NULL,
                        file_name TEXT NOT NULL,
                        content_type TEXT,
                        title TEXT,
                        metadata_json TEXT NOT NULL,
                        content BLOB,
                        file_path TEXT,
                        scope_json TEXT,
                        state INTEGER NOT NULL,
                        attempts INTEGER NOT NULL,
                        result_json TEXT,
                        error TEXT,
                        updated_at INTEGER NOT NULL,
                        not_before INTEGER NOT NULL,
                        lease_owner TEXT,
                        lease_expires_at INTEGER,
                        cancel_requested INTEGER NOT NULL DEFAULT 0);
                    CREATE INDEX IF NOT EXISTS {Jobs}_ready ON {Jobs} (state, not_before);
                    CREATE INDEX IF NOT EXISTS {Jobs}_document ON {Jobs} (document_key, state);
                    CREATE TABLE IF NOT EXISTS {Queue} (
                        id INTEGER PRIMARY KEY CHECK (id = 1), paused INTEGER NOT NULL, schema_version INTEGER NOT NULL DEFAULT {SchemaVersion});
                    INSERT OR IGNORE INTO {Queue} (id, paused) VALUES (1, 0);
                    """);
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                // Tables from 1.0.0-preview.8 have no version, and their rows are already in format 1.
                using (var hasVersion = Command(connection, transaction, $"SELECT COUNT(*) FROM pragma_table_info('{Queue}') WHERE name = 'schema_version';"))
                {
                    if (await ScalarAsync(hasVersion, cancellationToken).ConfigureAwait(false) == 0)
                    {
                        using var add = Command(connection, transaction, $"ALTER TABLE {Queue} ADD COLUMN schema_version INTEGER NOT NULL DEFAULT {SchemaVersion};");
                        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                using (var version = Command(connection, transaction, $"SELECT schema_version FROM {Queue} WHERE id = 1;"))
                {
                    var found = (int)await ScalarAsync(version, cancellationToken).ConfigureAwait(false);
                    if (found > SchemaVersion)
                        throw new RagFormatException($"The ingestion job tables in '{new SqliteConnectionStringBuilder(_connectionString).DataSource}'", found, SchemaVersion);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        try
        {
            return await WriteAsync(async (c, t) =>
            {
                using var insert = Command(c, t, $"""
                    INSERT INTO {Jobs} (job_id, document_key, document_id, file_name, content_type, title, metadata_json, content, file_path,
                        scope_json, state, attempts, result_json, error, updated_at, not_before, lease_owner, lease_expires_at, cancel_requested)
                    VALUES ($job_id, $document_key, $document_id, $file_name, $content_type, $title, $metadata_json, $content, $file_path,
                        $scope_json, $state, $attempts, $result_json, $error, $updated_at, $not_before, $lease_owner, $lease_expires_at, $cancel_requested)
                    RETURNING sequence;
                    """,
                    ("$job_id", job.JobId), ("$document_key", job.DocumentKey), ("$document_id", job.DocumentId), ("$file_name", job.FileName),
                    ("$content_type", job.ContentType), ("$title", job.Title), ("$metadata_json", job.MetadataJson), ("$content", job.Content),
                    ("$file_path", job.FilePath), ("$scope_json", job.ScopeJson), ("$state", (int)job.State), ("$attempts", job.Attempts),
                    ("$result_json", job.ResultJson), ("$error", job.Error), ("$updated_at", Ticks(job.UpdatedAt)), ("$not_before", Ticks(job.NotBefore)),
                    ("$lease_owner", job.LeaseOwner), ("$lease_expires_at", job.LeaseExpiresAt is { } e ? Ticks(e) : null),
                    ("$cancel_requested", job.CancelRequested ? 1 : 0));
                return (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) // SQLITE_CONSTRAINT: the job id exists
        {
            throw new ArgumentException($"A job with id '{job.JobId}' exists.", nameof(job), e);
        }
    }

    private static StoredIngestionJob ReadRow(SqliteDataReader r) => new()
    {
        Sequence = r.GetInt64(0),
        JobId = r.GetString(1),
        DocumentKey = r.GetString(2),
        DocumentId = r.GetString(3),
        FileName = r.GetString(4),
        ContentType = r.IsDBNull(5) ? null : r.GetString(5),
        Title = r.IsDBNull(6) ? null : r.GetString(6),
        MetadataJson = r.GetString(7),
        Content = r.IsDBNull(8) ? null : (byte[])r.GetValue(8),
        FilePath = r.IsDBNull(9) ? null : r.GetString(9),
        ScopeJson = r.IsDBNull(10) ? null : r.GetString(10),
        State = (IngestionJobState)r.GetInt32(11),
        Attempts = r.GetInt32(12),
        ResultJson = r.IsDBNull(13) ? null : r.GetString(13),
        Error = r.IsDBNull(14) ? null : r.GetString(14),
        UpdatedAt = Time(r.GetInt64(15)),
        NotBefore = Time(r.GetInt64(16)),
        LeaseOwner = r.IsDBNull(17) ? null : r.GetString(17),
        LeaseExpiresAt = r.IsDBNull(18) ? null : Time(r.GetInt64(18)),
        CancelRequested = r.GetInt64(19) != 0,
    };

    private static async Task<StoredIngestionJob?> ReadOneAsync(SqliteCommand command, CancellationToken ct)
    {
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRow(reader) : null;
    }

    private static async Task<long> ScalarAsync(SqliteCommand command, CancellationToken ct) =>
        Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public async ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return await ReadAsync(async c =>
        {
            using var select = Command(c, null, $"SELECT {Columns} FROM {Jobs} WHERE job_id = $id;", ("$id", jobId));
            return await ReadOneAsync(select, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default) =>
        (int)await ReadAsync(async c =>
        {
            using var count = Command(c, null, $"SELECT COUNT(*) FROM {Jobs} WHERE state IN ({Queued}, {Running});");
            return await ScalarAsync(count, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return await WriteAsync(async (c, t) =>
        {
            using var claim = Command(c, t, $"""
                UPDATE {Jobs}
                SET state = {Running}, attempts = attempts + 1, lease_owner = $owner, lease_expires_at = $until, updated_at = $now
                WHERE sequence = (
                    SELECT j.sequence FROM {Jobs} j
                    WHERE ((j.state = {Queued} AND j.not_before <= $now) OR (j.state = {Running} AND j.lease_expires_at <= $now))
                      AND NOT EXISTS (
                          SELECT 1 FROM {Jobs} r
                          WHERE r.document_key = j.document_key AND r.sequence <> j.sequence AND r.state = {Running} AND r.lease_expires_at > $now)
                      AND (SELECT paused FROM {Queue} WHERE id = 1) = 0
                    ORDER BY j.sequence
                    LIMIT 1)
                RETURNING {Columns};
                """,
                ("$owner", owner), ("$until", Ticks(leaseUntil)), ("$now", Ticks(now)));
            return await ReadOneAsync(claim, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(owner);
        return await WriteAsync(async (c, t) =>
        {
            using var renew = Command(c, t, $"""
                UPDATE {Jobs} SET lease_expires_at = $until
                WHERE job_id = $id AND state = {Running} AND lease_owner = $owner AND lease_expires_at > $now
                RETURNING cancel_requested;
                """,
                ("$id", jobId), ("$owner", owner), ("$now", Ticks(now)), ("$until", Ticks(leaseUntil)));
            var flag = await renew.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return flag is null ? LeaseRenewal.Lost : Convert.ToInt64(flag, System.Globalization.CultureInfo.InvariantCulture) != 0 ? LeaseRenewal.CancelRequested : LeaseRenewal.Held;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(update);
        var finished = update.State is IngestionJobState.Succeeded or IngestionJobState.Failed or IngestionJobState.Cancelled;
        return await WriteAsync(async (c, t) =>
        {
            using var write = Command(c, t, $"""
                UPDATE {Jobs}
                SET state = $state, result_json = $result, error = $error, updated_at = $updated, not_before = $not_before,
                    content = CASE WHEN $finished = 1 THEN NULL ELSE content END, lease_owner = NULL, lease_expires_at = NULL
                WHERE job_id = $id AND state = {Running} AND lease_owner = $owner;
                """,
                ("$id", jobId), ("$owner", owner), ("$state", (int)update.State), ("$result", update.ResultJson), ("$error", update.Error),
                ("$updated", Ticks(update.UpdatedAt)), ("$not_before", Ticks(update.NotBefore)), ("$finished", finished ? 1 : 0));
            return await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return await WriteAsync(async (c, t) =>
        {
            using var queued = Command(c, t,
                $"UPDATE {Jobs} SET state = {(int)IngestionJobState.Cancelled}, updated_at = $now, content = NULL WHERE job_id = $id AND state = {Queued};",
                ("$id", jobId), ("$now", Ticks(now)));
            if (await queued.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1) return CancelRequestResult.Cancelled;

            using var running = Command(c, t, $"UPDATE {Jobs} SET cancel_requested = 1 WHERE job_id = $id AND state = {Running};", ("$id", jobId));
            return await running.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1
                ? CancelRequestResult.Requested
                : CancelRequestResult.NotCancellable;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentKey);
        return await ReadAsync(async c =>
        {
            using var find = Command(c, null, $"""
                SELECT job_id FROM {Jobs}
                WHERE document_key = $key AND sequence > $sequence AND state = {(int)IngestionJobState.Succeeded}
                ORDER BY sequence LIMIT 1;
                """,
                ("$key", documentKey), ("$sequence", sequence));
            return (string?)await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default) =>
        await WriteAsync(async (c, t) =>
        {
            using var set = Command(c, t, $"UPDATE {Queue} SET paused = $paused WHERE id = 1;", ("$paused", paused ? 1 : 0));
            return await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        (int)await ReadAsync(async c =>
        {
            using var count = Command(c, null, $"SELECT COUNT(*) FROM {Jobs} WHERE state = {Running} AND lease_expires_at > $now;", ("$now", Ticks(now)));
            return await ScalarAsync(count, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(owner);
        return await WriteAsync(async (c, t) =>
        {
            using var release = Command(c, t, $"""
                UPDATE {Jobs}
                SET state = {Queued}, attempts = attempts - 1, lease_owner = NULL, lease_expires_at = NULL, not_before = $now, updated_at = $now
                WHERE job_id = $id AND state = {Running} AND lease_owner = $owner;
                """,
                ("$id", jobId), ("$owner", owner), ("$now", Ticks(now)));
            return await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) =>
        await WriteAsync(async (c, t) =>
        {
            using var delete = Command(c, t, $"DELETE FROM {Jobs} WHERE state IN {FinishedStates} AND updated_at <= $cutoff;", ("$cutoff", Ticks(cutoff)));
            return await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
}
