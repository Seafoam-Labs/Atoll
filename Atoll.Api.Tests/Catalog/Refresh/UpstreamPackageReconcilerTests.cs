using System.IO;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Catalog.Refresh;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atoll.Api.Tests.Catalog.Refresh;

public class UpstreamPackageReconcilerTests
{
    private static readonly IReadOnlyDictionary<string, byte[]> Files =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=demo\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = demo\n"
        }.AsByteFiles();

    [Test]
    public async Task ReconcileAsync_NamesAbsentUpstream_DeletesPackageAndDerivedState()
    {
        var repository = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        var reposRoot = Path.Combine(Path.GetTempPath(), $"atoll-reconcile-{Guid.NewGuid():N}");
        var options = Options.Create(new AtollOptions
        {
            DataSource = new DataSourceOptions { PruneDeletedPackages = true },
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 },
            Git = new GitOptions { RepositoriesPath = reposRoot }
        });
        var cache = new GitRepositoryCache(repository, security, options, NullLogger<GitRepositoryCache>.Instance);
        var service = new PackageService(repository, options, security, new PkgBuildSecurityScanner(), cache, TestHybridCache.New(), new PackageIndexStore());
        var reconciler = new UpstreamPackageReconciler(
            service,
            options,
            NullLogger<UpstreamPackageReconciler>.Instance);

        try
        {
            await service.SeedFilesAsync("kept", Files);
            await service.SeedFilesAsync("removed", Files);
            var removedRepo = cache.GetRepositoryPath("removed")!;
            Directory.CreateDirectory(removedRepo);
            await File.WriteAllTextAsync(Path.Combine(removedRepo, "HEAD"), "stale", TestContext.Current!.Execution.CancellationToken);

            var deleted = await reconciler.ReconcileAsync(["kept"], 0, CancellationToken.None);
            var keptExists = await repository.ExistsAsync("kept", TestContext.Current!.Execution.CancellationToken);
            var removedExists = await repository.ExistsAsync("removed", TestContext.Current!.Execution.CancellationToken);
            var removedScans = await security.ListForPackageAsync("removed", TestContext.Current!.Execution.CancellationToken);

            using (Assert.Multiple())
            {
                await Assert.That(deleted).IsEqualTo(1);
                await Assert.That(keptExists).IsTrue();
                await Assert.That(removedExists).IsFalse();
                await Assert.That(removedScans).IsEmpty();
                await Assert.That(Directory.Exists(removedRepo)).IsFalse();
            }
        }
        finally
        {
            if (Directory.Exists(reposRoot))
                Directory.Delete(reposRoot, true);
        }
    }

    [Test]
    public async Task ReconcileAsync_PruningDisabled_DeletesNothing()
    {
        var repository = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        var options = Options.Create(new AtollOptions
        {
            DataSource = new DataSourceOptions { PruneDeletedPackages = false },
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 },
            Git = new GitOptions { RepositoriesPath = string.Empty }
        });
        var service = new PackageService(repository, options, security, new PkgBuildSecurityScanner(), new GitRepositoryCache(repository, security, options, NullLogger<GitRepositoryCache>.Instance), TestHybridCache.New(), new PackageIndexStore());
        var reconciler = new UpstreamPackageReconciler(
            service,
            options,
            NullLogger<UpstreamPackageReconciler>.Instance);
        await service.SeedFilesAsync("kept", Files);
        await service.SeedFilesAsync("removed", Files);

        var deleted = await reconciler.ReconcileAsync(["kept"], 0, CancellationToken.None);
        var keptExists = await repository.ExistsAsync("kept", TestContext.Current!.Execution.CancellationToken);
        var removedExists = await repository.ExistsAsync("removed", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(deleted).IsEqualTo(0);
            await Assert.That(keptExists).IsTrue();
            await Assert.That(removedExists).IsTrue();
        }
    }

    [Test]
    public async Task ReconcileAsync_AbruptSnapshotShrink_DefersPruningOnce()
    {
        var repository = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        var options = Options.Create(new AtollOptions
        {
            DataSource = new DataSourceOptions { PruneDeletedPackages = true },
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 },
            Git = new GitOptions { RepositoriesPath = string.Empty }
        });
        var service = new PackageService(repository, options, security, new PkgBuildSecurityScanner(), new GitRepositoryCache(repository, security, options, NullLogger<GitRepositoryCache>.Instance), TestHybridCache.New(), new PackageIndexStore());
        var reconciler = new UpstreamPackageReconciler(
            service,
            options,
            NullLogger<UpstreamPackageReconciler>.Instance);
        await service.SeedFilesAsync("removed", Files);

        var firstDeleted = await reconciler.ReconcileAsync(["kept"], 100, CancellationToken.None);
        var secondDeleted = await reconciler.ReconcileAsync(["kept"], 1, CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(firstDeleted).IsEqualTo(0);
            await Assert.That(secondDeleted).IsEqualTo(1);
        }
    }
}
