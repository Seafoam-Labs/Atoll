using Atoll.Api.Services.Sync.Bulk;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Sync.Bulk;

public class BulkSeedPlanTests
{
    [Test]
    public async Task BuildPkgBaseTargets_SplitPackages_MapToSingleBaseKey()
    {
        // Split packages: two pkgnames share one pkgbase branch.
        var targets = BulkSeedPlan.BuildPkgBaseTargets(["libfoo", "libfoo-devel"], _ => "foo");

        using (Assert.Multiple())
        {
            await Assert.That(targets.Keys).IsEquivalentTo(new[] { "foo" });
            await Assert.That(targets["foo"]).IsEquivalentTo(new[] { "libfoo", "libfoo-devel" });
        }
    }

    [Test]
    public async Task BuildPkgBaseTargets_MultiplePkgNamesPerBase_DeduplicatesToSingleEntry()
    {
        var targets = BulkSeedPlan.BuildPkgBaseTargets(
            ["libfoo", "libfoo-devel", "shelly", "libfoo-docs"],
            name => name.StartsWith("libfoo", StringComparison.Ordinal) ? "foo" : name);

        using (Assert.Multiple())
        {
            await Assert.That(targets.Keys).IsEquivalentTo(new[] { "foo", "shelly" });
            await Assert.That(targets["foo"]).IsEquivalentTo(new[] { "libfoo", "libfoo-devel", "libfoo-docs" });
            await Assert.That(targets["shelly"]).IsEquivalentTo(new[] { "shelly" });
        }
    }

    [Test]
    public async Task BuildPkgBaseTargets_EmptyResolverResult_FallsBackToPkgName()
    {
        // Cold start / stale snapshot: empty pkgbase means non-split, use pkgname.
        var targets = BulkSeedPlan.BuildPkgBaseTargets(["shelly", "other"], _ => "");

        using (Assert.Multiple())
        {
            await Assert.That(targets.Keys).IsEquivalentTo(new[] { "shelly", "other" });
            await Assert.That(targets["shelly"]).IsEquivalentTo(new[] { "shelly" });
        }
    }

    [Test]
    public async Task BuildPkgBaseTargets_NamesWithinOneBase_KeepInputOrder()
    {
        var targets = BulkSeedPlan.BuildPkgBaseTargets(["zeta", "alpha", "beta"], _ => "shared");

        await Assert.That(targets["shared"]).IsEquivalentTo(["zeta", "alpha", "beta"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task BuildPkgBaseTargets_EmptyNames_AreSkipped()
    {
        var targets = BulkSeedPlan.BuildPkgBaseTargets(["", "shelly", ""], name => name);

        using (Assert.Multiple())
        {
            await Assert.That(targets.Keys).IsEquivalentTo(new[] { "shelly" });
            await Assert.That(targets["shelly"]).IsEquivalentTo(new[] { "shelly" });
        }
    }

    [Test]
    public async Task ChunkBy_NonDivisibleSource_SplitsIntoExpectedSizes()
    {
        var batch = BulkSeedPlan.ChunkBy([.. Enumerable.Range(0, 7)], 3).ToList();

        using (Assert.Multiple())
        {
            await Assert.That(batch.Count).IsEqualTo(3);
            await Assert.That(batch[0]).IsEquivalentTo([0, 1, 2], CollectionOrdering.Matching);
            await Assert.That(batch[1]).IsEquivalentTo([3, 4, 5], CollectionOrdering.Matching);
            await Assert.That(batch[2]).IsEquivalentTo([6], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task ChunkBy_EmptySource_YieldsNothing()
    {
        var batch = BulkSeedPlan.ChunkBy(Array.Empty<int>(), 10).ToList();

        await Assert.That(batch).IsEmpty();
    }

    [Test]
    public async Task ChunkBy_BatchLargerThanSource_ReturnsSingleFullSlice()
    {
        var batch = BulkSeedPlan.ChunkBy([1, 2], 100).ToList();

        using (Assert.Multiple())
        {
            var onlyBatch = await Assert.That(batch).HasSingleItem();
            await Assert.That(onlyBatch).IsEquivalentTo([1, 2], CollectionOrdering.Matching);
        }
    }

    [Test]
    public void ChunkBy_NonPositiveSize_Throws()
    {
        using (Assert.Multiple())
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = BulkSeedPlan.ChunkBy([1], 0).ToList());
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = BulkSeedPlan.ChunkBy([1], -1).ToList());
        }
    }
}
