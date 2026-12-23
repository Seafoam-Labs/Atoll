using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Persistence;

namespace Atoll.Api.Tests.Catalog.Persistence;

public abstract class AurMetadataRepositoryContract
{
    private protected abstract IAurMetadataRepository CreateRepository();

    [Test]
    public async Task LoadAsync_EmptyRepository_ReturnsEmptyAndZeroCount()
    {
        var repo = CreateRepository();

        var count = await repo.CountAsync(CancellationToken.None);
        var loaded = await repo.LoadAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(count).IsEqualTo(0);
            await Assert.That(loaded).IsEmpty();
        }
    }

    [Test]
    public async Task SyncAsync_FullSnapshot_RoundTripsThroughLoadAsync()
    {
        var repo = CreateRepository();

        var packages = SamplePackages().ToList();
        await repo.SyncAsync(FullSync(packages), CancellationToken.None);

        var loaded = await repo.LoadAsync(CancellationToken.None);
        var count = await repo.CountAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(count).IsEqualTo(packages.Count);
            await Assert.That(loaded.Count).IsEqualTo(packages.Count);
            await Assert.That(loaded.Select(p => p.Name).Order(StringComparer.Ordinal)).IsEquivalentTo(packages.Select(p => p.Name).Order(StringComparer.Ordinal));
        }
    }

    [Test]
    public async Task SyncAsync_MixedDelta_UpsertsInsertsRemovesAndKeepsUntouched()
    {
        var repo = CreateRepository();

        var unchanged = NewMeta(1001, "shelly-bin", "shelly");
        var changed = NewMeta(1002, "portable-kit", "portable");
        var vanished = NewMeta(1003, "portable-pro", "portable-pro");
        await repo.SyncAsync(FullSync([unchanged, changed, vanished]), CancellationToken.None);

        var next = new[]
        {
            unchanged,
            changed with { Version = "1.1-1", NumVotes = 7 },
            NewMeta(1004, "portable-next", "portable-next")
        };
        var delta = AurMetadataDelta.Compute(
            ToDictionary([unchanged, changed, vanished]), next);

        await repo.SyncAsync(delta, CancellationToken.None);
        var loaded = await repo.LoadAsync(CancellationToken.None);
        var count = await repo.CountAsync(CancellationToken.None);
        var byName = loaded.ToDictionary(p => p.Name, StringComparer.Ordinal);

        using (Assert.Multiple())
        {
            await Assert.That(count).IsEqualTo(3);
            await Assert.That(byName.ContainsKey(vanished.Name)).IsFalse();
            await Assert.That(byName[unchanged.Name]).IsEqualTo(unchanged);
            await Assert.That(byName[changed.Name].Version).IsEqualTo("1.1-1");
            await Assert.That(byName[changed.Name].NumVotes).IsEqualTo(7);
            await Assert.That(byName.ContainsKey("portable-next")).IsTrue();
        }
    }

    [Test]
    public async Task SyncAsync_EmptyDelta_ChangesNothing()
    {
        var repo = CreateRepository();

        var packages = SamplePackages().ToList();
        await repo.SyncAsync(FullSync(packages), CancellationToken.None);
        var before = await repo.LoadAsync(CancellationToken.None);

        await repo.SyncAsync(AurMetadataDelta.Compute(ToDictionary(packages), packages), CancellationToken.None);
        var after = await repo.LoadAsync(CancellationToken.None);
        var count = await repo.CountAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(count).IsEqualTo(packages.Count);
            await Assert.That(after).IsEquivalentTo(before);
        }
    }

    [Test]
    public async Task SyncAsync_RepeatedWithSameSnapshot_KeepsOneDocumentPerName()
    {
        var repo = CreateRepository();

        var packages = SamplePackages().ToList();
        await repo.SyncAsync(FullSync(packages), CancellationToken.None);
        await repo.SyncAsync(AurMetadataDelta.Compute(ToDictionary(packages), packages), CancellationToken.None);
        await repo.SyncAsync(FullSync(packages), CancellationToken.None);

        var loaded = await repo.LoadAsync(CancellationToken.None);
        var count = await repo.CountAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(count).IsEqualTo(packages.Count);
            await Assert.That(loaded.Count).IsEqualTo(packages.Count);
            await Assert.That(loaded.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count()).IsEqualTo(loaded.Count);
        }
    }

    [Test]
    public async Task SyncAsync_PreservesAllFields()
    {
        var repo = CreateRepository();

        var original = new AurPackageMetadata(
            4242,
            "ghost-bin",
            99,
            "ghost",
            "9.9.9-9",
            "A test package",
            "https://example.test",
            42,
            1.5,
            1700000000,
            "alice",
            "bob",
            1600000000,
            1700000001,
            "/cgit/ghost.git",
            ["dep1", "dep2"],
            ["make1"],
            ["opt1"],
            ["conflict1"],
            ["provided"],
            ["MIT"],
            ["kw1", "kw2"],
            ["bob", "alice"])
        {
            CheckDepends = ["check1"],
            Groups = ["group1"],
            Replaces = ["old-ghost"]
        };

        await repo.SyncAsync(FullSync([original]), CancellationToken.None);
        var loaded = await repo.LoadAsync(CancellationToken.None);

        var pkg = await Assert.That(loaded).HasSingleItem();

        using (Assert.Multiple())
        {
            await Assert.That(pkg.Id).IsEqualTo(original.Id);
            await Assert.That(pkg.Name).IsEqualTo(original.Name);
            await Assert.That(pkg.PackageBaseId).IsEqualTo(original.PackageBaseId);
            await Assert.That(pkg.PackageBase).IsEqualTo(original.PackageBase);
            await Assert.That(pkg.Version).IsEqualTo(original.Version);
            await Assert.That(pkg.Description).IsEqualTo(original.Description);
            await Assert.That(pkg.Url).IsEqualTo(original.Url);
            await Assert.That(pkg.NumVotes).IsEqualTo(original.NumVotes);
            await Assert.That(pkg.Popularity).IsEqualTo(original.Popularity);
            await Assert.That(pkg.OutOfDate).IsEqualTo(original.OutOfDate);
            await Assert.That(pkg.Maintainer).IsEqualTo(original.Maintainer);
            await Assert.That(pkg.Submitter).IsEqualTo(original.Submitter);
            await Assert.That(pkg.FirstSubmitted).IsEqualTo(original.FirstSubmitted);
            await Assert.That(pkg.LastModified).IsEqualTo(original.LastModified);
            await Assert.That(pkg.UrlPath).IsEqualTo(original.UrlPath);
            await Assert.That(pkg.Depends).IsEquivalentTo(original.Depends);
            await Assert.That(pkg.MakeDepends).IsEquivalentTo(original.MakeDepends);
            await Assert.That(pkg.OptDepends).IsEquivalentTo(original.OptDepends);
            await Assert.That(pkg.Conflicts).IsEquivalentTo(original.Conflicts);
            await Assert.That(pkg.Provides).IsEquivalentTo(original.Provides);
            await Assert.That(pkg.License).IsEquivalentTo(original.License);
            await Assert.That(pkg.Keywords).IsEquivalentTo(original.Keywords);
            await Assert.That(pkg.CoMaintainers).IsEquivalentTo(original.CoMaintainers);
            await Assert.That(pkg.CheckDepends).IsEquivalentTo(original.CheckDepends);
            await Assert.That(pkg.Groups).IsEquivalentTo(original.Groups);
            await Assert.That(pkg.Replaces).IsEquivalentTo(original.Replaces);
        }
    }

    [Test]
    public async Task DeleteAsync_RemovesEverything()
    {
        var repo = CreateRepository();

        await repo.SyncAsync(FullSync(SamplePackages()), CancellationToken.None);
        await Assert.That(await repo.CountAsync(CancellationToken.None) > 0).IsTrue();

        await repo.DeleteAsync(CancellationToken.None);

        var count = await repo.CountAsync(CancellationToken.None);
        var loaded = await repo.LoadAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(count).IsEqualTo(0);
            await Assert.That(loaded).IsEmpty();
        }
    }

    private protected static AurMetadataDelta FullSync(IEnumerable<AurPackageMetadata> packages)
    {
        return AurMetadataDelta.Compute(new Dictionary<string, AurPackageMetadata>(StringComparer.Ordinal), packages);
    }

    private static Dictionary<string, AurPackageMetadata> ToDictionary(IEnumerable<AurPackageMetadata> packages)
    {
        return packages.ToDictionary(p => p.Name, StringComparer.Ordinal);
    }

    private protected static IEnumerable<AurPackageMetadata> SamplePackages()
    {
        yield return NewMeta(1001, "shelly-bin", "shelly");
        yield return NewMeta(1002, "portable-kit", "portable");
        yield return NewMeta(1003, "portable-pro", "portable-pro");
    }

    private static AurPackageMetadata NewMeta(long id, string name, string packageBase)
    {
        return new AurPackageMetadata(
            id, name, id, packageBase, "1.0-1",
            "sample metadata", null, 0, 0, null,
            null, null, 0, 0,
            "", [], [], [],
            [], [], [],
            ["sample"], []);
    }
}
