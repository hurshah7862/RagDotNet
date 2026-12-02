using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using RagDotNet.Storage;

namespace RagDotNet.Hosting;

/// <summary>
/// An <see cref="IIngestionJobStore"/> on PostgreSQL, shared safely by app instances on several machines. It creates its schema and
/// tables on first use.
/// </summary>
/// <remarks>
/// Every claim first locks the queue's control row, so claims are ordered against each other and against pausing; the other writes
/// are single conditional statements, rechecked under PostgreSQL's row locks. Tables: <c>ragdotnet_ingestion_jobs</c> and
/// <c>ragdotnet_ingestion_queue</c>, in the schema given (by default <c>public</c>).
/// </remarks>
public sealed partial class PostgreSqlIngestionJobStore : IIngestionJobStore
{
    private const string Columns =
        "sequence, job_id, document_key, document_id, file_name, content_type, title, metadata_json, content, file_path, scope_json, " +
        "state, attempts, result_json, error, updated_at, not_before, lease_owner, lease_expires_at, cancel_requested";

    /// <summary>The table layout this build writes and the newest it reads.</summary>
    private const int SchemaVersion = 1;

    private const int Queued = (int)IngestionJobState.Queued;
    private const int Running = (int)IngestionJobState.Running;
    private const int Cancelled = (int)IngestionJobState.Cancelled;
    private const string FinishedStates = "(2, 3, 4)";

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _jobs;
    private readonly string _queue;

    /// <summary>Creates a store on a PostgreSQL database.</summary>
    /// <param name="connectionString">An Npgsql connection string.</param>
    /// <param name="schema">
    /// The schema that holds the job tables: letters, digits and underscores, not starting with a digit, at most 63 characters.
    /// It is created if missing.
    /// </param>
    /// <exception cref="ArgumentException">The connection string is empty, or the schema is not a plain identifier.</exception>
    public PostgreSqlIngestionJobStore(string connectionString, string schema = "public")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Length > 63 || !Identifier().IsMatch(schema))
            throw new ArgumentException(
                "The schema must be letters, digits and underscores, not start with a digit, and be at most 63 characters.", nameof(schema));

        _connectionString = connectionString;
        _schema = schema;
        _jobs = $"\"{schema}\".ragdotnet_ingestion_jobs";
        _queue = $"\"{schema}\".ragdotnet_ingestion_queue";
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(_connectionString);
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

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params (string Name, object? Value, NpgsqlDbType Type)[] parameters)
    {
#pragma warning disable CA2100 // Built only from constants and the validated schema name; values are parameters.
        var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        foreach (var (name, value, type) in parameters) command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
        return command;
    }

    private static (string, object?, NpgsqlDbType) Text(string name, string? value) => (name, value, NpgsqlDbType.Text);

    private static (string, object?, NpgsqlDbType) Int(string name, int value) => (name, value, NpgsqlDbType.Integer);

    private static (string, object?, NpgsqlDbType) Long(string name, long? value) => (name, value, NpgsqlDbType.Bigint);

    private static (string, object?, NpgsqlDbType) Ticks(string name, DateTimeOffset? value) => (name, value?.UtcTicks, NpgsqlDbType.Bigint);

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);

    private static bool HasNul(string? value) => value is not null && value.Contains('\0', StringComparison.Ordinal);

    private async Task<T> RunAsync<T>(Func<NpgsqlConnection, Task<T>> body, CancellationToken ct)
    {
        var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
            return await body(connection).ConfigureAwait(false);
    }

    private async Task<T> TransactionAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct)
    {
        var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var result = await body(connection, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default) =>
        await TransactionAsync(async (c, t) =>
        {
            // Concurrent CREATE ... IF NOT EXISTS can still collide in PostgreSQL, so instances initializing at once take turns.
            using (var turn = Command(c, t, "SELECT pg_advisory_xact_lock(hashtext(@key));", Text("@key", "ragdotnet_ingestion:" + _schema)))
                await turn.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // CREATE SCHEMA needs CREATE on the database even when the schema exists, so it runs only when the schema is missing.
            using (var exists = Command(c, t, "SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = @schema);", Text("@schema", _schema)))
            {
                if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                {
                    using var schema = Command(c, t, $"CREATE SCHEMA \"{_schema}\";");
                    await schema.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            using var create = Command(c, t, $"""
                CREATE TABLE IF NOT EXISTS {_jobs} (
                    sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    job_id text NOT NULL UNIQUE,
                    document_key text NOT NULL,
                    document_id text NOT NULL,
                    file_name text NOT NULL,
                    content_type text,
                    title text,
                    metadata_json text NOT NULL,
                    content bytea,
                    file_path text,
                    scope_json text,
                    state integer NOT NULL,
                    attempts integer NOT NULL,
                    result_json text,
                    error text,
                    updated_at bigint NOT NULL,
                    not_before bigint NOT NULL,
                    lease_owner text,
                    lease_expires_at bigint,
                    cancel_requested boolean NOT NULL DEFAULT false);
                CREATE INDEX IF NOT EXISTS ragdotnet_ingestion_jobs_ready ON {_jobs} (state, not_before);
                CREATE INDEX IF NOT EXISTS ragdotnet_ingestion_jobs_document ON {_jobs} (document_key, state);
                CREATE TABLE IF NOT EXISTS {_queue} (
                    id integer PRIMARY KEY CHECK (id = 1), paused boolean NOT NULL, schema_version integer NOT NULL DEFAULT {SchemaVersion});
                INSERT INTO {_queue} (id, paused) VALUES (1, false) ON CONFLICT (id) DO NOTHING;
                """);
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // Tables from 1.0.0-preview.8 have no version, and their rows are already in format 1. ALTER runs only then, so an
            // app that does not own the tables still starts.
            using (var hasVersion = Command(c, t, """
                SELECT EXISTS (SELECT 1 FROM information_schema.columns
                               WHERE table_schema = @schema AND table_name = 'ragdotnet_ingestion_queue' AND column_name = 'schema_version');
                """, Text("@schema", _schema)))
            {
                if (!(bool)(await hasVersion.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                {
                    using var add = Command(c, t, $"ALTER TABLE {_queue} ADD COLUMN schema_version integer NOT NULL DEFAULT {SchemaVersion};");
                    await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            using var version = Command(c, t, $"SELECT schema_version FROM {_queue} WHERE id = 1;");
            var found = (int)(await version.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            if (found > SchemaVersion)
                throw new RagFormatException($"The ingestion job tables in schema '{_schema}'", found, SchemaVersion);
            return found;
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<long> InsertAsync(StoredIngestionJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        // PostgreSQL text cannot hold NUL; say which value has one rather than fail with a database error.
        foreach (var (name, value) in new[]
                 {
                     (nameof(job.JobId), job.JobId), (nameof(job.DocumentKey), job.DocumentKey), (nameof(job.DocumentId), job.DocumentId),
                     (nameof(job.FileName), job.FileName), (nameof(job.ContentType), job.ContentType), (nameof(job.Title), job.Title),
                     (nameof(job.MetadataJson), job.MetadataJson), (nameof(job.FilePath), job.FilePath), (nameof(job.ScopeJson), job.ScopeJson),
                     (nameof(job.ResultJson), job.ResultJson), (nameof(job.Error), job.Error), (nameof(job.LeaseOwner), job.LeaseOwner),
                 })
        {
            if (HasNul(value))
                throw new ArgumentException($"The job's {name} contains a NUL character, which PostgreSQL text cannot store.", nameof(job));
        }

        try
        {
            return await RunAsync(async c =>
            {
                using var insert = Command(c, null, $"""
                    INSERT INTO {_jobs} (job_id, document_key, document_id, file_name, content_type, title, metadata_json, content, file_path,
                        scope_json, state, attempts, result_json, error, updated_at, not_before, lease_owner, lease_expires_at, cancel_requested)
                    VALUES (@job_id, @document_key, @document_id, @file_name, @content_type, @title, @metadata_json, @content, @file_path,
                        @scope_json, @state, @attempts, @result_json, @error, @updated_at, @not_before, @lease_owner, @lease_expires_at, @cancel_requested)
                    RETURNING sequence;
                    """,
                    Text("@job_id", job.JobId), Text("@document_key", job.DocumentKey), Text("@document_id", job.DocumentId),
                    Text("@file_name", job.FileName), Text("@content_type", job.ContentType), Text("@title", job.Title),
                    Text("@metadata_json", job.MetadataJson), ("@content", job.Content, NpgsqlDbType.Bytea), Text("@file_path", job.FilePath),
                    Text("@scope_json", job.ScopeJson), Int("@state", (int)job.State), Int("@attempts", job.Attempts),
                    Text("@result_json", job.ResultJson), Text("@error", job.Error), Ticks("@updated_at", job.UpdatedAt),
                    Ticks("@not_before", job.NotBefore), Text("@lease_owner", job.LeaseOwner), Ticks("@lease_expires_at", job.LeaseExpiresAt),
                    ("@cancel_requested", job.CancelRequested, NpgsqlDbType.Boolean));
                return (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ArgumentException($"A job with id '{job.JobId}' exists.", nameof(job), e);
        }
    }

    private static StoredIngestionJob ReadRow(NpgsqlDataReader r) => new()
    {
        Sequence = r.GetInt64(0),
        JobId = r.GetString(1),
        DocumentKey = r.GetString(2),
        DocumentId = r.GetString(3),
        FileName = r.GetString(4),
        ContentType = r.IsDBNull(5) ? null : r.GetString(5),
        Title = r.IsDBNull(6) ? null : r.GetString(6),
        MetadataJson = r.GetString(7),
        Content = r.IsDBNull(8) ? null : r.GetFieldValue<byte[]>(8),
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
        CancelRequested = r.GetBoolean(19),
    };

    private static async Task<StoredIngestionJob?> ReadOneAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRow(reader) : null;
    }

    private static async Task<int> CountAsync(NpgsqlCommand command, CancellationToken ct) =>
        checked((int)(long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!);

    /// <inheritdoc />
    public async ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        if (HasNul(jobId)) return null; // no stored id has one
        return await RunAsync(async c =>
        {
            using var select = Command(c, null, $"SELECT {Columns} FROM {_jobs} WHERE job_id = @id;", Text("@id", jobId));
            return await ReadOneAsync(select, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> CountUnfinishedAsync(CancellationToken cancellationToken = default) =>
        await RunAsync(async c =>
        {
            using var count = Command(c, null, $"SELECT COUNT(*) FROM {_jobs} WHERE state IN ({Queued}, {Running});");
            return await CountAsync(count, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<StoredIngestionJob?> TryClaimAsync(string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return await TransactionAsync(async (c, t) =>
        {
            // The control row lock orders this claim after any other claim or pause in progress, and makes the per-document check
            // below see every committed claim.
            using (var control = Command(c, t, $"SELECT paused FROM {_queue} WHERE id = 1 FOR UPDATE;"))
            {
                if ((bool)(await control.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!) return null;
            }

            // The outer readiness check repeats the inner one, so a cancel or release that changed the row meanwhile is rechecked
            // under the row lock and the claim takes nothing rather than a job that is no longer ready.
            using var claim = Command(c, t, $"""
                UPDATE {_jobs}
                SET state = {Running}, attempts = attempts + 1, lease_owner = @owner, lease_expires_at = @until, updated_at = @now
                WHERE sequence = (
                        SELECT j.sequence FROM {_jobs} j
                        WHERE ((j.state = {Queued} AND j.not_before <= @now) OR (j.state = {Running} AND j.lease_expires_at <= @now))
                          AND NOT EXISTS (
                              SELECT 1 FROM {_jobs} r
                              WHERE r.document_key = j.document_key AND r.sequence <> j.sequence AND r.state = {Running} AND r.lease_expires_at > @now)
                        ORDER BY j.sequence
                        LIMIT 1)
                  AND ((state = {Queued} AND not_before <= @now) OR (state = {Running} AND lease_expires_at <= @now))
                RETURNING {Columns};
                """,
                Text("@owner", owner), Ticks("@until", leaseUntil), Ticks("@now", now));
            return await ReadOneAsync(claim, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<LeaseRenewal> RenewAsync(string jobId, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(owner);
        return await RunAsync(async c =>
        {
            using var renew = Command(c, null, $"""
                UPDATE {_jobs} SET lease_expires_at = @until
                WHERE job_id = @id AND state = {Running} AND lease_owner = @owner AND lease_expires_at > @now
                RETURNING cancel_requested;
                """,
                Text("@id", jobId), Text("@owner", owner), Ticks("@now", now), Ticks("@until", leaseUntil));
            return await renew.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
            {
                null => LeaseRenewal.Lost,
                true => LeaseRenewal.CancelRequested,
                _ => LeaseRenewal.Held,
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> UpdateAsync(string jobId, string owner, IngestionJobUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(update);
        var finished = update.State is IngestionJobState.Succeeded or IngestionJobState.Failed or IngestionJobState.Cancelled;
        return await RunAsync(async c =>
        {
            using var write = Command(c, null, $"""
                UPDATE {_jobs}
                SET state = @state, result_json = @result, error = @error, updated_at = @updated, not_before = @not_before,
                    content = CASE WHEN @finished THEN NULL ELSE content END, lease_owner = NULL, lease_expires_at = NULL
                WHERE job_id = @id AND state = {Running} AND lease_owner = @owner;
                """,
                // An error message is diagnostic text from an exception: a NUL in it is replaced rather than failing the job's update.
                Text("@id", jobId), Text("@owner", owner), Int("@state", (int)update.State), Text("@result", update.ResultJson),
                Text("@error", update.Error?.Replace('\0', '�')), Ticks("@updated", update.UpdatedAt), Ticks("@not_before", update.NotBefore),
                ("@finished", finished, NpgsqlDbType.Boolean));
            return await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        if (HasNul(jobId)) return CancelRequestResult.NotCancellable; // no stored id has one
        return await RunAsync(async c =>
        {
            // One statement, so a job moving between Queued and Running meanwhile is either cancelled or flagged, never missed.
            using var cancel = Command(c, null, $"""
                UPDATE {_jobs}
                SET state = CASE WHEN state = {Queued} THEN {Cancelled} ELSE state END,
                    updated_at = CASE WHEN state = {Queued} THEN @now ELSE updated_at END,
                    content = CASE WHEN state = {Queued} THEN NULL ELSE content END,
                    cancel_requested = CASE WHEN state = {Running} THEN true ELSE cancel_requested END
                WHERE job_id = @id AND state IN ({Queued}, {Running})
                RETURNING state;
                """,
                Text("@id", jobId), Ticks("@now", now));
            return await cancel.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
            {
                null => CancelRequestResult.NotCancellable,
                Cancelled => CancelRequestResult.Cancelled,
                _ => CancelRequestResult.Requested,
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<string?> FindNewerSucceededAsync(string documentKey, long sequence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentKey);
        return await RunAsync(async c =>
        {
            using var find = Command(c, null, $"""
                SELECT job_id FROM {_jobs}
                WHERE document_key = @key AND sequence > @sequence AND state = {(int)IngestionJobState.Succeeded}
                ORDER BY sequence LIMIT 1;
                """,
                Text("@key", documentKey), Long("@sequence", sequence));
            return (string?)await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default) =>
        await RunAsync(async c =>
        {
            // Updating the control row waits for a claim holding its lock, so the claim is visible to the pause's running count.
            using var set = Command(c, null, $"UPDATE {_queue} SET paused = @paused WHERE id = 1;", ("@paused", paused, NpgsqlDbType.Boolean));
            return await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        await RunAsync(async c =>
        {
            using var count = Command(c, null, $"SELECT COUNT(*) FROM {_jobs} WHERE state = {Running} AND lease_expires_at > @now;", Ticks("@now", now));
            return await CountAsync(count, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<bool> ReleaseAsync(string jobId, string owner, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(owner);
        return await RunAsync(async c =>
        {
            using var release = Command(c, null, $"""
                UPDATE {_jobs}
                SET state = {Queued}, attempts = attempts - 1, lease_owner = NULL, lease_expires_at = NULL, not_before = @now, updated_at = @now
                WHERE job_id = @id AND state = {Running} AND lease_owner = @owner;
                """,
                Text("@id", jobId), Text("@owner", owner), Ticks("@now", now));
            return await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteFinishedBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) =>
        await RunAsync(async c =>
        {
            using var delete = Command(c, null, $"DELETE FROM {_jobs} WHERE state IN {FinishedStates} AND updated_at <= @cutoff;", Ticks("@cutoff", cutoff));
            return await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
}
