using System.Globalization;

namespace RagDotNet.Storage;

/// <summary>
/// Stored data was written by a newer version of RagDotNet, in a format this version cannot read. Nothing was read or changed;
/// update the RagDotNet packages.
/// </summary>
public sealed class RagFormatException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="what">What holds the data, such as "A record in collection 'docs'".</param>
    /// <param name="found">The format version found.</param>
    /// <param name="known">The newest format version this version reads.</param>
    public RagFormatException(string what, int found, int known)
        : base(string.Format(
            CultureInfo.InvariantCulture,
            "{0} was written by a newer version of RagDotNet (format {1}; this version reads up to {2}). Update the RagDotNet packages.",
            what, found, known))
    {
        Found = found;
        Known = known;
    }

    /// <summary>The format version found.</summary>
    public int Found { get; }

    /// <summary>The newest format version this version reads.</summary>
    public int Known { get; }
}
