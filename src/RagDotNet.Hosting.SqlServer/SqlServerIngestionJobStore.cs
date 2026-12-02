using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using RagDotNet.Storage;

namespace RagDotNet.Hosting;

/// <summary>
/// An <see cref="IIngestionJobStore"/> on SQL Server 2019 or later (or Azure SQL Database), shared safely by app instances on
/// several machines. It creates its schema and tables on first use.
/// </summary>
/// <remarks>
/// Every claim first takes an update lock on the queue's control row, so claims are ordered against each other and against
/// pausing; the other writes are single conditional statements. Reads that decide a write use locking reads, so the store behaves
/// the same with read committed snapshot isolation on. Job ids and document keys are compared exactly, whatever the database's
/// collation, and may be of any length (they are indexed by their SHA-256 hash). Tables: <c>ragdotnet_ingestion_jobs</c> and
/// <c>ragdotnet_ingestion_queue</c>, in the schema given (by default <c>dbo</c>).
/// </remarks>
public sealed partial class SqlServerIngestionJobStore : IIngestionJobStore
{
    private const string Columns =
        "sequence, job_id, document_key, document_id, file_name, content_type, title, metadata_json, content, file_path, scope_json, " +
        "state, attempts, result_json, error, updated_at, not_before, lease_owner, lease_expires_at, cancel_requested";

    private const string InsertedColumns =
        "inserted.sequence, inserted.job_id, inserted.document_key, inserted.document_id, inserted.file_name, inserted.content_type, " +
        "inserted.title, inserted.metadata_json, inserted.content, inserted.file_path, inserted.scope_json, inserted.state, " +
        "inserted.attempts, inserted.result_json, inserted.error, inserted.updated_at, inserted.not_before, inserted.lease_owner, " +
        "inserted.lease_expires_at, inserted.cancel_requested";

    // Ordinal comparison, whatever the database's default collation.
    private const string Binary = "COLLATE Latin1_General_100_BIN2";

    private const string JobIs = "job_hash = CAST(HASHBYTES('SHA2_256', @id) AS binary(32)) AND job_id = @id";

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

    /// <summary>Creates a store on a SQL Server database.</summary>
    /// <param name="connectionString">A Microsoft.Data.SqlClient connection string.</param>
    /// <param name="schema">
    /// The schema that holds the job tables: letters, digits and underscores, not starting with a digit, at most 128 characters.
    /// It is created if missing.
    /// </param>
    /// <exception cref="ArgumentException">The connection string is empty, or the schema is not a plain identifier.</exception>
    public SqlServerIngestionJobStore(string connectionString, string schema = "dbo")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Length > 128 || !Identifier().IsMatch(schema))
            throw new ArgumentException(
                "The schema must be letters, digits and underscores, not start with a digit, and be at most 128 characters.", nameof(schema));

        _connectionString = connectionString;
        _schema = schema;
        _jobs = $"[{schema}].ragdotnet_ingestion_jobs";
        _queue = $"[{schema}].ragdotnet_ingestion_queue";
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(_connectionString);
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

    private static SqlCommand Command(SqlConnection connection, SqlTransaction? transaction, string sql, params SqlParameter[] parameters)
    {
#pragma warning disable CA2100 // Built only from constants and the validated schema name; values are parameters.
        var command = new SqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static SqlParameter Text(string name, string? value) => new(name, SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter Int(string name, int value) => new(name, SqlDbType.Int) { Value = value };

    private static SqlParameter Long(string name, long value) => new(name, SqlDbType.BigInt) { Value = value };

    private static SqlParameter Bit(string name, bool value) => new(name, SqlDbType.Bit) { Value = value };

    private static SqlParameter Ticks(string name, DateTimeOffset? value) =>
        new(name, SqlDbType.BigInt) { Value = value is { } v ? v.UtcTicks : DBNull.Value };

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);

    private async Task<T> RunAsync<T>(Func<SqlConnection, Task<T>> body, CancellationToken ct)
    {
        var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
            return await body(connection).ConfigureAwait(false);
    }

    private async Task<T> TransactionAsync<T>(Func<SqlConnection, SqlTransaction, Task<T>> body, CancellationToken ct)
    {
        var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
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
            async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
            {
                using var command = Command(c, t, sql, parameters);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Instances initializing at once take turns.
            await ExecuteAsync(
                "EXEC sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';",
                Text("@resource", "ragdotnet_ingestion:" + _schema)).ConfigureAwait(false);

            // Only when missing, so a user who may not create schemas can use one made for it.
            await ExecuteAsync($"IF SCHEMA_ID(@schema) IS NULL EXEC(N'CREATE SCHEMA [{_schema}]');", Text("@schema", _schema)).ConfigureAwait(false);

            await ExecuteAsync($"""
                IF OBJECT_ID(N'{_jobs}', N'U') IS NULL
                CREATE TABLE {_jobs} (
                    sequence bigint IDENTITY(1, 1) NOT NULL PRIMARY KEY,
                    job_id nvarchar(max) {Binary} NOT NULL,
                    job_hash AS CAST(HASHBYTES('SHA2_256', job_id) AS binary(32)) PERSISTED,
                    document_key nvarchar(max) {Binary} NOT NULL,
                    document_hash AS CAST(HASHBYTES('SHA2_256', document_key) AS binary(32)) PERSISTED,
                    document_id nvarchar(max) NOT NULL,
                    file_name nvarchar(max) NOT NULL,
                    content_type nvarchar(max) NULL,
                    title nvarchar(max) NULL,
                    metadata_json nvarchar(max) NOT NULL,
                    content varbinary(max) NULL,
                    file_path nvarchar(max) NULL,
                    scope_json nvarchar(max) NULL,
                    state int NOT NULL,
                    attempts int NOT NULL,
                    result_json nvarchar(max) NULL,
                    error nvarchar(max) NULL,
                    updated_at bigint NOT NULL,
                    not_before bigint NOT NULL,
                    lease_owner nvarchar(max) {Binary} NULL,
                    lease_expires_at bigint NULL,
                    cancel_requested bit NOT NULL DEFAULT 0);
                """).ConfigureAwait(false);
            await ExecuteAsync($"""
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{_jobs}') AND name = N'ragdotnet_ingestion_jobs_id')
                    CREATE UNIQUE INDEX ragdotnet_ingestion_jobs_id ON {_jobs} (job_hash);
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{_jobs}') AND name = N'ragdotnet_ingestion_jobs_ready')
                    CREATE INDEX ragdotnet_ingestion_jobs_ready ON {_jobs} (state, not_before);
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{_jobs}') AND name = N'ragdotnet_ingestion_jobs_document')
                    CREATE INDEX ragdotnet_ingestion_jobs_document ON {_jobs} (document_hash, state);
                IF OBJECT_ID(N'{_queue}', N'U') IS NULL
                    CREATE TABLE {_queue} (
                        id int NOT NULL PRIMARY KEY CHECK (id = 1), paused bit NOT NULL,
                        schema_version int NOT NULL CONSTRAINT ragdotnet_ingestion_queue_schema_version DEFAULT {SchemaVersion});
                """).ConfigureAwait(false);
            await ExecuteAsync($"IF NOT EXISTS (SELECT 1 FROM {_queue} WHERE id = 1) INSERT INTO {_queue} (id, paused) VALUES (1, 0);").ConfigureAwait(false);

            // Tables from 1.0.0-preview.8 have no version, and their rows are already in format 1.
            await ExecuteAsync($"""
                IF COL_LENGTH(N'{_queue}', N'schema_version') IS NULL
                    ALTER TABLE {_queue} ADD schema_version int NOT NULL CONSTRAINT ragdotnet_ingestion_queue_schema_version DEFAULT {SchemaVersion};
                """).ConfigureAwait(false);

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
        try
        {
            return await RunAsync(async c =>
            {
                using var insert = Command(c, null, $"""
                    INSERT INTO {_jobs} (job_id, document_key, document_id, file_name, content_type, title, metadata_json, content, file_path,
                        scope_json, state, attempts, result_json, error, updated_at, not_before, lease_owner, lease_expires_at, cancel_requested)
                    OUTPUT inserted.sequence
                    VALUES (@job_id, @document_key, @document_id, @file_name, @content_type, @title, @metadata_json, @content, @file_path,
                        @scope_json, @state, @attempts, @result_json, @error, @updated_at, @not_before, @lease_owner, @lease_expires_at, @cancel_requested);
                    """,
                    Text("@job_id", job.JobId), Text("@document_key", job.DocumentKey), Text("@document_id", job.DocumentId),
                    Text("@file_name", job.FileName), Text("@content_type", job.ContentType), Text("@title", job.Title),
                    Text("@metadata_json", job.MetadataJson),
                    new SqlParameter("@content", SqlDbType.VarBinary, -1) { Value = (object?)job.Content ?? DBNull.Value },
                    Text("@file_path", job.FilePath), Text("@scope_json", job.ScopeJson), Int("@state", (int)job.State),
                    Int("@attempts", job.Attempts), Text("@result_json", job.ResultJson), Text("@error", job.Error),
                    Ticks("@updated_at", job.UpdatedAt), Ticks("@not_before", job.NotBefore), Text("@lease_owner", job.LeaseOwner),
                    Ticks("@lease_expires_at", job.LeaseExpiresAt), Bit("@cancel_requested", job.CancelRequested));
                return (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627) // duplicate key: the job id exists
        {
            throw new ArgumentException($"A job with id '{job.JobId}' exists.", nameof(job), e);
        }
    }

    private static StoredIngestionJob ReadRow(SqlDataReader r) => new()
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

    private static async Task<StoredIngestionJob?> ReadOneAsync(SqlCommand command, CancellationToken ct)
    {
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRow(reader) : null;
    }

    private static async Task<int> CountAsync(SqlCommand command, CancellationToken ct) =>
        (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;

    /// <inheritdoc />
    public async ValueTask<StoredIngestionJob?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return await RunAsync(async c =>
        {
            using var select = Command(c, null, $"SELECT {Columns} FROM {_jobs} WHERE {JobIs};", Text("@id", jobId));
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
            // The update lock on the control row, held to the end of the transaction, orders this claim after any other claim or
            // pause in progress; the per-document check below then sees every committed claim.
            using (var control = Command(c, t, $"SELECT paused FROM {_queue} WITH (UPDLOCK, HOLDLOCK) WHERE id = 1;"))
            {
                if ((bool)(await control.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!) return null;
            }

            // The update reads the candidate under an update lock (READCOMMITTEDLOCK, also under snapshot isolation), so a cancel or
            // release that changed the row meanwhile is seen before the claim writes it.
            using var claim = Command(c, t, $"""
                WITH next AS (
                    SELECT TOP (1) * FROM {_jobs} j WITH (UPDLOCK, READCOMMITTEDLOCK)
                    WHERE ((j.state = {Queued} AND j.not_before <= @now) OR (j.state = {Running} AND j.lease_expires_at <= @now))
                      AND NOT EXISTS (
                          SELECT 1 FROM {_jobs} r WITH (READCOMMITTEDLOCK)
                          WHERE r.document_hash = j.document_hash AND r.document_key = j.document_key AND r.sequence <> j.sequence
                            AND r.state = {Running} AND r.lease_expires_at > @now)
                    ORDER BY j.sequence)
                UPDATE next
                SET state = {Running}, attempts = attempts + 1, lease_owner = @owner, lease_expires_at = @until, updated_at = @now
                OUTPUT {InsertedColumns};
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
                OUTPUT inserted.cancel_requested
                WHERE {JobIs} AND state = {Running} AND lease_owner = @owner AND lease_expires_at > @now;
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
                    content = CASE WHEN @finished = 1 THEN NULL ELSE content END, lease_owner = NULL, lease_expires_at = NULL
                WHERE {JobIs} AND state = {Running} AND lease_owner = @owner;
                """,
                Text("@id", jobId), Text("@owner", owner), Int("@state", (int)update.State), Text("@result", update.ResultJson),
                Text("@error", update.Error), Ticks("@updated", update.UpdatedAt), Ticks("@not_before", update.NotBefore),
                Bit("@finished", finished));
            return await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<CancelRequestResult> RequestCancelAsync(string jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return await RunAsync(async c =>
        {
            // One statement, so a job moving between Queued and Running meanwhile is either cancelled or flagged, never missed.
            using var cancel = Command(c, null, $"""
                UPDATE {_jobs}
                SET state = CASE WHEN state = {Queued} THEN {Cancelled} ELSE state END,
                    updated_at = CASE WHEN state = {Queued} THEN @now ELSE updated_at END,
                    content = CASE WHEN state = {Queued} THEN NULL ELSE content END,
                    cancel_requested = CASE WHEN state = {Running} THEN 1 ELSE cancel_requested END
                OUTPUT inserted.state
                WHERE {JobIs} AND state IN ({Queued}, {Running});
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
                SELECT TOP (1) job_id FROM {_jobs}
                WHERE document_hash = CAST(HASHBYTES('SHA2_256', @key) AS binary(32)) AND document_key = @key
                  AND sequence > @sequence AND state = {(int)IngestionJobState.Succeeded}
                ORDER BY sequence;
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
            using var set = Command(c, null, $"UPDATE {_queue} SET paused = @paused WHERE id = 1;", Bit("@paused", paused));
            return await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<int> CountRunningAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        await RunAsync(async c =>
        {
            using var count = Command(c, null,
                $"SELECT COUNT(*) FROM {_jobs} WITH (READCOMMITTEDLOCK) WHERE state = {Running} AND lease_expires_at > @now;", Ticks("@now", now));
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
                WHERE {JobIs} AND state = {Running} AND lease_owner = @owner;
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
