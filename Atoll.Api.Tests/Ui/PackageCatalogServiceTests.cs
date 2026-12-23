using System.Collections.Immutable;
using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Ui;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Ui;

public sealed class PackageCatalogServiceTests
{
    private PackageIndexStore _store = null!;
    private InMemoryPackageSecurityRepository _securityRepository = null!;
    private IReadOnlyList<string> _seededNames = [];

    [Before(Test)]
    public void Initialize()
    {
        _store = new PackageIndexStore();
        _store.Replace(TestData.LoadSampleIndexes());
        _securityRepository = new InMemoryPackageSecurityRepository();
        _seededNames = [];
    }


    private PackageCatalogService CreateService(int snapshotTtlSeconds = 30)
    {
        return new PackageCatalogService(
            new PackageSearchEngine(_store),
            new SeededNamesPackageService(_seededNames),
            _securityRepository,
            TestHybridCache.New(),
            Options.Create(new AtollOptions
            {
                Caching = new CachingOptions { SnapshotTtlSeconds = snapshotTtlSeconds }
            }));
    }

    /// <summary>Serves a synthetic name corpus instead of the three-package sample index.</summary>
    private PackageCatalogService CreateService(ImmutableDictionary<string, AurPackageMetadata> names)
    {
        // Ranked retrieval reads the derived relevance structures, so build through the builder
        // rather than hand-assembling a snapshot that would rank nothing.
        _store.Replace(PackageIndexBuilder.BuildFromPackages(names.Values));
        return CreateService();
    }

    [Test]
    public async Task SearchAsync_EmptyQuery_ReturnsAllPackagesSortedByName()
    {
        var result = await CreateService().SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit", "portable-pro", "shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(result.TotalMatches).IsEqualTo(3);
        await Assert.That(result.Page).IsEqualTo(1);
        await Assert.That(result.TotalPages).IsEqualTo(1);
    }

    [Test]
    public async Task SearchAsync_NameMode_MatchesNameOrDescriptionCaseInsensitive()
    {
        var service = CreateService();

        var byName = await service.SearchAsync("PORTABLE", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        var byDescription = await service.SearchAsync("emulator", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(byName.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit", "portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(byDescription.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SearchAsync_WordsMode_RequiresEveryTokenToMatch()
    {
        var service = CreateService();

        var single = await service.SearchAsync("helper", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Words, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        var combined = await service.SearchAsync("handheld emulator", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Words, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(single.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(combined.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SearchAsync_ProvidesMode_MatchesProvidesValuesOnly()
    {
        var service = CreateService();

        var hit = await service.SearchAsync("shelly", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Provides, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        var miss = await service.SearchAsync("kit", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Provides, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(hit.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(miss.Rows).IsEmpty();
    }

    [Test]
    public async Task SearchAsync_RelevanceMode_RanksProvidesAheadOfNamePrefixes()
    {
        var result = await CreateService().SearchAsync("portable", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);

        // portable-pro matches a provides value exactly; portable-kit only starts with the term.
        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SearchAsync_RelevanceMode_BreaksWordPostingTiesByVotes()
    {
        var result = await CreateService().SearchAsync("handheld", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);

        // Both rows match on the keyword posting alone; votes decide, against name order.
        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SearchAsync_NameTokenAndTypoQuery_MatchesTokenWithoutTypoTolerance()
    {
        var service = CreateService();

        var token = await service.SearchAsync("kit", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);
        var noHit = await service.SearchAsync("brwose", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(token.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(noHit.Rows).IsEmpty();
    }

    [Test]
    public async Task SearchAsync_ExplicitSortOnRankedQuery_ReordersWithoutWideningMembership()
    {
        // VotesAsc reverses rank order (portable-pro first) while TotalMatches still counts the ranked
        // membership, not the whole catalog.
        var result = await CreateService().SearchAsync("portable", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.VotesAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit", "portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(result.TotalMatches).IsEqualTo(2);
    }

    [Test]
    public async Task SearchAsync_RelevanceSortWithoutRankedQuery_FallsBackToNameOrder()
    {
        var service = CreateService();

        var blank = await service.SearchAsync("", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);
        var legacy = await service.SearchAsync("portable", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(blank.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit", "portable-pro", "shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(legacy.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit", "portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task SearchAsync_RankedResults_PageAndClampLikeLegacyModes()
    {
        // Every generated name starts with the queried prefix, so the ranked membership is the corpus.
        var service = CreateService(Corpus(124));

        var page1 = await service.SearchAsync("pkg", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, ct: TestContext.Current!.Execution.CancellationToken);
        var clamped = await service.SearchAsync("pkg", CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Relevance, CatalogSort.Relevance, page: 99, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(page1.TotalMatches).IsEqualTo(124);
            await Assert.That(page1.TotalPages).IsEqualTo(3);
            await Assert.That(page1.Rows.Count).IsEqualTo(PackageCatalogService.PageSize);
            await Assert.That(page1.Rows[0].Package.Name).IsEqualTo("pkg-0000");
            await Assert.That(clamped.Page).IsEqualTo(3);
            await Assert.That(clamped.Rows.Count).IsEqualTo(24);
            await Assert.That(clamped.Rows[^1].Package.Name).IsEqualTo("pkg-0123");
        }
    }

    [Test]
    public async Task SearchAsync_SeededFilter_SplitsSeededFromIndexOnlyRows()
    {
        _seededNames = ["shelly-bin"];
        var service = CreateService();

        var seeded = await service.SearchAsync(null, CatalogSeededFilter.Seeded, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        var indexOnly = await service.SearchAsync(null, CatalogSeededFilter.IndexOnly, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(seeded.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(seeded.Rows.Single().IsSeeded).IsTrue();
        await Assert.That(indexOnly.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-kit", "portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(indexOnly.Rows.All(row => !row.IsSeeded)).IsTrue();
    }

    [Test]
    public async Task SearchAsync_SecurityFilter_NarrowsToSeededPackagesWithMatchingHeadStatus()
    {
        _seededNames = ["shelly-bin"];
        await _securityRepository.MarkPendingAsync("shelly-bin", "rev-1", isHead: true, PkgBuildSecurityScanner.CurrentPolicyVersion, ct: TestContext.Current!.Execution.CancellationToken);

        var pending = await CreateService().SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Pending, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        var verifiedBefore = await CreateService().SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Verified, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(pending.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(pending.Rows.Single().Head!.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(verifiedBefore.Rows).IsEmpty();

        await _securityRepository.TryClaimPendingScanAsync("owner", TimeSpan.FromMinutes(1), PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        await _securityRepository.CompleteScanAsync("shelly-bin", "rev-1", "owner", new ScanResult(SecurityStatus.Verified, []), PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);

        var verifiedAfter = await CreateService().SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Verified, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(verifiedAfter.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SearchAsync_TwoHeadDocumentsForOnePackage_StillServesOneRow()
    {
        _seededNames = ["shelly-bin"];
        // Appending a revision marks the new head pending before demoting the previous one, so both
        // documents read as head for a window.
        await _securityRepository.MarkPendingAsync("shelly-bin", "rev-1", isHead: true, PkgBuildSecurityScanner.CurrentPolicyVersion, ct: TestContext.Current!.Execution.CancellationToken);
        await _securityRepository.MarkPendingAsync("shelly-bin", "rev-2", isHead: true, PkgBuildSecurityScanner.CurrentPolicyVersion, ct: TestContext.Current!.Execution.CancellationToken);

        var result = await CreateService().SearchAsync(null, CatalogSeededFilter.Seeded, CatalogSecurityFilter.Pending, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(result.Rows.Single().Head!.Status).IsEqualTo(SecurityStatus.Pending);
    }

    [Test]
    public async Task SearchAsync_AfterSeedThroughPackageService_NextSearchSeesSeededRow()
    {
        // The catalog and the writer share one HybridCache, as they do as host singletons: the
        // write-path tag removal, not a UI-side invalidator, is what refreshes the snapshot.
        var cache = TestHybridCache.New();
        var repo = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 }
        });
        var packageService = new PackageService(
            repo,
            options,
            security,
            new PkgBuildSecurityScanner(),
            new GitRepositoryCache(repo, security, options, NullLogger<GitRepositoryCache>.Instance),
            cache,
            _store);
        var catalog = new PackageCatalogService(new PackageSearchEngine(_store), packageService, security, cache, options);

        var ct = TestContext.Current!.Execution.CancellationToken;
        await Assert.That((await SearchSeededAsync(catalog, ct)).Rows).IsEmpty();
        await Assert.That((await SearchSeededAsync(catalog, ct)).Rows).IsEmpty();
        // The snapshot is built once per window, not once per search.
        await Assert.That(repo.ListCalls).IsEqualTo(1);

        await packageService.SeedFilesAsync("shelly-bin", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly-bin\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = shelly-bin\n"
        }.AsByteFiles());

        var seeded = await SearchSeededAsync(catalog, ct);

        using (Assert.Multiple())
        {
            await Assert.That(seeded.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(seeded.Rows.Single().IsSeeded).IsTrue();
            await Assert.That(repo.ListCalls).IsEqualTo(2);
        }
    }

    private static Task<CatalogResult> SearchSeededAsync(PackageCatalogService catalog, CancellationToken ct) =>
        catalog.SearchAsync(null, CatalogSeededFilter.Seeded, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: ct);

    private static Task<PackageIndexResponse> SortedPageAsync(IPackageService packages, CancellationToken ct) =>
        packages.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);

    [Test]
    public async Task SearchAsync_AfterHeadRescan_LeavesSnapshotToExpireWithoutReListing()
    {
        // One cache shared by the ranker's writer, the catalog, and the rescan queue, as in the
        // host: the snapshot carries only <c>catalog</c>, so a head rescan invalidates nothing;
        // the list badge heals through the snapshot's expiry and the ranker stays warm.
        var cache = TestHybridCache.New();
        var repo = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        var scanner = new PkgBuildSecurityScanner();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 }
        });
        var packageService = new PackageService(
            repo,
            options,
            security,
            scanner,
            new GitRepositoryCache(repo, security, options, NullLogger<GitRepositoryCache>.Instance),
            cache,
            _store);
        var catalog = new PackageCatalogService(new PackageSearchEngine(_store), packageService, security, cache, options);
        var status = new PackageSecurityStatusService(repo, security, scanner);

        var ct = TestContext.Current!.Execution.CancellationToken;
        await packageService.SeedFilesAsync("shelly-bin", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly-bin\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = shelly-bin\n"
        }.AsByteFiles());
        await security.CompleteScanAsync("shelly-bin", SecurityStatus.Verified);

        // Warming lists the names twice: once for the ranker, once for the snapshot. Only a ranked
        // sort reaches the ranker; name ascending pages straight out of the repository.
        await SortedPageAsync(packageService, ct);
        var warm = await SearchSeededAsync(catalog, ct);
        using (Assert.Multiple())
        {
            await Assert.That(repo.ListCalls).IsEqualTo(2);
            await Assert.That(warm.Rows.Single().Head!.Status).IsEqualTo(SecurityStatus.Verified);
        }

        await status.QueueRescanAsync("shelly-bin", ct: ct);

        var stale = await SearchSeededAsync(catalog, ct);
        var stillWarm = await SortedPageAsync(packageService, ct);
        using (Assert.Multiple())
        {
            await Assert.That(repo.ListCalls).IsEqualTo(2);
            await Assert.That(stale.Rows.Single().Head!.Status).IsEqualTo(SecurityStatus.Verified);
            await Assert.That(stillWarm.Items.Select(item => item.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task PrewarmAsync_BeforeFirstSearch_BuildsSnapshotOnceAndReusesIt()
    {
        var packages = new SeededNamesPackageService(["shelly-bin"]);
        var catalog = new PackageCatalogService(
            new PackageSearchEngine(_store), packages, _securityRepository, TestHybridCache.New(), Options.Create(new AtollOptions()));

        var ct = TestContext.Current!.Execution.CancellationToken;
        await catalog.PrewarmAsync(ct);
        await catalog.PrewarmAsync(ct);

        // Filled once and then reused, so a swap-time prewarm does not rescan the repository.
        await Assert.That(packages.ListCalls).IsEqualTo(1);

        var searched = await SearchSeededAsync(catalog, ct);

        using (Assert.Multiple())
        {
            await Assert.That(packages.ListCalls).IsEqualTo(1);
            await Assert.That(searched.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task PrewarmAsync_ExpiredSnapshot_ReListsOnNextPrewarm()
    {
        // Unlike the ranker's warm, this one only fills. A head promoted by refresh drops no tag, so
        // its badge heals through the snapshot's expiry; re-storing the value the way the ranker does
        // would keep it alive indefinitely.
        var packages = new SeededNamesPackageService(["shelly-bin"]);
        var catalog = new PackageCatalogService(
            new PackageSearchEngine(_store), packages, _securityRepository, TestHybridCache.New(),
            Options.Create(new AtollOptions
            {
                Caching = new CachingOptions { SnapshotTtlSeconds = 1 }
            }));

        var ct = TestContext.Current!.Execution.CancellationToken;
        await catalog.PrewarmAsync(ct);
        await Task.Delay(1400, ct);
        await catalog.PrewarmAsync(ct);

        await Assert.That(packages.ListCalls).IsEqualTo(2);
    }

    [Test]
    public async Task SearchAsync_VotesDescSort_OrdersByVotes()
    {
        var result = await CreateService().SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.VotesDesc, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["portable-pro", "shelly-bin", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    [Arguments(CatalogSort.NameAsc, "pkg-a,pkg-b,pkg-c,pkg-d")]
    [Arguments(CatalogSort.NameDesc, "pkg-d,pkg-c,pkg-b,pkg-a")]
    [Arguments(CatalogSort.VotesAsc, "pkg-a,pkg-c,pkg-d,pkg-b")]
    [Arguments(CatalogSort.VotesDesc, "pkg-b,pkg-d,pkg-c,pkg-a")]
    [Arguments(CatalogSort.PopularityAsc, "pkg-b,pkg-d,pkg-a,pkg-c")]
    [Arguments(CatalogSort.PopularityDesc, "pkg-c,pkg-a,pkg-d,pkg-b")]
    [Arguments(CatalogSort.LastModifiedAsc, "pkg-d,pkg-a,pkg-b,pkg-c")]
    [Arguments(CatalogSort.LastModifiedDesc, "pkg-c,pkg-b,pkg-a,pkg-d")]
    public async Task SearchAsync_EverySort_OrdersCorpusByItsColumn(CatalogSort sort, string expected)
    {
        // Each column is a distinct permutation of 1-4, so no two sorts may agree.
        var names = ImmutableDictionary.CreateBuilder<string, AurPackageMetadata>(StringComparer.Ordinal);
        names["pkg-a"] = CreateMetadata("pkg-a") with { NumVotes = 1, Popularity = 3, LastModified = 2 };
        names["pkg-b"] = CreateMetadata("pkg-b") with { NumVotes = 4, Popularity = 1, LastModified = 3 };
        names["pkg-c"] = CreateMetadata("pkg-c") with { NumVotes = 2, Popularity = 4, LastModified = 4 };
        names["pkg-d"] = CreateMetadata("pkg-d") with { NumVotes = 3, Popularity = 2, LastModified = 1 };

        var result = await CreateService(names.ToImmutable())
            .SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, sort, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Rows.Select(row => row.Package.Name)).IsEquivalentTo(expected.Split(','), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SearchAsync_NamePopularityAndLastModifiedSorts_BreakTiesByName()
    {
        var names = ImmutableDictionary.CreateBuilder<string, AurPackageMetadata>(StringComparer.Ordinal);
        names["pkg-a"] = CreateMetadata("pkg-a") with { Popularity = 5, LastModified = 100 };
        names["pkg-b"] = CreateMetadata("pkg-b") with { Popularity = 5, LastModified = 300 };
        names["pkg-c"] = CreateMetadata("pkg-c") with { Popularity = 9, LastModified = 100 };

        var service = CreateService(names.ToImmutable());

        var popularity = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.PopularityDesc, ct: TestContext.Current!.Execution.CancellationToken);
        var lastModified = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.LastModifiedDesc, ct: TestContext.Current!.Execution.CancellationToken);
        var nameDesc = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameDesc, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            // pkg-a and pkg-b tie on popularity, so the name tie-break decides.
            await Assert.That(popularity.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["pkg-c", "pkg-a", "pkg-b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(lastModified.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["pkg-b", "pkg-a", "pkg-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(nameDesc.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["pkg-c", "pkg-b", "pkg-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task SearchAsync_RowFilters_NarrowTotalsBeforePagingAndClamping()
    {
        // Only 75 of the 124 rows are seeded, so totals and page counts must follow the filter.
        _seededNames = ExpectedNames(0, 75);

        var service = CreateService(Corpus(124));

        var ct = TestContext.Current!.Execution.CancellationToken;
        var firstPage = await service.SearchAsync(null, CatalogSeededFilter.Seeded, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: ct);
        var clamped = await service.SearchAsync(null, CatalogSeededFilter.Seeded, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, page: 99, ct: ct);

        using (Assert.Multiple())
        {
            await Assert.That(firstPage.TotalMatches).IsEqualTo(75);
            await Assert.That(firstPage.TotalPages).IsEqualTo(2);
            await Assert.That(firstPage.Rows.Count).IsEqualTo(PackageCatalogService.PageSize);
            await Assert.That(clamped.Page).IsEqualTo(2);
            await Assert.That(clamped.Rows.Count).IsEqualTo(25);
            await Assert.That(clamped.Rows[^1].Package.Name).IsEqualTo("pkg-0074");
        }
    }

    [Test]
    public async Task SearchAsync_NonNameSortsWithEqualKeys_BreakTiesByNameForStablePaging()
    {
        // All packages share the same votes/popularity/mtime, so the name tie-break is the only
        // thing keeping page boundaries deterministic across the cached sorted view.
        var service = CreateService(Corpus(PackageCatalogService.PageSize + 1));

        var page1 = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.VotesDesc, page: 1, ct: TestContext.Current!.Execution.CancellationToken);
        var page2 = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.VotesDesc, page: 2, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(page1.Rows.Select(row => row.Package.Name)).IsEquivalentTo(ExpectedNames(0, PackageCatalogService.PageSize), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(page2.Rows.Select(row => row.Package.Name)).IsEquivalentTo(ExpectedNames(PackageCatalogService.PageSize, 1), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task SearchAsync_MultiPageCorpus_PaginatesByPageSizeAndClampsPastEnd()
    {
        var service = CreateService(Corpus(PackageCatalogService.PageSize * 2 + 1));

        var page1 = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, page: 1, ct: TestContext.Current!.Execution.CancellationToken);
        var page2 = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, page: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var page3 = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, page: 3, ct: TestContext.Current!.Execution.CancellationToken);
        var page4 = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, page: 4, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(page1.TotalMatches).IsEqualTo(PackageCatalogService.PageSize * 2 + 1);
            await Assert.That(page1.TotalPages).IsEqualTo(3);
            await Assert.That(page1.Page).IsEqualTo(1);
            await Assert.That(page1.Rows.Select(row => row.Package.Name)).IsEquivalentTo(ExpectedNames(0, PackageCatalogService.PageSize), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(page2.Rows.Select(row => row.Package.Name)).IsEquivalentTo(ExpectedNames(PackageCatalogService.PageSize, PackageCatalogService.PageSize), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(page3.Rows.Select(row => row.Package.Name)).IsEquivalentTo(ExpectedNames(PackageCatalogService.PageSize * 2, 1), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            // Pages past the end clamp to the last page so stale deep links land on real content.
            await Assert.That(page4.Page).IsEqualTo(3);
            await Assert.That(page4.Rows.Select(row => row.Package.Name)).IsEquivalentTo(ExpectedNames(PackageCatalogService.PageSize * 2, 1), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task SearchAsync_PageZero_ClampsToFirstPage()
    {
        var names = ImmutableDictionary.CreateBuilder<string, AurPackageMetadata>(StringComparer.Ordinal);
        names["pkg-a"] = CreateMetadata("pkg-a");

        var service = CreateService(names.ToImmutable());

        var result = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, page: 0, ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Page).IsEqualTo(1);
        await Assert.That(result.Rows).HasSingleItem();
    }

    [Test]
    public async Task SearchAsync_AfterIndexReplacement_SeesNewGeneration()
    {
        var names = ImmutableDictionary.CreateBuilder<string, AurPackageMetadata>(StringComparer.Ordinal);
        names["pkg-a"] = CreateMetadata("pkg-a");

        var service = CreateService(names.ToImmutable());

        var before = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(before.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["pkg-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);

        names["pkg-b"] = CreateMetadata("pkg-b");
        _store.Replace(PackageIndexBuilder.BuildFromPackages(names.Values));

        var after = await service.SearchAsync(null, CatalogSeededFilter.All, CatalogSecurityFilter.Any, CatalogSearchMode.Name, CatalogSort.NameAsc, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(after.Rows.Select(row => row.Package.Name)).IsEquivalentTo(["pkg-a", "pkg-b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    private static string[] ExpectedNames(int start, int count)
    {
        return [.. Enumerable.Range(start, count).Select(i => $"pkg-{i:0000}")];
    }

    /// <summary>An otherwise-uniform <c>pkg-0000</c>... corpus of the given size.</summary>
    private static ImmutableDictionary<string, AurPackageMetadata> Corpus(int count)
    {
        return ExpectedNames(0, count).ToImmutableDictionary(name => name, CreateMetadata, StringComparer.Ordinal);
    }

    private static AurPackageMetadata CreateMetadata(string name)
    {
        return new AurPackageMetadata(
            Id: 0,
            Name: name,
            PackageBaseId: 0,
            PackageBase: name,
            Version: "1.0.0-1",
            Description: "",
            Url: null,
            NumVotes: 0,
            Popularity: 0,
            OutOfDate: null,
            Maintainer: null,
            Submitter: null,
            FirstSubmitted: 0,
            LastModified: 0,
            UrlPath: "",
            Depends: [],
            MakeDepends: [],
            OptDepends: [],
            Conflicts: [],
            Provides: [],
            License: [],
            Keywords: [],
            CoMaintainers: []);
    }
}
