using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog;

public class PackageSearchServiceTests
{
    [Test]
    public async Task FindByProvidesAndWords_SampleIndex_MatchesExpectedPackages()
    {
        var query = CreateService();

        var byProvides = query.FindByProvides(new HashSet<string>(["shelly"], StringComparer.Ordinal));
        var byWords = query.FindByWords(new HashSet<string>(["handheld", "portable"], StringComparer.Ordinal));

        var provideHit = await Assert.That(byProvides).HasSingleItem();
        await Assert.That(provideHit.Name).IsEqualTo("shelly-bin");

        await Assert.That(byWords.Length).IsEqualTo(2);
        await Assert.That(byWords[0].Name).IsEqualTo("portable-pro");
        await Assert.That(byWords[1].Name).IsEqualTo("portable-kit");
    }

    [Test]
    public async Task FindByNames_UnknownName_IsIgnored()
    {
        var query = CreateService();

        var result = query.FindByNames(new HashSet<string>(["portable-kit", "not-real"], StringComparer.Ordinal));

        var resultHit = await Assert.That(result).HasSingleItem();
        await Assert.That(resultHit.Name).IsEqualTo("portable-kit");
    }

    [Test]
    public async Task FindByNames_ExactOrdinal_RejectsNearMisses()
    {
        var query = CreateService();

        var exact = query.FindByNames(Query("shelly-bin"));
        var wrongCase = query.FindByNames(Query("Shelly-Bin", "SHELLY-BIN"));
        var nearMisses = query.FindByNames(Query("portable", "shelly", "portable-kit-extra"));

        var exactHit = await Assert.That(exact).HasSingleItem();
        await Assert.That(exactHit.Name).IsEqualTo("shelly-bin");
        await Assert.That(wrongCase).IsEmpty();
        await Assert.That(nearMisses).IsEmpty();
    }

    [Test]
    public async Task FindByWords_MissingWordOrWrongCase_ReturnsEmpty()
    {
        var query = CreateService();

        var allWords = query.FindByWords(Query("handheld", "emulator"));
        var missingWord = query.FindByWords(Query("handheld", "missing"));
        var wrongCase = query.FindByWords(Query("Handheld"));

        var allWordsHit = await Assert.That(allWords).HasSingleItem();
        await Assert.That(allWordsHit.Name).IsEqualTo("portable-pro");
        await Assert.That(missingWord).IsEmpty();
        await Assert.That(wrongCase).IsEmpty();
    }

    [Test]
    public async Task FindByWords_DefaultCap_CapsAtFiftyOrderedByVotes()
    {
        var query = CreateService(VoteRankedIndex(60));

        var results = query.FindByWords(Query("pkg"));

        await Assert.That(results.Length).IsEqualTo(50);
        await Assert.That(results[0].Name).IsEqualTo("pkg-59");
        await Assert.That(results[^1].Name).IsEqualTo("pkg-10");
    }

    [Test]
    public async Task FindByWords_ConfiguredCap_CapsAtTheConfiguredLimit()
    {
        var query = CreateService(VoteRankedIndex(60), maxRankedResults: 20);

        var results = query.FindByWords(Query("pkg"));

        await Assert.That(results.Length).IsEqualTo(20);
        await Assert.That(results[0].Name).IsEqualTo("pkg-59");
        await Assert.That(results[^1].Name).IsEqualTo("pkg-40");
    }

    [Test]
    public async Task FindByNamesAndProvides_RankedCapConfigured_StayUncapped()
    {
        // /v1/packages rows hydrate their remaining fields through by=name batches of up to 100
        // names, so the ranked cap must not be generalized to the other two modes.
        var names = Enumerable.Range(0, 60).Select(i => $"pkg-{i:00}").ToArray();
        var query = CreateService(TestData.IndexFromNames(names), maxRankedResults: 1);

        await Assert.That(query.FindByNames(Query(names)).Length).IsEqualTo(60);
        await Assert.That(query.FindByProvides(Query(names)).Length).IsEqualTo(60);
    }

    [Test]
    public async Task FindByProvides_ExactKeysAndOverlap_Deduplicates()
    {
        var query = CreateService(PackageIndexBuilder.BuildFromPackages(
        [
            TestData.Package("multi-provider", provides: ["alias-one", "alias-two"]),
            TestData.Package("explicit-provider", provides: ["alias-one"])
        ]));

        var exact = query.FindByProvides(Query("alias-one"));
        // Both keys resolve the same package through different aliases, so it appears once.
        var deduplicated = query.FindByProvides(Query("alias-one", "alias-two"));
        var substring = query.FindByProvides(Query("alias"));

        await Assert.That(SortedNames(exact)).IsEquivalentTo(["explicit-provider", "multi-provider"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(SortedNames(deduplicated)).IsEquivalentTo(["explicit-provider", "multi-provider"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(substring).IsEmpty();
    }

    [Test]
    public async Task FindByProvides_NoExplicitProvides_FallsBackToSelfName()
    {
        var query = CreateService(PackageIndexBuilder.BuildFromPackages(
        [
            TestData.Package("plain-pkg"),
            TestData.Package("explicit-provider", provides: ["alias-one"])
        ]));

        var selfNameFallback = query.FindByProvides(Query("plain-pkg"));
        // A package with explicit Provides is not indexed under its own name.
        var explicitSelfName = query.FindByProvides(Query("explicit-provider"));
        var unknown = query.FindByProvides(Query("not-real"));

        var fallbackHit = await Assert.That(selfNameFallback).HasSingleItem();
        await Assert.That(fallbackHit.Name).IsEqualTo("plain-pkg");
        await Assert.That(explicitSelfName).IsEmpty();
        await Assert.That(unknown).IsEmpty();
    }

    private static PackageSearchService CreateService(SearchIndexData? index = null, int maxRankedResults = 50)
    {
        var store = new PackageIndexStore();
        store.Replace(index ?? TestData.LoadSampleIndexes());

        return new PackageSearchService(
            new PackageSearchEngine(store),
            Options.Create(new AtollOptions { Search = new SearchOptions { MaxRankedResults = maxRankedResults } }));
    }

    /// <summary>Equal-tier names whose only ranking signal is votes, so a cap cuts a known suffix.</summary>
    private static SearchIndexData VoteRankedIndex(int count) =>
        PackageIndexBuilder.BuildFromPackages(
            [.. Enumerable.Range(0, count).Select(i => TestData.Package($"pkg-{i:00}", votes: i))]);

    private static HashSet<string> Query(params string[] values) => new(values, StringComparer.Ordinal);

    private static string[] SortedNames(IEnumerable<AurPackageMetadata> packages)
    {
        return [.. packages.Select(package => package.Name).Order(StringComparer.Ordinal)];
    }
}
