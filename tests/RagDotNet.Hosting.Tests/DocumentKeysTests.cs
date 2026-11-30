using RagDotNet.Access;

namespace RagDotNet.Hosting.Tests;

public sealed class DocumentKeysTests
{
    private static AccessScope Scope(params (string Key, string Value)[] partition) =>
        new(partition.ToDictionary(p => p.Key, p => p.Value));

    [Fact]
    public void Keys_contain_no_control_characters()
    {
        // PostgreSQL text cannot hold NUL, so a key must be storable as text in every database.
        var keys = new[] { DocumentKeys.For("doc", null), DocumentKeys.For("doc", Scope(("tenant", "a"))), DocumentKeys.For("d\0c\n", Scope()) };

        Assert.All(keys, k => Assert.DoesNotContain(k, char.IsControl));
    }

    [Fact]
    public void Keys_are_the_same_for_the_same_document_and_partition_in_any_order() =>
        Assert.Equal(
            DocumentKeys.For("doc", Scope(("a", "1"), ("b", "2"))),
            DocumentKeys.For("doc", Scope(("b", "2"), ("a", "1"))));

    [Theory]
    [InlineData("doc", "doc2")]
    [InlineData("a=1", "doc")]
    public void Keys_differ_for_different_documents(string first, string second) =>
        Assert.NotEqual(DocumentKeys.For(first, null), DocumentKeys.For(second, null));

    [Fact]
    public void Keys_differ_by_partition_and_full_access()
    {
        var keys = new[]
        {
            DocumentKeys.For("doc", null),
            DocumentKeys.For("doc", Scope()),
            DocumentKeys.For("doc", Scope(("t", "a"))),
            DocumentKeys.For("doc", Scope(("t", "a\",\"b"))),
            DocumentKeys.For("doc", Scope(("t", "a"), ("u", "b"))),
            DocumentKeys.For("doc", Scope(("a=b", "c"))),
            DocumentKeys.For("doc", Scope(("a", "b=c"))),
        };

        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
    }
}
