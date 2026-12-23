using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Persistence;
using Atoll.Api.Services.Ui;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Security;

/// <summary>
///     Pins the lifetime contract between revisions and their scan rows against real Mongo:
///     revision eviction (append-time cap and startup compaction) cascades to
///     <c>package-security-scans</c>, and the read paths never publish a scan row whose
///     revision is gone. The defect lives in the delete plumbing, so fakes are not enough.
/// </summary>
[Property("Category", "RequiresMongo")]
[ClassDataSource<MongoFixture>(Shared = SharedType.PerAssembly)]
public sealed class ScanRowCascadeTests
{
    private readonly MongoFixture _fixture;
    private IMongoClient _client = null!;
    private string _database = null!;
    private MongoPackageRepository _packages = null!;
    private MongoPackageSecurityRepository _security = null!;

    public ScanRowCascadeTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    [Before(Test)]
    public void Initialize()
    {
        if (!_fixture.IsAvailable)
            Skip.Test($"Mongo unavailable: {_fixture.UnavailableReason}");

        _client = MongoRepositoryFactory.CreateClient(_fixture);
        _database = MongoRepositoryFactory.NewDatabaseName();
        _packages = MongoRepositoryFactory.CreatePackageRepository(_fixture, _client, _database);
        _security = MongoRepositoryFactory.CreatePackageSecurityRepository(_fixture, _client, _database);
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_client is not null)
            await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    [Test]
    public async Task AppendRevisionFromUpstreamAsync_Eviction_DeletesPairedScanRows()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        var service = CreatePackageService(maxRevisions: 3);
        await service.SeedFilesAsync("shelly", Files(0));
        await service.AppendRevisionFromUpstreamAsync("shelly", Files(1), ct);
        await service.AppendRevisionFromUpstreamAsync("shelly", Files(2), ct);

        var full = await _packages.GetHeadAsync("shelly", ct);
        var oldest = full!.Revisions[^1].RevisionId; // evicted by the next append

        await service.AppendRevisionFromUpstreamAsync("shelly", Files(3), ct);

        var head = await _packages.GetHeadAsync("shelly", ct);
        var scans = await _security.ListForPackageAsync("shelly", ct);
        var evictedRevision = await _packages.GetRevisionAsync("shelly", oldest, ct);
        var evictedScan = await _security.GetAsync("shelly", oldest, ct);

        using (Assert.Multiple())
        {
            await Assert.That(evictedRevision).IsNull();
            await Assert.That(evictedScan).IsNull();
            await Assert.That(scans.Count).IsEqualTo(3);
            await Assert.That(scans.Select(s => s.RevisionId).Order(StringComparer.Ordinal))
                .IsEquivalentTo(head!.Revisions.Select(r => r.RevisionId).Order(StringComparer.Ordinal), CollectionOrdering.Matching)
                .Using(StringComparer.Ordinal);
            // Head invariant: exactly one head row, and it names the current head.
            var headRow = await Assert.That(scans).HasSingleItem(s => s.IsHead);
            await Assert.That(headRow.RevisionId).IsEqualTo(head.HeadRevisionId);
        }
    }

    [Test]
    public async Task CompactAsync_OverCap_DeletesPairedScanRows()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await SeedWithHistoryAsync("shelly", revisionCount: 7, ct);
        var worker = new PackageRevisionCompactionWorker(
            _packages, _security,
            Options.Create(new AtollOptions { Mongo = new MongoOptions { MaxRevisions = 5 } }),
            NullLogger<PackageRevisionCompactionWorker>.Instance);

        var trimmed = await worker.CompactAsync(ct);

        var head = await _packages.GetHeadAsync("shelly", ct);
        var scans = await _security.ListForPackageAsync("shelly", ct);
        var evictedScan = await _security.GetAsync("shelly", "rev-2", ct);
        var retainedScan = await _security.GetAsync("shelly", "rev-3", ct);

        using (Assert.Multiple())
        {
            await Assert.That(trimmed).IsEqualTo(1);
            await Assert.That(evictedScan).IsNull();
            await Assert.That(retainedScan).IsNotNull();
            await Assert.That(scans.Count).IsEqualTo(5);
            await Assert.That(scans.Select(s => s.RevisionId).Order(StringComparer.Ordinal))
                .IsEquivalentTo(head!.Revisions.Select(r => r.RevisionId).Order(StringComparer.Ordinal), CollectionOrdering.Matching)
                .Using(StringComparer.Ordinal);
            var headRow = await Assert.That(scans).HasSingleItem(s => s.IsHead);
            await Assert.That(headRow.RevisionId).IsEqualTo(head.HeadRevisionId);
        }
    }

    [Test]
    public async Task StrayScanRow_IsNotPublishedBySecurityHistoryOrPackagePage()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        const string name = "shelly-bin";
        await SeedWithHistoryAsync(name, revisionCount: 2, ct);
        // The orphan shape eviction used to leave behind: a scan row with no revision document
        // and no history entry, inserted directly rather than through any app write path.
        await _security.MarkPendingAsync(name, "phantom-rev", false, requiredPolicyVersion: 1, ct);

        var statusService = new PackageSecurityStatusService(_packages, _security, new PkgBuildSecurityScanner());
        var history = await statusService.GetHistoryAsync(name, ct);
        var phantom = await statusService.GetRevisionAsync(name, "phantom-rev", ct);

        var store = new PackageIndexStore();
        store.Replace(TestData.LoadSampleIndexes());
        var detailsService = new PackageDetailsService(
            store, _packages, _security,
            new PackageSecurityAccess(_packages, _security, Options.Create(new AtollOptions())),
            new FakeTextDiffer());
        var details = await detailsService.GetAsync(name, null, ct);

        using (Assert.Multiple())
        {
            await Assert.That(history).IsNotNull();
            await Assert.That(history.Revisions.Select(r => r.RevisionId)).IsEquivalentTo(["rev-2", "rev-1"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(phantom).IsNull();
            await Assert.That(details).IsNotNull();
            await Assert.That(details.Scans.Select(s => s.RevisionId)).IsEquivalentTo(["rev-2", "rev-1"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    private PackageService CreatePackageService(int maxRevisions)
    {
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = maxRevisions }
        });
        return new PackageService(
            _packages, options, _security, new PkgBuildSecurityScanner(),
            new GitRepositoryCache(_packages, _security, options, NullLogger<GitRepositoryCache>.Instance),
            TestHybridCache.New(), new PackageIndexStore());
    }

    private static IReadOnlyDictionary<string, byte[]> Files(int version)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = $"pkgname=shelly\npkgver=1.{version}\n"
        }.AsByteFiles();
    }

    /// <summary>Seeds rev-1 and appends up to rev-<paramref name="revisionCount"/> without trimming, marking each scan pending.</summary>
    private async Task SeedWithHistoryAsync(string packageName, int revisionCount, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await _packages.InsertSeedAsync(
            new PackageDocument
            {
                Id = packageName,
                PackageName = packageName,
                CreatedAt = now,
                UpdatedAt = now,
                HeadRevisionId = "rev-1",
                Revisions = [RevisionEntry("rev-1", now)]
            },
            RevisionContent(packageName, "rev-1"), ct);
        await _security.MarkPendingAsync(packageName, "rev-1", revisionCount == 1, requiredPolicyVersion: 1, ct);

        for (var i = 2; i <= revisionCount; i++)
        {
            await _packages.AppendRevisionAsync(packageName, RevisionContent(packageName, $"rev-{i}"), maxRevisions: 100, ct);
            await _security.MarkPendingAsync(packageName, $"rev-{i}", i == revisionCount, requiredPolicyVersion: 1, ct);
        }
    }

    private static PackageRevisionDocument RevisionEntry(string revisionId, DateTimeOffset createdAt)
    {
        return new PackageRevisionDocument
        {
            RevisionId = revisionId,
            CreatedAt = createdAt,
            Author = "test",
            Message = revisionId
        };
    }

    private static PackageRevisionContentDocument RevisionContent(string packageName, string revisionId)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId(packageName, revisionId),
            PackageName = packageName,
            RevisionId = revisionId,
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = revisionId,
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        };
    }
}
