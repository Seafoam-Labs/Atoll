using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog;

public class PackageSearchEngineTests
{
    [Test]
    public async Task Hydrate_CallerOrderWithUnknownName_KeepsOrderAndSkipsUnknown()
    {
        var (engine, snapshot) = CreateEngine();

        var result = engine.Hydrate(snapshot, ["portable-pro", "not-real", "shelly-bin"]);

        await Assert.That(Names(result)).IsEquivalentTo(["portable-pro", "shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task FindByName_OrdinalComparison_MatchesOnlyTheExactName()
    {
        var (engine, snapshot) = CreateEngine();

        await Assert.That(engine.FindByName(snapshot, "shelly-bin")?.Name).IsEqualTo("shelly-bin");
        await Assert.That(engine.FindByName(snapshot, "Shelly-Bin")).IsNull();
        await Assert.That(engine.FindByName(snapshot, "not-real")).IsNull();
    }

    [Test]
    public async Task MatchProvides_OverlappingPostings_UnionsAndDeduplicates()
    {
        var engine = new PackageSearchEngine(new PackageIndexStore());
        var snapshot = PackageIndexBuilder.BuildFromPackages(
        [
            TestData.Package("multi-provider", provides: ["alias-one", "alias-two"]),
            TestData.Package("explicit-provider", provides: ["alias-one"])
        ]);

        var matched = engine.MatchProvides(snapshot, Query("alias-one", "alias-two"));

        await Assert.That(Sorted(matched)).IsEquivalentTo(["explicit-provider", "multi-provider"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(engine.MatchProvides(snapshot, Query("alias"))).IsEmpty();
    }

    [Test]
    public async Task MatchWords_EmptyTermSetOrMissingTerm_ReturnsNull()
    {
        var (engine, snapshot) = CreateEngine();

        await Assert.That(engine.MatchWords(snapshot, Query())).IsNull();
        await Assert.That(engine.MatchWords(snapshot, Query("handheld", "missing"))).IsNull();

        var intersection = engine.MatchWords(snapshot, Query("handheld", "emulator"));

        await Assert.That(intersection).IsNotNull();
        await Assert.That(Sorted(intersection)).IsEquivalentTo(["portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task All_Snapshot_EnumeratesTheNameDictionary()
    {
        var (engine, snapshot) = CreateEngine();

        await Assert.That(engine.All(snapshot)).IsEquivalentTo(snapshot.ByNames.Values, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Capture_AfterGenerationSwap_AnswersTheCapturedGeneration()
    {
        var store = new PackageIndexStore();
        store.Replace(TestData.LoadSampleIndexes());
        var engine = new PackageSearchEngine(store);
        var captured = engine.Capture();

        store.Replace(TestData.IndexFromNames(["next-generation"]));

        using (Assert.Multiple())
        {
            await Assert.That(engine.FindByName(captured, "shelly-bin")?.Name).IsEqualTo("shelly-bin");
            await Assert.That(engine.FindByName(captured, "next-generation")).IsNull();
            var hydrated = await Assert.That(engine.Hydrate(captured, ["portable-kit"])).HasSingleItem();
            await Assert.That(hydrated.Name).IsEqualTo("portable-kit");
            await Assert.That(Names(engine.All(engine.Capture()))).IsEquivalentTo(["next-generation"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    private static (PackageSearchEngine Engine, SearchIndexData Snapshot) CreateEngine()
    {
        var store = new PackageIndexStore();
        store.Replace(TestData.LoadSampleIndexes());
        var engine = new PackageSearchEngine(store);
        return (engine, engine.Capture());
    }

    private static HashSet<string> Query(params string[] values) => new(values, StringComparer.Ordinal);

    private static string[] Names(IEnumerable<AurPackageMetadata> packages) =>
        [.. packages.Select(package => package.Name)];

    private static string[] Sorted(IEnumerable<string> names) => [.. names.Order(StringComparer.Ordinal)];
}
