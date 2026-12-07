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
using Xunit;

namespace Atoll.Api.Tests.Security;

/// <summary>
///     Pins the lifetime contract between revisions and their scan rows against real Mongo:
///     revision eviction (append-time cap and startup compaction) cascades to
///     <c>package-security-scans</c>, and the read paths never publish a scan row whose
///     revision is gone. The defect lives in the delete plumbing, so fakes are not enough.
/// </summary>
[Trait("Category", "RequiresMongo")]
public sealed class ScanRowCascadeTests : IAsyncLifetime
{
    private readonly IMongoClient _client;
    private readonly string _database;
    private readonly MongoPackageRepository _packages;
    private readonly MongoPackageSecurityRepository _security;

    public ScanRowCascadeTests()
    {
        Assert.SkipUnless(MongoFixture.IsAvailable, $"Mongo unavailable: {MongoFixture.UnavailableReason}");

        _client = MongoRepositoryFactory.CreateClient();
        _database = MongoRepositoryFactory.NewDatabaseName();
        _packages = MongoRepositoryFactory.CreatePackageRepository(_client, _database);
        _security = MongoRepositoryFactory.CreatePackageSecurityRepository(_client, _database);
    }

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    [Fact]
    public async Task AppendRevisionFromUpstreamAsync_Eviction_DeletesPairedScanRows()
    {
        var ct = TestContext.Current.CancellationToken;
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

        Assert.Multiple(() =>
        {
            Assert.Null(evictedRevision);
            Assert.Null(evictedScan);
            Assert.Equal(3, scans.Count);
            Assert.Equal(
                head!.Revisions.Select(r => r.RevisionId).Order(StringComparer.Ordinal),
                scans.Select(s => s.RevisionId).Order(StringComparer.Ordinal),
                StringComparer.Ordinal);
            // Head invariant: exactly one head row, and it names the current head.
            var headRow = Assert.Single(scans, s => s.IsHead);
            Assert.Equal(head.HeadRevisionId, headRow.RevisionId);
        });
    }

    [Fact]
    public async Task CompactAsync_OverCap_DeletesPairedScanRows()
    {
        var ct = TestContext.Current.CancellationToken;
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

        Assert.Multiple(() =>
        {
            Assert.Equal(1, trimmed);
            Assert.Null(evictedScan);
            Assert.NotNull(retainedScan);
            Assert.Equal(5, scans.Count);
            Assert.Equal(
                head!.Revisions.Select(r => r.RevisionId).Order(StringComparer.Ordinal),
                scans.Select(s => s.RevisionId).Order(StringComparer.Ordinal),
                StringComparer.Ordinal);
            var headRow = Assert.Single(scans, s => s.IsHead);
            Assert.Equal(head.HeadRevisionId, headRow.RevisionId);
        });
    }

    [Fact]
    public async Task StrayScanRow_IsNotPublishedBySecurityHistoryOrPackagePage()
    {
        var ct = TestContext.Current.CancellationToken;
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

        Assert.Multiple(() =>
        {
            Assert.NotNull(history);
            Assert.Equal(["rev-2", "rev-1"], history.Revisions.Select(r => r.RevisionId), StringComparer.Ordinal);
            Assert.Null(phantom);
            Assert.NotNull(details);
            Assert.Equal(["rev-2", "rev-1"], details.Scans.Select(s => s.RevisionId), StringComparer.Ordinal);
        });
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
