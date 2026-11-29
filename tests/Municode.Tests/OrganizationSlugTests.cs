using Municode.Common.Services;

namespace Municode.Tests;

public sealed class OrganizationSlugTests
{
    [Theory]
    [InlineData("New Team", "new-team")]
    [InlineData("  Punctuation!!! & Café  ", "punctuation-caf")]
    [InlineData("!!!", "organization")]
    [InlineData("A--B", "a-b")]
    public void NormalizesNames(string name, string expected)
    {
        Assert.Equal(expected, OrganizationSlug.Normalize(name));
    }

    [Fact]
    public void TruncatesLongNamesToExistingLengthLimit()
    {
        var slug = OrganizationSlug.Normalize("A".PadRight(100, 'x'));
        Assert.Equal(63, slug.Length);
        Assert.Matches("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", slug);
    }

    [Fact]
    public void AppendsCollisionSuffixWithinLengthLimit()
    {
        var baseSlug = new string('a', 63);
        Assert.Equal(new string('a', 61) + "-2", OrganizationSlug.WithSuffix(baseSlug, "-2"));
    }
}
