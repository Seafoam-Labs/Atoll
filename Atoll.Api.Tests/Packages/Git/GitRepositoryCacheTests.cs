using Atoll.Api.Services.Git;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Packages.Git;

public class GitRepositoryCacheTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task IsRevisionServable_SecurityDisabled_ServesEveryRevision()
    {
        using (Assert.Multiple())
        {
            await Assert.That(GitRepositoryCache.IsRevisionServable(false, null)).IsTrue();
            await Assert.That(GitRepositoryCache.IsRevisionServable(false, SecurityStatus.Pending)).IsTrue();
            await Assert.That(GitRepositoryCache.IsRevisionServable(false, SecurityStatus.Verified)).IsTrue();
            await Assert.That(GitRepositoryCache.IsRevisionServable(false, SecurityStatus.Flagged)).IsTrue();
            await Assert.That(GitRepositoryCache.IsRevisionServable(false, SecurityStatus.Error)).IsTrue();
        }
    }

    [Test]
    public async Task IsRevisionServable_SecurityEnabled_ServesOnlyVerifiedRevisions()
    {
        using (Assert.Multiple())
        {
            await Assert.That(GitRepositoryCache.IsRevisionServable(true, SecurityStatus.Verified)).IsTrue();
            await Assert.That(GitRepositoryCache.IsRevisionServable(true, SecurityStatus.Pending)).IsFalse();
            await Assert.That(GitRepositoryCache.IsRevisionServable(true, SecurityStatus.Flagged)).IsFalse();
            await Assert.That(GitRepositoryCache.IsRevisionServable(true, SecurityStatus.Error)).IsFalse();
            await Assert.That(GitRepositoryCache.IsRevisionServable(true, null)).IsFalse();
        }
    }

    [Test]
    public async Task ComputeHistoryMarker_SecurityDisabled_IgnoresScanStatuses()
    {
        var doc = TestDoc("rev-3", ("rev-1", T0), ("rev-2", T1), ("rev-3", T2));
        var statuses = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal)
        {
            ["rev-1"] = SecurityStatus.Flagged,
            ["rev-2"] = SecurityStatus.Verified,
            ["rev-3"] = SecurityStatus.Verified
        };

        var without = GitRepositoryCache.ComputeHistoryMarker(doc, false, null);
        var with = GitRepositoryCache.ComputeHistoryMarker(doc, false, statuses);

        using (Assert.Multiple())
        {
            await Assert.That(without).IsEqualTo("git-v5\nrev-3\nrev-1\nrev-2\nrev-3");
            await Assert.That(with).IsEqualTo(without);
        }
    }

    [Test]
    public async Task ComputeHistoryMarker_SecurityEnabled_ListsStatusesInMaterializationOrder()
    {
        // Revisions are stored newest-first; the marker must enumerate them in CreatedAt order.
        var doc = TestDoc("rev-3", ("rev-3", T2), ("rev-1", T0), ("rev-2", T1));
        var statuses = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal)
        {
            ["rev-1"] = SecurityStatus.Pending,
            ["rev-2"] = SecurityStatus.Verified,
            ["rev-3"] = SecurityStatus.Flagged
        };

        await Assert.That(GitRepositoryCache.ComputeHistoryMarker(doc, true, statuses)).IsEqualTo("git-v5\nrev-3\nrev-1:Pending\nrev-2:Verified\nrev-3:Flagged");
    }

    [Test]
    public async Task ComputeHistoryMarker_ScanStatusFlips_Changes()
    {
        var doc = TestDoc("rev-2", ("rev-1", T0), ("rev-2", T1));
        var flagged = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal)
        {
            ["rev-1"] = SecurityStatus.Flagged,
            ["rev-2"] = SecurityStatus.Verified
        };
        var verified = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal)
        {
            ["rev-1"] = SecurityStatus.Verified,
            ["rev-2"] = SecurityStatus.Verified
        };

        await Assert.That(GitRepositoryCache.ComputeHistoryMarker(doc, true, flagged)).IsNotEqualTo(GitRepositoryCache.ComputeHistoryMarker(doc, true, verified));
    }

    [Test]
    public async Task ComputeHistoryMarker_ScanDocumentAppearsOrDisappears_Changes()
    {
        var doc = TestDoc("rev-2", ("rev-1", T0), ("rev-2", T1));
        var full = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal)
        {
            ["rev-1"] = SecurityStatus.Pending,
            ["rev-2"] = SecurityStatus.Verified
        };
        var neverScanned = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal) { ["rev-2"] = SecurityStatus.Verified };

        await Assert.That(GitRepositoryCache.ComputeHistoryMarker(doc, true, full)).IsNotEqualTo(GitRepositoryCache.ComputeHistoryMarker(doc, true, neverScanned));
    }

    [Test]
    public async Task ComputeHistoryMarker_SecurityToggled_Changes()
    {
        var doc = TestDoc("rev-1", ("rev-1", T0));
        var statuses = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal) { ["rev-1"] = SecurityStatus.Verified };

        await Assert.That(GitRepositoryCache.ComputeHistoryMarker(doc, true, statuses)).IsNotEqualTo(GitRepositoryCache.ComputeHistoryMarker(doc, false, null));
    }

    [Test]
    public async Task ComputeHistoryMarker_RevisionAgesOut_Changes()
    {
        var withOldRevision = TestDoc("rev-2", ("rev-1", T0), ("rev-2", T1));
        var withoutOldRevision = TestDoc("rev-2", ("rev-2", T1));
        var statuses = new Dictionary<string, SecurityStatus>(StringComparer.Ordinal)
        {
            ["rev-1"] = SecurityStatus.Verified,
            ["rev-2"] = SecurityStatus.Verified
        };

        await Assert.That(GitRepositoryCache.ComputeHistoryMarker(withOldRevision, true, statuses)).IsNotEqualTo(GitRepositoryCache.ComputeHistoryMarker(withoutOldRevision, true, statuses));
    }

    private static PackageDocument TestDoc(string headRevisionId, params (string Id, DateTimeOffset At)[] revisions)
    {
        return new PackageDocument
        {
            Id = "pkg",
            PackageName = "pkg",
            CreatedAt = T0,
            UpdatedAt = T2,
            HeadRevisionId = headRevisionId,
            Revisions =
            [
                .. revisions
                    .Select(r => new PackageRevisionDocument { RevisionId = r.Id, CreatedAt = r.At })
            ]
        };
    }
}
