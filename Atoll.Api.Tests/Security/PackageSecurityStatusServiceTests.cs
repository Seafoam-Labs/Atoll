using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Security;

public class PackageSecurityStatusServiceTests
{
    private readonly InMemoryPackageRepository _packages;
    private readonly InMemoryPackageSecurityRepository _security;
    private readonly PackageSecurityStatusService _service;
    private readonly int _policyVersion;

    public PackageSecurityStatusServiceTests()
    {
        _packages = new InMemoryPackageRepository();
        _security = new InMemoryPackageSecurityRepository();
        var scanner = new PkgBuildSecurityScanner();
        _policyVersion = scanner.PolicyVersion;
        _service = new PackageSecurityStatusService(_packages, _security, scanner);
    }

    private async Task SeedAsync(string package, string head, params string[] revisions)
    {
        await _packages.InsertSeedAsync(
            new PackageDocument
            {
                Id = package,
                PackageName = package,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                HeadRevisionId = head,
                Revisions =
                [
                    .. revisions.Select(revision => new PackageRevisionDocument
                    {
                        RevisionId = revision,
                        CreatedAt = DateTimeOffset.UtcNow,
                        Author = "test",
                        Message = "seed"
                    })
                ]
            },
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(package, head),
                PackageName = package,
                RevisionId = head,
                CreatedAt = DateTimeOffset.UtcNow,
                Author = "test",
                Message = "seed",
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
                {
                    ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test\n", size: 12)
                }
            }, TestContext.Current!.Execution.CancellationToken);
    }

    private async Task QueueAsync(string package, string revision, bool isHead)
    {
        await _security.MarkPendingAsync(package, revision, isHead, _policyVersion, TestContext.Current!.Execution.CancellationToken);
    }

    [Test]
    public async Task GetHistoryAsync_UnknownPackage_ReturnsNull()
    {
        await Assert.That(await _service.GetHistoryAsync("missing", TestContext.Current!.Execution.CancellationToken)).IsNull();
    }

    [Test]
    public async Task GetHistoryAsync_ScannedRevisions_ListsHeadFirstThenNewestScan()
    {
        await SeedAsync("pkg", "rev-1", "rev-1", "rev-2", "rev-3");
        await QueueAsync("pkg", "rev-1", true);
        await QueueAsync("pkg", "rev-2", false);
        await QueueAsync("pkg", "rev-3", false);

        // The head is scanned first, so it carries the oldest ScannedAt: IsHead must win.
        await _security.CompleteScanAsync("pkg", SecurityStatus.Verified);
        await _security.CompleteScanAsync("pkg", SecurityStatus.Verified);
        await _security.CompleteScanAsync("pkg", SecurityStatus.Flagged,
            new SecurityFinding("dangerous-command", FindingSeverity.High, "rm -rf", "rm -rf /", "PKGBUILD"));

        var history = await _service.GetHistoryAsync("pkg", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(history).IsNotNull();
        var tail = history.Revisions.Skip(1).Select(r => r.ScannedAt!.Value).ToArray();

        await Assert.That(history.Revisions.Select(r => r.RevisionId)).IsEquivalentTo(new[] { "rev-1", "rev-2", "rev-3" });
        using (Assert.Multiple())
        {
            await Assert.That(history.HeadRevisionId).IsEqualTo("rev-1");
            await Assert.That(history.Revisions[0].RevisionId).IsEqualTo("rev-1");
            await Assert.That(history.Revisions[0].IsHead).IsTrue();
            await Assert.That(history.Revisions[0].Status).IsEqualTo("Verified");
            await Assert.That(history.Revisions[0].FindingCount).IsEqualTo(0);
            await Assert.That(history.Revisions[1].RevisionId).IsEqualTo("rev-3");
            await Assert.That(history.Revisions[1].FindingCount).IsEqualTo(1);
            await Assert.That(tail).IsEquivalentTo(tail.OrderDescending(), CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task GetRevisionAsync_UnknownPackage_ReturnsNull()
    {
        await Assert.That(await _service.GetRevisionAsync("missing", "rev-1", TestContext.Current!.Execution.CancellationToken)).IsNull();
    }

    [Test]
    public async Task GetRevisionAsync_UnknownRevision_ReturnsNull()
    {
        await SeedAsync("pkg", "rev-1", "rev-1");

        await Assert.That(await _service.GetRevisionAsync("pkg", "rev-99", TestContext.Current!.Execution.CancellationToken)).IsNull();
    }

    [Test]
    public async Task GetHistoryAsync_StrayScanRow_IsExcluded()
    {
        await SeedAsync("pkg", "rev-1", "rev-1", "rev-2");
        await QueueAsync("pkg", "rev-1", true);
        await QueueAsync("pkg", "rev-2", false);
        // Orphan shape: a scan row whose revision is absent from the retained history.
        await QueueAsync("pkg", "rev-99", false);

        var history = await _service.GetHistoryAsync("pkg", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(history!.Revisions.Select(r => r.RevisionId)).IsEquivalentTo(["rev-1", "rev-2"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task GetRevisionAsync_StrayScanRow_ReturnsNull()
    {
        await SeedAsync("pkg", "rev-1", "rev-1");
        await QueueAsync("pkg", "rev-99", false);

        await Assert.That(await _service.GetRevisionAsync("pkg", "rev-99", TestContext.Current!.Execution.CancellationToken)).IsNull();
    }

    [Test]
    public async Task GetRevisionAsync_UnscannedRevision_ReportsPending()
    {
        await SeedAsync("pkg", "rev-1", "rev-1", "rev-2");

        var head = await _service.GetRevisionAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        var older = await _service.GetRevisionAsync("pkg", "rev-2", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(head).IsNotNull();
            await Assert.That(older).IsNotNull();
            await Assert.That(head.Status).IsEqualTo("Pending");
            await Assert.That(head.IsHead).IsTrue();
            await Assert.That(head.ScannedAt).IsNull();
            await Assert.That(head.FindingCount).IsEqualTo(0);
            await Assert.That(older.IsHead).IsFalse();
        }
    }

    [Test]
    public async Task QueueRescanAsync_UnknownPackage_ReturnsNull()
    {
        await Assert.That(await _service.QueueRescanAsync("missing", ct: TestContext.Current!.Execution.CancellationToken)).IsNull();
    }

    [Test]
    public async Task QueueRescanAsync_UnknownRevision_ReturnsNull()
    {
        await SeedAsync("pkg", "rev-1", "rev-1");

        await Assert.That(await _service.QueueRescanAsync("pkg", "rev-99", TestContext.Current!.Execution.CancellationToken)).IsNull();
        await Assert.That(await _security.GetHeadAsync("pkg", TestContext.Current!.Execution.CancellationToken)).IsNull();
    }

    [Test]
    public async Task QueueRescanAsync_NoRevisionGiven_QueuesHeadRevision()
    {
        await SeedAsync("pkg", "rev-1", "rev-1", "rev-2");

        var queued = await _service.QueueRescanAsync("pkg", ct: TestContext.Current!.Execution.CancellationToken);
        var scan = await _security.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(queued).IsEqualTo("rev-1");
            await Assert.That(scan).IsNotNull();
            await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(scan.IsHead).IsTrue();
            await Assert.That(scan.RequiredPolicyVersion).IsEqualTo(_policyVersion);
        }
    }

    [Test]
    public async Task QueueRescanAsync_VerifiedRevision_RequeuesAsPendingKeepingHeadFlag()
    {
        await SeedAsync("pkg", "rev-1", "rev-1", "rev-2");
        await QueueAsync("pkg", "rev-2", false);
        await _security.CompleteScanAsync("pkg", SecurityStatus.Verified);
        await Assert.That((await _security.GetAsync("pkg", "rev-2", TestContext.Current!.Execution.CancellationToken))!.Status).IsEqualTo(SecurityStatus.Verified);

        var queued = await _service.QueueRescanAsync("pkg", "rev-2", TestContext.Current!.Execution.CancellationToken);
        var scan = await _security.GetAsync("pkg", "rev-2", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(queued).IsEqualTo("rev-2");
            await Assert.That(scan!.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(scan.IsHead).IsFalse().Because("a non-head revision keeps its head flag");
        }
    }
}
