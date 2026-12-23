using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Persistence;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog.Persistence;

public class AurMetadataDeltaTests
{
    [Test]
    public async Task Compute_EmptyPrevious_TreatsTheWholeSnapshotAsUpserts()
    {
        var snapshot = new[] { Meta("a"), Meta("b"), Meta("c") };

        var delta = AurMetadataDelta.Compute(Previous(), snapshot);

        using (Assert.Multiple())
        {
            await Assert.That(delta.Upserts).IsEquivalentTo(snapshot, CollectionOrdering.Matching);
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(delta.Unchanged).IsEqualTo(0);
            await Assert.That(delta.IsEmpty).IsFalse();
        }
    }

    [Test]
    public async Task Compute_UnchangedSnapshot_IsEmpty()
    {
        // The two snapshots are separately constructed, so this only reads as unchanged when the
        // comparison is structural rather than reference based.
        var persisted = new[] { Meta("a"), Meta("b") };

        var delta = AurMetadataDelta.Compute(Previous(persisted), [Meta("a"), Meta("b")]);

        using (Assert.Multiple())
        {
            await Assert.That(delta.IsEmpty).IsTrue();
            await Assert.That(delta.Upserts).IsEmpty();
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(delta.Unchanged).IsEqualTo(2);
        }
    }

    [Test]
    public async Task Compute_EmptySnapshot_RemovesEveryPersistedName()
    {
        var previous = new[] { Meta("a"), Meta("b") };

        var delta = AurMetadataDelta.Compute(Previous(previous), []);

        using (Assert.Multiple())
        {
            await Assert.That(delta.Upserts).IsEmpty();
            await Assert.That(delta.Removals.Order(StringComparer.Ordinal)).IsEquivalentTo(["a", "b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(delta.Unchanged).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Compute_ChangedScalar_ProducesOneUpsertAndLeavesTheRestUntouched()
    {
        var persisted = Meta("a");
        var changed = Meta("b") with { Version = "2.0-1", NumVotes = 9 };

        var delta = AurMetadataDelta.Compute(Previous(persisted, Meta("b")), [Meta("a"), changed]);

        using (Assert.Multiple())
        {
            await Assert.That(delta.Upserts).IsEquivalentTo([changed], CollectionOrdering.Matching);
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(delta.Unchanged).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(nameof(AurPackageMetadata.Depends))]
    [Arguments(nameof(AurPackageMetadata.MakeDepends))]
    [Arguments(nameof(AurPackageMetadata.OptDepends))]
    [Arguments(nameof(AurPackageMetadata.Conflicts))]
    [Arguments(nameof(AurPackageMetadata.Provides))]
    [Arguments(nameof(AurPackageMetadata.License))]
    [Arguments(nameof(AurPackageMetadata.Keywords))]
    [Arguments(nameof(AurPackageMetadata.CoMaintainers))]
    [Arguments(nameof(AurPackageMetadata.CheckDepends))]
    [Arguments(nameof(AurPackageMetadata.Groups))]
    [Arguments(nameof(AurPackageMetadata.Replaces))]
    public async Task Compute_ChangedCollectionField_ProducesOneUpsert(string field)
    {
        var persisted = Meta("a");
        var changed = WithCollection(Meta("a"), field, ["extra"]);

        var delta = AurMetadataDelta.Compute(Previous(persisted), [changed]);

        using (Assert.Multiple())
        {
            await Assert.That(delta.Upserts).IsEquivalentTo([changed], CollectionOrdering.Matching);
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(delta.Unchanged).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Compute_AddedName_ProducesOneUpsert()
    {
        var delta = AurMetadataDelta.Compute(Previous(Meta("a")), [Meta("a"), Meta("b")]);

        using (Assert.Multiple())
        {
            var added = await Assert.That(delta.Upserts).HasSingleItem();
            await Assert.That(added.Name).IsEqualTo("b");
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(delta.Unchanged).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Compute_VanishedName_ProducesOneRemoval()
    {
        var delta = AurMetadataDelta.Compute(Previous(Meta("a"), Meta("b")), [Meta("a")]);

        using (Assert.Multiple())
        {
            await Assert.That(delta.Upserts).IsEmpty();
            await Assert.That(delta.Removals).IsEquivalentTo(["b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(delta.Unchanged).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Compute_PopularityOnlyChange_IsClassifiedAsChanged()
    {
        // Upstream rescales popularity across the corpus without touching LastModified, so a
        // LastModified gate would miss it and the persisted copy would rank on stale numbers.
        var persisted = Meta("a") with { Popularity = 12.5, LastModified = 1700000000 };

        var delta = AurMetadataDelta.Compute(
            Previous(persisted),
            [Meta("a") with { Popularity = 10.84, LastModified = 1700000000 }]);

        var upsert = await Assert.That(delta.Upserts).HasSingleItem();

        using (Assert.Multiple())
        {
            await Assert.That(upsert.Popularity).IsEqualTo(10.84);
            await Assert.That(upsert.LastModified).IsEqualTo(persisted.LastModified);
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(delta.Unchanged).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Compute_SameNameResubmittedUnderANewId_ProducesOneUpsertCarryingTheNewId()
    {
        // Upstream deletes and resubmits a package inside one window; name keying replaces the
        // document wholesale rather than reading as an add/remove pair.
        var persisted = Meta("a", id: 100);

        var delta = AurMetadataDelta.Compute(Previous(persisted), [Meta("a", id: 900)]);

        var upsert = await Assert.That(delta.Upserts).HasSingleItem();
        using (Assert.Multiple())
        {
            await Assert.That(delta.Removals).IsEmpty();
            await Assert.That(upsert.Id).IsEqualTo(900);
            await Assert.That(upsert.Name).IsEqualTo("a");
        }
    }

    [Test]
    public async Task Compute_RepeatedNameInTheSnapshot_KeepsTheLastEntry()
    {
        var first = Meta("a") with { Version = "1.0-1" };
        var last = Meta("a") with { Version = "2.0-1" };

        var delta = AurMetadataDelta.Compute(Previous(first), [first, last]);

        using (Assert.Multiple())
        {
            // Two upserts for one id in an unordered bulk write would have no defined winner.
            var repeated = await Assert.That(delta.Upserts).HasSingleItem();
            await Assert.That(repeated.Version).IsEqualTo("2.0-1");
            await Assert.That(delta.Unchanged).IsEqualTo(0);
        }
    }

    private static AurPackageMetadata Meta(string name, long id = 1)
    {
        return new AurPackageMetadata(
            id, name, id, name, "1.0-1",
            "sample metadata", null, 0, 0.5, null,
            null, null, 0, 0,
            "", [], [], [],
            [], [], [],
            [], []);
    }

    private static Dictionary<string, AurPackageMetadata> Previous(params AurPackageMetadata[] packages)
    {
        return packages.ToDictionary(p => p.Name, StringComparer.Ordinal);
    }

    private static AurPackageMetadata WithCollection(
        AurPackageMetadata package, string field, IReadOnlyList<string> values)
    {
        return field switch
        {
            nameof(AurPackageMetadata.Depends) => package with { Depends = values },
            nameof(AurPackageMetadata.MakeDepends) => package with { MakeDepends = values },
            nameof(AurPackageMetadata.OptDepends) => package with { OptDepends = values },
            nameof(AurPackageMetadata.Conflicts) => package with { Conflicts = values },
            nameof(AurPackageMetadata.Provides) => package with { Provides = values },
            nameof(AurPackageMetadata.License) => package with { License = values },
            nameof(AurPackageMetadata.Keywords) => package with { Keywords = values },
            nameof(AurPackageMetadata.CoMaintainers) => package with { CoMaintainers = values },
            nameof(AurPackageMetadata.CheckDepends) => package with { CheckDepends = values },
            nameof(AurPackageMetadata.Groups) => package with { Groups = values },
            nameof(AurPackageMetadata.Replaces) => package with { Replaces = values },
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Not a collection field.")
        };
    }
}
