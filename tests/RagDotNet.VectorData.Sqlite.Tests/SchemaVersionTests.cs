using Microsoft.Data.Sqlite;
using Microsoft.Extensions.VectorData;

namespace RagDotNet.VectorData.Sqlite.Tests;

/// <summary>The database records the store's schema version; a newer one is refused before anything is read or written.</summary>
public sealed class SchemaVersionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object? Scalar(TempDatabase db, string sql)
    {
        using var connection = new SqliteConnection(db.ConnectionString + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public void A_new_database_records_schema_version_1()
    {
        using var db = new TempDatabase();
        using (new SqliteVectorStore(db.ConnectionString))
        {
        }

        Assert.Equal(1L, Scalar(db, "SELECT version FROM ragdotnet_schema WHERE name = 'vector-store';"));
    }

    [Fact]
    public void A_newer_schema_version_is_refused()
    {
        using var db = new TempDatabase();
        using (new SqliteVectorStore(db.ConnectionString))
        {
        }

        Scalar(db, "UPDATE ragdotnet_schema SET version = 2 WHERE name = 'vector-store';");

        var e = Assert.Throws<VectorStoreException>(() => new SqliteVectorStore(db.ConnectionString));
        Assert.Contains("was written by a newer version of RagDotNet (format 2; this version reads up to 1)", e.Message, StringComparison.Ordinal);
        Assert.Equal(2L, Scalar(db, "SELECT version FROM ragdotnet_schema WHERE name = 'vector-store';")); // refused, not overwritten
    }

    [Fact]
    public async Task A_database_from_a_preview_gets_version_1_and_keeps_its_data()
    {
        using var db = new TempDatabase();
        using (var store = new SqliteVectorStore(db.ConnectionString))
        {
            var c = store.GetDynamicCollection("c1", CollectionTests.Definition(typeof(string)));
            await c.EnsureCollectionExistsAsync(Ct);
            await c.UpsertAsync(CollectionTests.Full("k1"), Ct);
        }

        Scalar(db, "DROP TABLE ragdotnet_schema;"); // a 1.0.0-preview.8 database has none

        using var reopened = new SqliteVectorStore(db.ConnectionString);
        Assert.Equal(1L, Scalar(db, "SELECT version FROM ragdotnet_schema WHERE name = 'vector-store';"));
        Assert.NotNull(await reopened.GetDynamicCollection("c1", CollectionTests.Definition(typeof(string))).GetAsync("k1", cancellationToken: Ct));
    }
}
