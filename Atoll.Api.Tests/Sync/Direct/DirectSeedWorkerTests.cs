using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Sync.Direct;
using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Sync.Direct;

public class DirectSeedWorkerTests
{
    /// <summary>Records persisted seeds; fetch failures are simulated on the source.</summary>
    private sealed class FakeSeedService(IReadOnlyList<string> seededNames) : IPackageService
    {
        public List<string> SeedCalls { get; } = [];

        public Task<IReadOnlyList<string>> ListAsync()
        {
            IReadOnlyList<string> result = [.. seededNames, .. SeedCalls];
            return Task.FromResult(result);
        }

        public Task<int> CountAsync()
            => Task.FromResult(seededNames.Count + SeedCalls.Count);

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
            => Task.FromResult(seededNames.Contains(packageName, StringComparer.Ordinal) || SeedCalls.Contains(packageName));

        public Task<PackageFiles> GetAsync(string packageName, string? commitSha = null)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(string packageName)
            => throw new NotSupportedException();

        public Task DeleteAsync(string packageName, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SeedFilesAsync(string packageName, IReadOnlyDictionary<string, byte[]> files)
        {
            SeedCalls.Add(packageName);
            return Task.CompletedTask;
        }

        public Task<bool> AppendRevisionFromUpstreamAsync(
            string packageName, IReadOnlyDictionary<string, byte[]> files, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    /// <summary>Records fetched pkgbases; fails or cancels for the configured packages.</summary>
    private sealed class FakeAurPackageSource : IAurPackageSource
    {
        public HashSet<string> FailFor { get; } = new(StringComparer.Ordinal);

        public CancellationTokenSource? CancelDuringFetch { get; init; }

        public async Task<IReadOnlyDictionary<string, byte[]>> FetchFilesAsync(
            string packageBase, CancellationToken ct = default)
        {
            if (CancelDuringFetch is not null)
                await CancelDuringFetch.CancelAsync();

            if (FailFor.Contains(packageBase))
                throw new InvalidOperationException("boom");

            return TestFiles.Text(("PKGBUILD", "pkgname=x\n"));
        }
    }

    /// <summary>Serves ListAsync with a fixed set of already-seeded names.</summary>
    private sealed class FakePackageRepository(IReadOnlyList<string> existing) : IPackageRepository
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default)
            => Task.FromResult(existing);

        public Task<long> CountAsync(CancellationToken ct = default)
            => Task.FromResult((long)existing.Count);

        public Task<IReadOnlyList<PackageIndexEntry>> ListIndexPageAsync(int skip, int take, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PackageIndexEntry>> ListIndexEntriesAsync(
            IReadOnlyCollection<string> names, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string packageName, CancellationToken ct = default)
            => Task.FromResult(existing.Contains(packageName, StringComparer.Ordinal));

        public Task<PackageDocument?> GetHeadAsync(string packageName, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<string?> GetHeadRevisionIdAsync(string packageName, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PackageRevisionContentDocument?> GetRevisionAsync(
            string packageName, string revisionId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(
            string packageName, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task InsertSeedAsync(
            PackageDocument doc, PackageRevisionContentDocument revision, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> AppendRevisionAsync(
            string packageName,
            PackageRevisionContentDocument revision,
            int maxRevisions,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<RevisionTrimResult> TrimExcessRevisionsAsync(int maxRevisions, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PackageSyncState>> ListSyncStatesAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task UpdateSyncStateAsync(
            IReadOnlyCollection<string> packageNames,
            string? upstreamHead,
            bool succeeded,
            string? errorMessage,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(string packageName, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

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

    private static DirectSeedWorker CreateWorker(
        PackageIndexStore store,
        IPackageRepository repo,
        FakeAurPackageSource source,
        IPackageService service,
        DirectSeedStatusStore status)
    {
        var seeder = new DirectPackageSeeder(repo, store, source, service);
        return new DirectSeedWorker(
            store,
            repo,
            seeder,
            status,
            Options.Create(new AtollOptions()),
            NullLogger<DirectSeedWorker>.Instance);
    }

    [Test]
    public async Task RunCycleAsync_EmptyIndex_ReportsIndexEmptyAndStartsNoCycle()
    {
        var status = new DirectSeedStatusStore(enabled: true);
        var worker = CreateWorker(
            IndexWithPackages(), new FakePackageRepository([]), new FakeAurPackageSource(), new FakeSeedService([]), status);

        var result = await worker.RunCycleAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);
        var snapshot = status.GetSnapshot();

        using (Assert.Multiple())
        {
            await Assert.That(result.Outcome).IsEqualTo(DirectSeedCycleOutcome.IndexEmpty);
            await Assert.That(snapshot.CyclesStarted).IsEqualTo(0);
        }
    }

    [Test]
    public async Task RunCycleAsync_NothingMissing_ReportsNothingMissingWithoutSeeding()
    {
        var status = new DirectSeedStatusStore(enabled: true);
        var service = new FakeSeedService([]);
        var worker = CreateWorker(IndexWithPackages(Meta("shelly")), new FakePackageRepository(["shelly"]), new FakeAurPackageSource(), service, status);

        var result = await worker.RunCycleAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(result.Outcome).IsEqualTo(DirectSeedCycleOutcome.NothingMissing);
            await Assert.That(service.SeedCalls).IsEmpty();
            await Assert.That(status.GetSnapshot().CyclesStarted).IsEqualTo(0);
        }
    }

    [Test]
    public async Task RunCycleAsync_MissingPackages_SeedsEachAndRecordsStatus()
    {
        var status = new DirectSeedStatusStore(enabled: true);
        var service = new FakeSeedService([]);
        var worker = CreateWorker(
            IndexWithPackages(Meta("kept"), Meta("one"), Meta("two")),
            new FakePackageRepository(["kept"]),
            new FakeAurPackageSource(),
            service,
            status);

        var result = await worker.RunCycleAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);
        var snapshot = status.GetSnapshot();

        using (Assert.Multiple())
        {
            await Assert.That(result.Outcome).IsEqualTo(DirectSeedCycleOutcome.Completed);
            await Assert.That(result.Seeded).IsEqualTo(2);
            await Assert.That(service.SeedCalls).IsEquivalentTo(new[] { "one", "two" });
            await Assert.That(snapshot.CyclesStarted).IsEqualTo(1);
            await Assert.That(snapshot.CyclesCompleted).IsEqualTo(1);
            await Assert.That(snapshot.Candidates).IsEqualTo(2);
            await Assert.That(snapshot.Seeded).IsEqualTo(2);
            await Assert.That(snapshot.Failed).IsEqualTo(0);
            await Assert.That(snapshot.AlreadyPresent).IsEqualTo(0);
            await Assert.That(snapshot.LastStartedUtc).IsNotNull();
            await Assert.That(snapshot.LastFinishedUtc).IsNotNull();
        }
    }

    [Test]
    public async Task RunCycleAsync_FailingFetch_RecordsFailureAndCompletesCycle()
    {
        var status = new DirectSeedStatusStore(enabled: true);
        var service = new FakeSeedService([]);
        var source = new FakeAurPackageSource();
        source.FailFor.Add("broken");
        var worker = CreateWorker(
            IndexWithPackages(Meta("broken"), Meta("fine")), new FakePackageRepository([]), source, service, status);

        var result = await worker.RunCycleAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);
        var snapshot = status.GetSnapshot();

        using (Assert.Multiple())
        {
            await Assert.That(result.Outcome).IsEqualTo(DirectSeedCycleOutcome.Completed);
            await Assert.That(result.Seeded).IsEqualTo(1);
            await Assert.That(service.SeedCalls).IsEquivalentTo(["fine"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(snapshot.Seeded).IsEqualTo(1);
            await Assert.That(snapshot.Failed).IsEqualTo(1);
            await Assert.That(snapshot.CyclesCompleted).IsEqualTo(1);
        }
    }

    [Test]
    public async Task RunCycleAsync_CancelledMidway_EndsCycleAndPairsCounters()
    {
        var status = new DirectSeedStatusStore(enabled: true);
        using var cts = new CancellationTokenSource();
        // The first seed succeeds and requests cancellation; the inter-package
        // Task.Delay then throws and the finally block still ends the cycle.
        var source = new FakeAurPackageSource { CancelDuringFetch = cts };
        var worker = CreateWorker(
            IndexWithPackages(Meta("one"), Meta("two")), new FakePackageRepository([]), source, new FakeSeedService([]), status);

        await Assert.That(() => worker.RunCycleAsync(TimeSpan.FromMilliseconds(1), cts.Token)).Throws<OperationCanceledException>();

        // BeginCycle ran, EndCycle ran in finally: counters stay paired even on cancellation.
        var snapshot = status.GetSnapshot();
        using (Assert.Multiple())
        {
            await Assert.That(snapshot.CyclesStarted).IsEqualTo(1);
            await Assert.That(snapshot.CyclesCompleted).IsEqualTo(1);
            await Assert.That(snapshot.Seeded).IsEqualTo(1);
        }
    }
}
