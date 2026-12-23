using Atoll.Api.Services.Security;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Sync.Direct;
using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Sync.Direct;

public class DirectPackageSeederTests
{
    private static readonly IReadOnlyDictionary<string, byte[]> BaseFiles =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=demo\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = demo\n"
        }.AsByteFiles();

    private sealed class FakeAurPackageSource : IAurPackageSource
    {
        public List<string> FetchedBases { get; } = [];

        public Task<IReadOnlyDictionary<string, byte[]>> FetchFilesAsync(
            string packageBase, CancellationToken ct = default)
        {
            FetchedBases.Add(packageBase);
            return Task.FromResult(BaseFiles);
        }
    }

    private static AurPackageMetadata SampleMetadata(string name, string packageBase)
    {
        return new AurPackageMetadata(
            0, name, 0, packageBase,
            "1.0", "sample", null,
            0, 0, null,
            null, null,
            0, 0, "",
            [], [], [],
            [], [], [],
            [], []);
    }

    private static (DirectPackageSeeder Seeder, FakeAurPackageSource Source, InMemoryPackageRepository Repo) CreateSeeder(
        PackageIndexStore? store = null)
    {
        var repo = new InMemoryPackageRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 }
        });
        var security = new InMemoryPackageSecurityRepository();
        var cache = new GitRepositoryCache(repo, security, options, NullLogger<GitRepositoryCache>.Instance);
        var indexStore = store ?? new PackageIndexStore();
        var service = new PackageService(repo, options, security, new PkgBuildSecurityScanner(), cache, TestHybridCache.New(), indexStore);
        var source = new FakeAurPackageSource();
        var seeder = new DirectPackageSeeder(repo, indexStore, source, service);
        return (seeder, source, repo);
    }

    [Test]
    public async Task SeedAsync_SplitPackage_FetchesResolvedPkgBaseAndPersistsFiles()
    {
        // Split packages have pkgname != pkgbase; the clone source must see the base.
        var store = new PackageIndexStore();
        store.Replace(PackageIndexBuilder.BuildFromPackages([
            SampleMetadata("libfoo", "foo"),
            SampleMetadata("libfoo-devel", "foo")
        ]));
        var (seeder, source, repo) = CreateSeeder(store);

        await seeder.SeedAsync("libfoo", TestContext.Current!.Execution.CancellationToken);

        var persisted = await repo.GetRevisionAsync("libfoo", (await repo.GetHeadAsync("libfoo", TestContext.Current!.Execution.CancellationToken))!.HeadRevisionId, TestContext.Current!.Execution.CancellationToken);
        using (Assert.Multiple())
        {
            await Assert.That(source.FetchedBases).IsEquivalentTo(["foo"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(persisted!.Files.Keys).IsEquivalentTo(BaseFiles.Keys);
        }
    }

    [Test]
    public async Task SeedAsync_ExistingPackage_ThrowsConflictWithoutFetching()
    {
        var (seeder, source, repo) = CreateSeeder();

        await seeder.SeedAsync("shelly", TestContext.Current!.Execution.CancellationToken);
        await Assert.ThrowsExactlyAsync<PackageConflictException>(async () => await seeder.SeedAsync("shelly", TestContext.Current!.Execution.CancellationToken));
        var packageCount = await repo.CountAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(source.FetchedBases).IsEquivalentTo(["shelly"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(packageCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ResolvePackageBase_SplitPackage_ReturnsPkgBaseNotPkgName()
    {
        // Split packages (e.g. "libfoo" / "libfoo-devel" under base "foo") have
        // pkgname != pkgbase; AUR Git URLs are keyed by pkgbase.
        var store = new PackageIndexStore();
        store.Replace(PackageIndexBuilder.BuildFromPackages([
            SampleMetadata("libfoo", "foo"),
            SampleMetadata("libfoo-devel", "foo")
        ]));

        var (seeder, _, _) = CreateSeeder(store);

        using (Assert.Multiple())
        {
            await Assert.That(seeder.ResolvePackageBase("libfoo")).IsEqualTo("foo");
            await Assert.That(seeder.ResolvePackageBase("libfoo-devel")).IsEqualTo("foo");
        }
    }

    [Test]
    public async Task ResolvePackageBase_NonSplitPackage_ReturnsPkgName()
    {
        var store = new PackageIndexStore();
        store.Replace(PackageIndexBuilder.BuildFromPackages([
            SampleMetadata("shelly", "shelly")
        ]));

        var (seeder, _, _) = CreateSeeder(store);

        await Assert.That(seeder.ResolvePackageBase("shelly")).IsEqualTo("shelly");
    }

    [Test]
    public async Task ResolvePackageBase_UnknownPackage_FallsBackToPkgName()
    {
        // Cold start or stale index: fall back to pkgname so non-split packages
        // can still be seeded. Split packages will fail at clone time, which is
        // the pre-fix behavior and surfaces the missing index entry in logs.
        var (seeder, _, _) = CreateSeeder(new PackageIndexStore());

        await Assert.That(seeder.ResolvePackageBase("anything")).IsEqualTo("anything");
    }
}
