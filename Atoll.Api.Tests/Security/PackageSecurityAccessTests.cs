using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Security;

public class PackageSecurityAccessTests
{
    private static async Task SeedPackageAsync(InMemoryPackageRepository packages)
    {
        var now = DateTimeOffset.UtcNow;
        await packages.InsertSeedAsync(
            new PackageDocument
            {
                Id = "pkg",
                PackageName = "pkg",
                CreatedAt = now,
                UpdatedAt = now,
                HeadRevisionId = "rev-1",
                Revisions = [new PackageRevisionDocument { RevisionId = "rev-1", CreatedAt = now }]
            },
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId("pkg", "rev-1"),
                PackageName = "pkg",
                RevisionId = "rev-1",
                CreatedAt = now
            }, TestContext.Current!.Execution.CancellationToken);
    }

    private static PackageSecurityAccess Create(
        InMemoryPackageRepository packages,
        InMemoryPackageSecurityRepository security,
        bool enabled = true)
    {
        var options = Options.Create(new AtollOptions { Security = new SecurityOptions { Enabled = enabled } });
        return new PackageSecurityAccess(packages, security, options);
    }

    [Test]
    [Arguments(SecurityStatus.Verified, true, null)]
    [Arguments(SecurityStatus.Pending, false, SecurityAccessReasonCodes.Pending)]
    [Arguments(SecurityStatus.Flagged, false, SecurityAccessReasonCodes.Flagged)]
    [Arguments(SecurityStatus.Error, false, SecurityAccessReasonCodes.Error)]
    public async Task CheckAsync_ScanStatus_EnforcesAllowAndReasonCode(SecurityStatus status, bool allowed, string? reason)
    {
        var packages = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        await SeedPackageAsync(packages);
        await security.ScanRevisionAsync("pkg", "rev-1", status);

        var access = Create(packages, security);
        var result1 = await access.CheckAsync("pkg", ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result1.Allowed).IsEqualTo(allowed);
        await Assert.That(result1.ReasonCode).IsEqualTo(reason);
    }

    [Test]
    public async Task CheckAsync_MissingScan_BlockedAsPending()
    {
        var packages = new InMemoryPackageRepository();
        await SeedPackageAsync(packages);

        var result = await Create(packages, new InMemoryPackageSecurityRepository()).CheckAsync("pkg", ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Allowed).IsFalse();
        await Assert.That(result.ReasonCode).IsEqualTo(SecurityAccessReasonCodes.Pending);
    }

    [Test]
    public async Task CheckAsync_SecurityDisabled_AllowsPendingRevision()
    {
        var packages = new InMemoryPackageRepository();
        await SeedPackageAsync(packages);
        var security = new InMemoryPackageSecurityRepository();
        await security.MarkPendingAsync("pkg", "rev-1", true, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);

        var result = await Create(packages, security, false).CheckAsync("pkg", ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Allowed).IsTrue();
    }

    [Test]
    public async Task CheckAsync_FlaggedRevision_BlocksRevisionAndHead()
    {
        var packages = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        await SeedPackageAsync(packages);
        await packages.AppendRevisionAsync("pkg", new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId("pkg", "rev-2"),
                PackageName = "pkg",
                RevisionId = "rev-2",
                CreatedAt = DateTimeOffset.UtcNow,
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            }, 10, TestContext.Current!.Execution.CancellationToken);

        await security.MarkPendingAsync("pkg", "rev-1", false, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        await security.MarkPendingAsync("pkg", "rev-2", true, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        await security.CompleteScanAsync("pkg", SecurityStatus.Verified);
        await security.CompleteScanAsync("pkg", SecurityStatus.Flagged);

        var access = Create(packages, security);

        var flagged = await access.CheckAsync("pkg", "rev-2", TestContext.Current!.Execution.CancellationToken);
        var clean = await access.CheckAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        var head = await access.CheckAsync("pkg", ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(flagged.Allowed).IsFalse();
            await Assert.That(flagged.ReasonCode).IsEqualTo(SecurityAccessReasonCodes.Flagged);
            await Assert.That(clean.Allowed).IsTrue();
            await Assert.That(head.Allowed).IsFalse();
            await Assert.That(head.ReasonCode).IsEqualTo(SecurityAccessReasonCodes.Flagged);
        }
    }

    [Test]
    public async Task CheckAsync_UnknownRevision_BlockedAsPending()
    {
        var packages = new InMemoryPackageRepository();
        await SeedPackageAsync(packages);

        var result = await Create(packages, new InMemoryPackageSecurityRepository()).CheckAsync("pkg", "rev-missing", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Allowed).IsFalse();
        await Assert.That(result.ReasonCode).IsEqualTo(SecurityAccessReasonCodes.Pending);
    }

    [Test]
    public async Task CheckAsync_UnknownPackage_Allowed()
    {
        var result = await Create(new InMemoryPackageRepository(), new InMemoryPackageSecurityRepository()).CheckAsync("missing", ct: TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Allowed).IsTrue();
    }
}
