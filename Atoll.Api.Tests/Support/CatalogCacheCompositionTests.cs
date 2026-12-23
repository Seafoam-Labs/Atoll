using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Ui;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Support;

// Write-path catalog invalidation and the ranker's cached name list both depend on DI handing the
// singleton PackageService the HybridCache the catalog reads from. The constructor parameter is
// required, so a dropped registration now fails at startup; this is the end-to-end check that the
// composed host shares one cache instance between the writers and the readers.
public class CatalogCacheCompositionTests
{
    [Test]
    public async Task SeedFilesAsync_ThroughHost_RefreshesCatalogSnapshot()
    {
        await using var factory = new SecurityTestFactory();
        var catalog = factory.Services.GetRequiredService<PackageCatalogService>();
        var packages = factory.Services.GetRequiredService<IPackageService>();
        var ct = TestContext.Current!.Execution.CancellationToken;

        // Warms the snapshot, so only an invalidation can make the seeded row appear.
        await Assert.That((await SearchSeededAsync(catalog, ct)).Rows).IsEmpty();

        await packages.SeedFilesAsync("shelly-bin", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly-bin\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = shelly-bin\n"
        }.AsByteFiles());

        await Assert.That((await SearchSeededAsync(catalog, ct)).Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SecurityRescanAsync_VerifiedHead_LeavesCatalogSnapshotToItsTtl()
    {
        await using var factory = new SecurityTestFactory();
        var catalog = factory.Services.GetRequiredService<PackageCatalogService>();
        var packages = factory.Services.GetRequiredService<IPackageService>();
        var ct = TestContext.Current!.Execution.CancellationToken;

        await packages.SeedFilesAsync("shelly-bin", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly-bin\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = shelly-bin\n"
        }.AsByteFiles());
        await factory.SecurityRepository.MarkHeadVerifiedAsync("shelly-bin");

        // Warms the snapshot with a Verified head.
        await Assert.That((await SearchSeededAsync(catalog, ct)).Rows.Single().Head!.Status).IsEqualTo(SecurityStatus.Verified);

        // No worker runs under this factory, so nothing scans the queued revision back.
        var response = await factory.CreateClient()
            .PostAsync("/v1/packages/shelly-bin/security/rescan", null, ct);
        response.EnsureSuccessStatusCode();

        // The snapshot carries only the catalog tag: the rescan invalidates nothing, so the badge
        // stays stale until the snapshot's TTL heals it.
        await Assert.That((await SearchSeededAsync(catalog, ct)).Rows.Single().Head!.Status).IsEqualTo(SecurityStatus.Verified);
    }

    [Test]
    public async Task GetIndexPageAsync_RepeatedSortedPages_ReadNameListOnce()
    {
        await using var factory = new SecurityTestFactory();
        var packages = factory.Services.GetRequiredService<IPackageService>();
        var ct = TestContext.Current!.Execution.CancellationToken;
        var listsBefore = factory.Repository.ListCalls;

        await packages.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);
        await packages.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);

        await Assert.That(factory.Repository.ListCalls - listsBefore).IsEqualTo(1);
    }

    [Test]
    public async Task PrewarmAsync_FirstSortedPage_ReadsNameListOnce()
    {
        await using var factory = new SecurityTestFactory();
        var packages = factory.Services.GetRequiredService<IPackageService>();
        var ct = TestContext.Current!.Execution.CancellationToken;
        var listsBefore = factory.Repository.ListCalls;

        await packages.PrewarmAsync(ct);
        await packages.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);

        await Assert.That(factory.Repository.ListCalls - listsBefore).IsEqualTo(1);
    }

    [Test]
    public async Task Host_HybridCacheOptions_RaisePayloadCapAboveStockDefault()
    {
        // The ranker stores full-corpus name arrays (~2.5 MB at 119k names). The stock 1 MB cap does
        // not refuse the store but logs one Error per store, so the host must raise it.
        await using var factory = new SecurityTestFactory();
        var options = factory.Services.GetRequiredService<IOptions<HybridCacheOptions>>().Value;

        await Assert.That(options.MaximumPayloadBytes > 1024 * 1024).IsTrue();
    }

    private static Task<CatalogResult> SearchSeededAsync(PackageCatalogService catalog, CancellationToken ct) =>
        catalog.SearchAsync(
            null,
            CatalogSeededFilter.Seeded,
            CatalogSecurityFilter.Any,
            CatalogSearchMode.Name,
            CatalogSort.NameAsc,
            ct: ct);
}
