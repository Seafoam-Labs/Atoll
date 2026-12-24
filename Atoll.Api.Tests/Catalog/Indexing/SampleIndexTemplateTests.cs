using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog.Indexing;

public class SampleIndexTemplateTests
{
    [Test]
    public async Task LoadSampleIndexes_RepeatedAndConcurrentCalls_ShareOneTemplate()
    {
        var first = TestData.LoadSampleIndexes();
        var second = TestData.LoadSampleIndexes();
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(TestData.LoadSampleIndexes)));

        using (Assert.Multiple())
        {
            await Assert.That(second).IsSameReferenceAs(first);
            foreach (var index in concurrent)
                await Assert.That(index).IsSameReferenceAs(first);
            await Assert.That(first.ByNames.Count).IsEqualTo(3);
        }
    }

    [Test]
    public async Task LoadSampleIndexes_MatchesAFreshParse()
    {
        var cached = TestData.LoadSampleIndexes();
        var fresh = TestData.ParseSampleIndexesFresh();

        using (Assert.Multiple())
        {
            await Assert.That(cached).IsNotSameReferenceAs(fresh);
            await Assert.That(Sorted(cached.ByNames.Keys)).IsEquivalentTo(Sorted(fresh.ByNames.Keys), CollectionOrdering.Matching);
            foreach (var name in Sorted(cached.ByNames.Keys))
            {
                var expected = fresh.ByNames[name];
                var actual = cached.ByNames[name];
                await Assert.That(actual.Name).IsEqualTo(expected.Name);
                await Assert.That(actual.PackageBase).IsEqualTo(expected.PackageBase);
                await Assert.That(actual.Description).IsEqualTo(expected.Description);
                await Assert.That(actual.NumVotes).IsEqualTo(expected.NumVotes);
                await Assert.That(Sorted(actual.Provides)).IsEquivalentTo(Sorted(expected.Provides), CollectionOrdering.Matching);
                await Assert.That(Sorted(actual.Keywords)).IsEquivalentTo(Sorted(expected.Keywords), CollectionOrdering.Matching);
            }

            await Assert.That(Sorted(cached.ByProvides.Keys)).IsEquivalentTo(Sorted(fresh.ByProvides.Keys), CollectionOrdering.Matching);
            foreach (var key in Sorted(cached.ByProvides.Keys))
                await Assert.That(Sorted(cached.ByProvides[key])).IsEquivalentTo(Sorted(fresh.ByProvides[key]), CollectionOrdering.Matching);

            await Assert.That(Sorted(cached.ByWords.Keys)).IsEquivalentTo(Sorted(fresh.ByWords.Keys), CollectionOrdering.Matching);
            foreach (var key in Sorted(cached.ByWords.Keys))
                await Assert.That(Sorted(cached.ByWords[key])).IsEquivalentTo(Sorted(fresh.ByWords[key]), CollectionOrdering.Matching);

            await Assert.That(cached.Relevance.SortedNames).IsEquivalentTo(fresh.Relevance.SortedNames, CollectionOrdering.Matching);
            await Assert.That(cached.Relevance.SortedNameTokens).IsEquivalentTo(fresh.Relevance.SortedNameTokens, CollectionOrdering.Matching);
            await Assert.That(cached.Relevance.TokenOffsets).IsEquivalentTo(fresh.Relevance.TokenOffsets, CollectionOrdering.Matching);
            await Assert.That(cached.Relevance.TokenPostings).IsEquivalentTo(fresh.Relevance.TokenPostings, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task LoadSampleIndexes_StoreReplacement_DoesNotMutateSharedTemplate()
    {
        var template = TestData.LoadSampleIndexes();
        var custom = TestData.IndexFromNames(["custom-only"]);
        var first = new PackageIndexStore();
        var second = new PackageIndexStore();

        first.Replace(template);
        second.Replace(template);
        first.Replace(custom);

        using (Assert.Multiple())
        {
            await Assert.That(template.ByNames.Count).IsEqualTo(3);
            await Assert.That(template.ByNames.ContainsKey("shelly-bin")).IsTrue();
            await Assert.That(template.ByNames.ContainsKey("custom-only")).IsFalse();
            await Assert.That(second.Current).IsSameReferenceAs(template);
            await Assert.That(first.Current).IsSameReferenceAs(custom);
        }

        first.Replace(TestData.LoadSampleIndexes());

        using (Assert.Multiple())
        {
            await Assert.That(first.Current).IsSameReferenceAs(template);
            await Assert.That(second.Current).IsSameReferenceAs(template);
        }
    }

    [Test]
    public async Task ApiTestFactory_CustomIndex_DoesNotLeakIntoTheSharedTemplate()
    {
        var custom = TestData.IndexFromNames(["custom-only"]);
        await using var factory = new ApiTestFactory { Index = custom };

        var store = factory.Services.GetRequiredService<PackageIndexStore>();

        using (Assert.Multiple())
        {
            await Assert.That(store.Current).IsSameReferenceAs(custom);
            await Assert.That(TestData.LoadSampleIndexes().ByNames.Count).IsEqualTo(3);
            await Assert.That(TestData.LoadSampleIndexes().ByNames.ContainsKey("custom-only")).IsFalse();
        }
    }

    private static string[] Sorted(IEnumerable<string> values)
    {
        return [.. values.Order(StringComparer.Ordinal)];
    }
}
