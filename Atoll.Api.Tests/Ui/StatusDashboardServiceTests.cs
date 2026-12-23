using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Sync.Bulk;
using Atoll.Api.Services.Sync.Direct;
using Atoll.Api.Services.Sync.Refresh;
using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Catalog.Refresh;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Ui;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Ui;

public class StatusDashboardServiceTests
{
    private static AurPackageMetadata Meta(string name)
    {
        return new AurPackageMetadata(0, name, 0, name, "1.0", "d", null, 0, 0, null, null, null, 0, 0, "",
            [], [], [], [], [], [], [], []);
    }

    private static PackageIndexStore IndexWithPackages(params AurPackageMetadata[] packages)
    {
        var store = new PackageIndexStore();
        store.Replace(PackageIndexBuilder.BuildFromPackages(packages));
        return store;
    }

    private static PackageIndexUpdater Updater(PackageIndexStore store)
    {
        var options = Options.Create(new AtollOptions());
        return new PackageIndexUpdater(
            store,
            new InMemoryAurMetadataRepository(),
            new AurMetadataClient(new StubHttpClientFactory(), options, NullLogger<AurMetadataClient>.Instance),
            options,
            NullLogger<PackageIndexUpdater>.Instance,
            new UpstreamPackageReconciler(
                new SeededNamesPackageService([]),
                options,
                NullLogger<UpstreamPackageReconciler>.Instance));
    }

    private static StatusDashboardService CreateService(
        PackageIndexStore store,
        IPackageService? packageService = null,
        InMemoryPackageSecurityRepository? security = null,
        InMemorySeedExclusionRepository? exclusions = null,
        SeedMode seedMode = SeedMode.Direct,
        bool refreshEnabled = false,
        CachingOptions? caching = null)
    {
        return new StatusDashboardService(
            store,
            Updater(store),
            packageService ?? new SeededNamesPackageService([]),
            security ?? new InMemoryPackageSecurityRepository(),
            exclusions ?? new InMemorySeedExclusionRepository(),
            new SecurityScanStatusStore(enabled: true),
            new DirectSeedStatusStore(seedMode == SeedMode.Direct),
            new BulkSeedStatusStore(seedMode == SeedMode.Bulk),
            new RefreshStatusStore(refreshEnabled),
            Options.Create(new AtollOptions
            {
                Seed = new SeedOptions { Mode = seedMode },
                Caching = caching ?? new CachingOptions()
            }),
            TestHybridCache.New());
    }

    [Test]
    public async Task GetAsync_AssemblesCountsFromAllSources()
    {
        var store = IndexWithPackages(Meta("one"), Meta("two"), Meta("three"));
        var security = new InMemoryPackageSecurityRepository();
        await security.MarkPendingAsync("one", "rev-1", true, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        var exclusions = new InMemorySeedExclusionRepository();
        await exclusions.RecordDocumentTooLargeAsync("big-base", ["big-base"], 20_000_000, TestContext.Current!.Execution.CancellationToken);

        var service = CreateService(
            store,
            packageService: new SeededNamesPackageService(["one"]),
            security: security,
            exclusions: exclusions);

        var model = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(model.IndexPackages).IsEqualTo(3);
            await Assert.That(model.SeededPackages).IsEqualTo(1);
            await Assert.That(model.PendingScans).IsEqualTo(1);
            await Assert.That(model.ExcludedPackageBases).IsEqualTo(1);
            await Assert.That(model.ExcludedPackageBaseNames).IsEquivalentTo(["big-base"], CollectionOrdering.Matching);
            await Assert.That(model.SeedMode).IsEqualTo(SeedMode.Direct);
            await Assert.That(model.DirectSeed.Enabled).IsTrue();
            await Assert.That(model.BulkSeed.Enabled).IsFalse();
            await Assert.That(model.Refresh.Enabled).IsFalse();
            await Assert.That(model.Security.Enabled).IsTrue();
            await Assert.That(model.IndexRefresh.Attempts).IsEqualTo(0);
        }
    }

    [Test]
    public async Task GetAsync_ReportsDisabledSeedAndEnabledRefreshStates()
    {
        var service = CreateService(
            IndexWithPackages(Meta("one")),
            seedMode: SeedMode.Off,
            refreshEnabled: true);

        var model = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(model.SeedMode).IsEqualTo(SeedMode.Off);
            await Assert.That(model.DirectSeed.Enabled).IsFalse();
            await Assert.That(model.BulkSeed.Enabled).IsFalse();
            await Assert.That(model.Refresh.Enabled).IsTrue();
            await Assert.That(model.DirectSeed.LastStartedUtc).IsNull();
            await Assert.That(model.DirectSeed.LastFinishedUtc).IsNull();
        }
    }

    [Test]
    public async Task GetAsync_UnsetTimestampsStayNullAndExclusionsAreSorted()
    {
        var exclusions = new InMemorySeedExclusionRepository();
        await exclusions.RecordDocumentTooLargeAsync("zeta", ["zeta"], 1, TestContext.Current!.Execution.CancellationToken);
        await exclusions.RecordDocumentTooLargeAsync("alpha", ["alpha"], 1, TestContext.Current!.Execution.CancellationToken);

        var service = CreateService(IndexWithPackages(), exclusions: exclusions);
        var model = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(model.IndexRefresh.LastStartedUtc).IsNull();
            await Assert.That(model.IndexRefresh.LastSucceededUtc).IsNull();
            await Assert.That(model.IndexRefresh.LastLoadedFromCacheUtc).IsNull();
            await Assert.That(model.Security.LastScanFinishedUtc).IsNull();
            await Assert.That(model.ExcludedPackageBaseNames).IsEquivalentTo(["alpha", "zeta"], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task GetAsync_CapsRenderedExclusionsButReportsTheTrueCount()
    {
        var exclusions = new InMemorySeedExclusionRepository();
        for (var i = 0; i < StatusDashboardService.ExclusionRenderCap + 5; i++)
            await exclusions.RecordDocumentTooLargeAsync($"base-{i:D3}", [$"base-{i:D3}"], 1, TestContext.Current!.Execution.CancellationToken);

        var service = CreateService(IndexWithPackages(), exclusions: exclusions);
        var model = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(model.ExcludedPackageBases).IsEqualTo(StatusDashboardService.ExclusionRenderCap + 5);
            await Assert.That(model.ExcludedPackageBaseNames.Count).IsEqualTo(StatusDashboardService.ExclusionRenderCap);
            await Assert.That(model.ExcludedPackageBaseNames[0]).IsEqualTo("base-000");
        }
    }

    [Test]
    public async Task GetAsync_CountsSeededPackagesWithoutEnumeratingNames()
    {
        var service = CreateService(IndexWithPackages(Meta("one")), packageService: new CountingPackageService(7));

        var model = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(model.SeededPackages).IsEqualTo(7);
    }

    [Test]
    public async Task GetAsync_CachesTheAssembledModelForRepeatedReads()
    {
        var counting = new CountingPackageService(3);
        var service = CreateService(IndexWithPackages(Meta("one")), packageService: counting);

        var first = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);
        var second = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(ReferenceEquals(first, second)).IsTrue();
            await Assert.That(counting.CountCalls).IsEqualTo(1);
            await Assert.That(second.AssembledUtc).IsEqualTo(first.AssembledUtc);
        }
    }

    [Test]
    public async Task GetAsync_RebuildsAfterTheConfiguredTtlElapses()
    {
        var counting = new CountingPackageService(3);
        var service = CreateService(
            IndexWithPackages(Meta("one")),
            packageService: counting,
            caching: new CachingOptions { DashboardTtlSeconds = 1 });

        var first = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);
        var second = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(ReferenceEquals(first, second)).IsTrue();
            await Assert.That(counting.CountCalls).IsEqualTo(1);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(1500), TestContext.Current!.Execution.CancellationToken);

        var third = await service.GetAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(counting.CountCalls).IsEqualTo(2);
            await Assert.That(third.AssembledUtc).IsNotEqualTo(second.AssembledUtc);
        }
    }

    [Test]
    public async Task GetAsync_PropagatesCancellation()
    {
        var service = CreateService(IndexWithPackages(Meta("one")));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => service.GetAsync(cts.Token));
    }

    [Test]
    public async Task GetAsync_PropagatesRepositoryFailures()
    {
        var service = CreateService(IndexWithPackages(), packageService: new ThrowingPackageService());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.GetAsync(TestContext.Current!.Execution.CancellationToken));
    }

    private sealed class CountingPackageService(int seededCount) : IPackageService
    {
        public int CountCalls;

        public Task<IReadOnlyList<string>> ListAsync()
            => throw new NotSupportedException("the status dashboard must use CountAsync, not ListAsync");

        public Task<int> CountAsync()
        {
            CountCalls++;
            return Task.FromResult(seededCount);
        }

        public Task<PackageIndexResponse> GetIndexPageAsync(
            int page,
            int limit,
            PackageIndexSortBy sortBy = PackageIndexSortBy.Name,
            PackageIndexSortOrder? order = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task PrewarmAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string packageName, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PackageFiles> GetAsync(string packageName, string? commitSha = null)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(string packageName)
            => throw new NotSupportedException();

        public Task DeleteAsync(string packageName, CancellationToken ct = default) => throw new NotSupportedException();


        public Task SeedFilesAsync(string packageName, IReadOnlyDictionary<string, byte[]> files)
            => throw new NotSupportedException();

        public Task<bool> AppendRevisionFromUpstreamAsync(
            string packageName, IReadOnlyDictionary<string, byte[]> files, CancellationToken ct = default)
            => throw new NotSupportedException();

    }

    private sealed class ThrowingPackageService : IPackageService
    {
        public Task<IReadOnlyList<string>> ListAsync()
            => Task.FromException<IReadOnlyList<string>>(new InvalidOperationException("boom"));

        public Task<int> CountAsync()
            => Task.FromException<int>(new InvalidOperationException("boom"));

        public Task<PackageIndexResponse> GetIndexPageAsync(
            int page,
            int limit,
            PackageIndexSortBy sortBy = PackageIndexSortBy.Name,
            PackageIndexSortOrder? order = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task PrewarmAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string packageName, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PackageFiles> GetAsync(string packageName, string? commitSha = null)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(string packageName)
            => throw new NotSupportedException();

        public Task DeleteAsync(string packageName, CancellationToken ct = default) => throw new NotSupportedException();


        public Task SeedFilesAsync(string packageName, IReadOnlyDictionary<string, byte[]> files)
            => throw new NotSupportedException();

        public Task<bool> AppendRevisionFromUpstreamAsync(
            string packageName, IReadOnlyDictionary<string, byte[]> files, CancellationToken ct = default)
            => throw new NotSupportedException();

    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
