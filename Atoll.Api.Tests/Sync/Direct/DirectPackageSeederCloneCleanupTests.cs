using System.IO;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Sync.Direct;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atoll.Api.Tests.Sync.Direct;

/// <summary>
///     Characterizes the temporary-directory lifecycle of the direct AUR clone: the clone target
///     under the system temp path must be removed on failure as well as success. The failed-clone
///     path is exercised with a package name that cannot exist upstream.
/// </summary>
[Property("Category", "RequiresGit")]
public sealed class DirectPackageSeederCloneCleanupTests
{
    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (!await GitTestAvailability.IsAvailableAsync())
            Skip.Test("git binary is required for these tests");
    }

    [Test]
    public async Task SeedAsync_FailedClone_RemovesTemporaryDirectoryAndPersistsNothing()
    {
        var repo = new InMemoryPackageRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 }
        });
        var security = new InMemoryPackageSecurityRepository();
        var cache = new GitRepositoryCache(repo, security, options, NullLogger<GitRepositoryCache>.Instance);
        var store = new PackageIndexStore();
        var service = new PackageService(repo, options, security, new PkgBuildSecurityScanner(), cache, TestHybridCache.New(), store);
        var seeder = new DirectPackageSeeder(repo, store, new AurGitPackageSource(), service);

        // A space in the package name makes the clone URL malformed, which git rejects
        // client-side before any network access. The temp directory is named
        // atoll-{packageName}-{guid}; the unique probe makes any leftover attributable to this run.
        var probe = $"cleanup probe {Guid.NewGuid():N}";
        var pattern = "atoll-cleanup probe *";
        var before = Directory.EnumerateDirectories(Path.GetTempPath(), pattern).ToHashSet(StringComparer.Ordinal);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await seeder.SeedAsync(probe, TestContext.Current!.Execution.CancellationToken));

        var after = Directory.EnumerateDirectories(Path.GetTempPath(), pattern).ToHashSet(StringComparer.Ordinal);
        var packagePersisted = await repo.ExistsAsync(probe, TestContext.Current!.Execution.CancellationToken);
        using (Assert.Multiple())
        {
            await Assert.That(after.Except(before, StringComparer.Ordinal)).IsEmpty();
            await Assert.That(packagePersisted).IsFalse().Because("a failed seed must not persist the package");
        }
    }
}
