using Atoll.Api.Services.Catalog;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog;

public class PackageQueryTests
{
    [Test]
    [Arguments("Name", By.Name)]
    [Arguments("Provides", By.Provides)]
    [Arguments("Words", By.Words)]
    [Arguments("name", By.Name)]
    [Arguments("PROVIDES", By.Provides)]
    [Arguments("words", By.Words)]
    public async Task ByQuery_ValidValue_ParsesSuccessfully(string input, By expected)
    {
        var parsed = ByQuery.TryParse(input, out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.By).IsEqualTo(expected);
    }

    [Test]
    public async Task ByQuery_InvalidValue_ReturnsFalse()
    {
        var parsed = ByQuery.TryParse("Invalid", out var result);

        await Assert.That(parsed).IsFalse();
        await Assert.That(result.By).IsEqualTo(default);
    }

    [Test]
    public async Task ByQuery_NullSource_ReturnsFalse()
    {
        var parsed = ByQuery.TryParse(null, out var result);

        await Assert.That(parsed).IsFalse();
        await Assert.That(result.By).IsEqualTo(default);
    }

    [Test]
    public async Task ByQuery_EmptyStringSource_ReturnsFalse()
    {
        var parsed = ByQuery.TryParse(string.Empty, out var result);

        await Assert.That(parsed).IsFalse();
        await Assert.That(result.By).IsEqualTo(default);
    }

    [Test]
    public async Task ByQuery_WhitespaceSource_ReturnsFalse()
    {
        var parsed = ByQuery.TryParse("   ", out var result);

        await Assert.That(parsed).IsFalse();
        await Assert.That(result.By).IsEqualTo(default);
    }

    // The binder comma-joins repeated ?by= values and Enum.TryParse ORs comma-separated names:
    // Name is 0, so "name,words" collapses to Words and "provides,words" is an undefined pair.
    [Test]
    [Arguments("name,words", By.Words)]
    [Arguments("provides,words", (By)3)]
    public async Task ByQuery_CommaJoinedValues_ParseAsFlagCombinations(string input, By expected)
    {
        var parsed = ByQuery.TryParse(input, out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.By).IsEqualTo(expected);
    }

    [Test]
    public async Task By_Relevance_IsExplicitlyFourLeavingThreeUndefined()
    {
        await Assert.That((int)By.Relevance).IsEqualTo(4);
        await Assert.That(Enum.IsDefined(typeof(By), 3)).IsFalse();
    }

    [Test]
    [Arguments("Relevance")]
    [Arguments("relevance")]
    [Arguments("RELEVANCE")]
    public async Task ByQuery_RelevanceInAnyCasing_ParsesAsRelevance(string input)
    {
        var parsed = ByQuery.TryParse(input, out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.By).IsEqualTo(By.Relevance);
    }

    [Test]
    public async Task SearchQuery_CommaSeparatedNames_SplitByComma()
    {
        var parsed = SearchQuery.TryParse("shelly,portable,portable", out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.Query.Length).IsEqualTo(3);
        await Assert.That(result.Query[0]).IsEqualTo("shelly");
        await Assert.That(result.Query[1]).IsEqualTo("portable");
        await Assert.That(result.Query[2]).IsEqualTo("portable");
    }

    [Test]
    public async Task SearchQuery_SourceWithCommas_RawSurvivesTheSplit()
    {
        var parsed = SearchQuery.TryParse("vim editor,gui", out var result);

        await Assert.That(parsed).IsTrue();
        using (Assert.Multiple())
        {
            await Assert.That(result.Raw).IsEqualTo("vim editor,gui");
            await Assert.That(result.Query).IsEquivalentTo(["vim editor", "gui"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task SearchQuery_Spaces_AreNotSeparators()
    {
        var parsed = SearchQuery.TryParse("vim editor", out var result);

        await Assert.That(parsed).IsTrue();
        var onlyTerm = await Assert.That(result.Query).HasSingleItem();
        await Assert.That(onlyTerm).IsEqualTo("vim editor");
    }

    [Test]
    public async Task SearchQuery_PaddedAndEmptySegments_TrimmedAndDropped()
    {
        var parsed = SearchQuery.TryParse(" shelly , ,portable,, ", out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.Query).IsEquivalentTo(["shelly", "portable"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public async Task SearchQuery_EmptyOrWhitespaceSource_ProducesNoParts(string source)
    {
        var parsed = SearchQuery.TryParse(source, out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.Query).IsEmpty();
    }
}
