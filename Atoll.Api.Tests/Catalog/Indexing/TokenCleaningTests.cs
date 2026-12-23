using Atoll.Api.Services.Catalog.Indexing;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog.Indexing;

public class TokenCleaningTests
{
    [Test]
    public async Task SplitAndClean_Separators_SplitIntoTokens()
    {
        await Assert.That(Clean("foo-bar.baz")).IsEquivalentTo(["foo", "bar", "baz"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SplitAndClean_CamelCaseBoundaries_SplitIntoTokens()
    {
        await Assert.That(Clean("FooBarBaz")).IsEquivalentTo(["foo", "bar", "baz"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SplitAndClean_TokensBelowLengthFloor_DropsUnlessAllowedShort()
    {
        await Assert.That(Clean("ab", "abc")).IsEquivalentTo(["abc"], CollectionOrdering.Matching);
        await Assert.That(Clean("i3")).IsEquivalentTo(["i3"], CollectionOrdering.Matching);
        await Assert.That(Clean("xz")).IsEquivalentTo(["xz"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SplitAndClean_NonAscii_DropsToken()
    {
        await Assert.That(Clean("café")).IsEmpty();
    }

    [Test]
    public async Task SplitAndClean_LeadingTwoDigits_DropsButKeepsSingleLeadingDigit()
    {
        await Assert.That(Clean("30fps")).IsEmpty();
        await Assert.That(Clean("3dfoo")).IsEquivalentTo(["3dfoo"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SplitAndClean_PureNumeric_DropsToken()
    {
        await Assert.That(Clean("1337")).IsEmpty();
    }

    [Test]
    public async Task SplitAndClean_ProseStopWords_DropsButKeepsNameTokens()
    {
        using (Assert.Multiple())
        {
            await Assert.That(Clean("the", "and", "with")).IsEmpty();
            await Assert.That(Clean("git", "api")).IsEquivalentTo(["git", "api"], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task SplitAndClean_RepeatedTokensAndSplits_Deduplicates()
    {
        await Assert.That(Clean("foo", "foo")).IsEquivalentTo(["foo"], CollectionOrdering.Matching);
        await Assert.That(Clean("foo-foo")).IsEquivalentTo(["foo"], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("foo", "foo")]
    [Arguments("Foo", "foo")]
    [Arguments("i3", "i3")]
    [Arguments("ab", null)]
    [Arguments("the", null)]
    [Arguments("1337", null)]
    [Arguments("30fps", null)]
    [Arguments("café", null)]
    // DEL is inside the accepted printable range
    [Arguments("ab\u007Fc", "ab\u007Fc")]
    // other controls reject
    [Arguments("a\u0001bc", null)]
    public async Task NormalizePosting_Segment_AppliesTheIndexingFilters(string segment, string? expected)
    {
        await Assert.That(TokenCleaning.NormalizePosting(segment)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("foo")]
    [Arguments("Foo")]
    [Arguments("i3")]
    [Arguments("ab")]
    [Arguments("git")]
    [Arguments("the")]
    [Arguments("1337")]
    [Arguments("30fps")]
    [Arguments("café")]
    public async Task SplitAndClean_SinglePart_AgreesWithNormalizePosting(string segment)
    {
        var expected = TokenCleaning.NormalizePosting(segment);
        var cleaned = Clean(segment);

        if (expected is null) await Assert.That(cleaned).IsEmpty();
        else await Assert.That(cleaned).IsEquivalentTo([expected], CollectionOrdering.Matching);
    }

    private static string[] Clean(params string[] tokens) => [.. TokenCleaning.SplitAndClean(tokens)];
}
