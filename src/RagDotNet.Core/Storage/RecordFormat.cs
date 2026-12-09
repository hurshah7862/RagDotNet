using System.Globalization;

namespace RagDotNet.Storage;

/// <summary>
/// The format version of chunk and manifest records. Every write stamps <see cref="Current"/>; every read checks it. A record
/// with no version (or an older one) is read as is, since there is nothing to migrate yet; a newer one is refused.
/// </summary>
internal static class RecordFormat
{
    /// <summary>The format this build writes and the newest it reads.</summary>
    public const int Current = 1;

    public const string Field = "FormatVersion";

    public static Dictionary<string, object?> Stamp(Dictionary<string, object?> record)
    {
        record[Field] = Current;
        return record;
    }

    /// <exception cref="RagFormatException">The record was written in a newer format.</exception>
    public static Dictionary<string, object?> Check(Dictionary<string, object?> record, string collection)
    {
        var found = record.TryGetValue(Field, out var v) && v is not null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : 0;
        if (found > Current || found == 0) throw new RagFormatException($"A record in collection '{collection}'", found, Current);
        return record;
    }
}
