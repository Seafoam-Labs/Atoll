using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog.Indexing;

public class PackageIndexBuilderTests
{
    [Test]
    public async Task LoadAsync_SampleFile_BuildsAllThreeIndexes()
    {
        var path = await TestData.WriteSamplePackagesAsync();

        var indexes = await PackageIndexBuilder.LoadAsync(path, CancellationToken.None);

        await AssertIndexesMatchSampleAsync(indexes);
    }

    [Test]
    public async Task BuildFromPackages_SamplePackages_ProducesTheSameIndexesAsLoadAsync()
    {
        var path = await TestData.WriteSamplePackagesAsync();
        var fromFile = await PackageIndexBuilder.LoadAsync(path, CancellationToken.None);

        var packages = SamplePackages();
        var fromPackages = PackageIndexBuilder.BuildFromPackages(packages);

        using (Assert.Multiple())
        {
            await Assert.That(fromPackages.ByNames.Keys).IsEquivalentTo(fromFile.ByNames.Keys);
            await Assert.That(fromPackages.ByProvides.Keys).IsEquivalentTo(fromFile.ByProvides.Keys);
            await Assert.That(fromPackages.ByWords.Keys).IsEquivalentTo(fromFile.ByWords.Keys);
            await AssertIndexesMatchSampleAsync(fromPackages);
        }
    }

    [Test]
    public async Task BuildFromPackages_PackageWithoutAName_IsSkipped()
    {
        var packages = new List<AurPackageMetadata>
        {
            SamplePackage("valid-pkg", "A valid package", ["valid"]),
            SamplePackage("", "Has no name", [])
        };

        var indexes = PackageIndexBuilder.BuildFromPackages(packages);

        using (Assert.Multiple())
        {
            await Assert.That(indexes.ByNames.ContainsKey("valid-pkg")).IsTrue();
            await Assert.That(indexes.ByNames).HasSingleItem();
        }
    }

    [Test]
    public async Task BuildFromPackages_RelevanceIndex_MirrorsTheNameSet()
    {
        var relevance = PackageIndexBuilder.BuildFromPackages(SamplePackages()).Relevance;

        using (Assert.Multiple())
        {
            await Assert.That(relevance.Count).IsEqualTo(3);

            for (var id = 0; id < relevance.Count; id++)
                await Assert.That(relevance.IdsByName[relevance.PackagesById[id].Name]).IsEqualTo(id);

            await Assert.That(relevance.SortedNames.Length).IsEqualTo(relevance.Count);
            await Assert.That(relevance.SortedIds.Length).IsEqualTo(relevance.Count);

            for (var i = 0; i < relevance.SortedNames.Length; i++)
            {
                await Assert.That(relevance.SortedNames[i]).IsEqualTo(relevance.PackagesById[relevance.SortedIds[i]].Name);

                if (i > 0)
                    await Assert.That(string.Compare(
                        relevance.SortedNames[i - 1], relevance.SortedNames[i],
                        StringComparison.OrdinalIgnoreCase) <= 0).IsTrue();
            }
        }
    }

    [Test]
    public async Task BuildFromPackages_NameTokenPostings_CarryOnlyNameTokens()
    {
        var indexes = PackageIndexBuilder.BuildFromPackages(SamplePackages());
        var relevance = indexes.Relevance;

        // "handheld" is a description and keyword token but no name token: ByWords unions the
        // sources and cannot attribute them, which is why ranked retrieval needs its own vocabulary.
        using (Assert.Multiple())
        {
            await Assert.That(indexes.ByWords.ContainsKey("handheld")).IsTrue();
            await Assert.That(relevance.SortedNameTokens).DoesNotContain("handheld");
            await Assert.That(await PostingsAsync(relevance, "shelly")).IsEquivalentTo([relevance.IdsByName["shelly-bin"]], CollectionOrdering.Matching);
            await Assert.That(await PostingsAsync(relevance, "kit")).IsEquivalentTo([relevance.IdsByName["portable-kit"]], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task BuildFromPackages_RepeatedName_KeepsOneIdAndTheLastPackage()
    {
        var indexes = PackageIndexBuilder.BuildFromPackages(
        [
            SamplePackage("dup", "first", []),
            SamplePackage("other", "other", []),
            SamplePackage("dup", "second", [])
        ]);

        var id = indexes.Relevance.IdsByName["dup"];

        using (Assert.Multiple())
        {
            await Assert.That(indexes.Relevance.Count).IsEqualTo(2);
            await Assert.That(indexes.Relevance.PackagesById[id]).IsSameReferenceAs(indexes.ByNames["dup"]);
            await Assert.That(indexes.Relevance.PackagesById[id].Description).IsEqualTo("second");
        }
    }

    private static async Task<int[]> PostingsAsync(RelevanceIndex relevance, string token)
    {
        var position = Array.BinarySearch(relevance.SortedNameTokens, token, StringComparer.Ordinal);
        await Assert.That(position >= 0).IsTrue().Because($"{token} is not in the name-token vocabulary");

        return relevance.TokenPostings[relevance.TokenOffsets[position]..relevance.TokenOffsets[position + 1]];
    }

    private static async Task AssertIndexesMatchSampleAsync(SearchIndexData indexes)
    {
        using (Assert.Multiple())
        {
            await Assert.That(indexes.ByNames.ContainsKey("shelly-bin")).IsTrue();
            await Assert.That(indexes.ByProvides.ContainsKey("shelly")).IsTrue();
            await Assert.That(indexes.ByProvides.ContainsKey("portable-kit")).IsTrue();
            await Assert.That(indexes.ByWords.ContainsKey("handheld")).IsTrue();
            await Assert.That(indexes.ByWords.ContainsKey("portable")).IsTrue();
            await Assert.That(indexes.ByWords.ContainsKey("i3")).IsTrue();
            await Assert.That(indexes.ByWords.ContainsKey("1337")).IsFalse();
        }
    }

    private static IEnumerable<AurPackageMetadata> SamplePackages()
    {
        yield return SamplePackage(
            "shelly-bin",
            "Shelly: A Modern Arch Package Manager (prebuilt binary)",
            ["shelly"],
            ["helper", "AUR"]);

        yield return SamplePackage(
            "portable-kit",
            "Handheld gaming toolkit 1337 i3",
            [],
            ["handheld"]);

        yield return SamplePackage(
            "portable-pro",
            "Handheld gaming emulator",
            ["portable"],
            ["emulator", "fast"]);
    }

    private static AurPackageMetadata SamplePackage(
        string name,
        string description,
        string[] provides,
        string[]? keywords = null)
    {
        return new AurPackageMetadata(
            Random.Shared.NextInt64(),
            name,
            1,
            name,
            "1.0-1",
            description,
            null,
            0,
            0.0,
            null,
            null,
            null,
            0,
            0,
            $"/cgit/{name}.git",
            [],
            [],
            [],
            [],
            provides,
            [],
            keywords ?? [],
            []);
    }
}
