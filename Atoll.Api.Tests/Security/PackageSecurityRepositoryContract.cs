using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Persistence;

namespace Atoll.Api.Tests.Security;

public abstract class PackageSecurityRepositoryContract
{
    private protected abstract IPackageSecurityRepository CreateRepository();

    [Test]
    public async Task CompleteScanAsync_ClaimedScan_StampsPolicyVersionAndReturnsTrue()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var claim = await repo.TryClaimPendingScanAsync("owner1", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        var result = new ScanResult(SecurityStatus.Verified, []);
        var persisted = await repo.CompleteScanAsync("pkg", "rev-1", "owner1", result, policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        var scan = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(persisted).IsTrue();
        await Assert.That(scan).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Verified);
            await Assert.That(scan.PolicyVersion).IsEqualTo(2);
            await Assert.That(scan.RequiredPolicyVersion).IsEqualTo(2);
            await Assert.That(scan.ScannedAt).IsNotNull();
            await Assert.That(scan.LeaseOwner).IsNull();
            await Assert.That(scan.LeaseUntil).IsNull();
        }
    }

    [Test]
    public async Task MarkScanErrorAsync_ClaimedScan_StampsPolicyVersionAndReturnsTrue()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var claim = await repo.TryClaimPendingScanAsync("owner1", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        var persisted = await repo.MarkScanErrorAsync("pkg", "rev-1", "owner1", policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        var scan = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(persisted).IsTrue();
        await Assert.That(scan).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Error);
            await Assert.That(scan.PolicyVersion).IsEqualTo(2);
            await Assert.That(scan.RequiredPolicyVersion).IsEqualTo(2);
            await Assert.That(scan.ScannedAt).IsNotNull();
            await Assert.That(scan.LeaseOwner).IsNull();
            await Assert.That(scan.LeaseUntil).IsNull();
        }
    }

    [Test]
    public async Task MarkPendingAsync_ScannedRevision_ResetsPolicyVersionAndFindings()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var claim = await repo.TryClaimPendingScanAsync("owner1", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        var findings = new List<SecurityFinding>
        {
            new("rule-1", FindingSeverity.High, "msg", "snip", "PKGBUILD")
        };
        await repo.CompleteScanAsync("pkg", "rev-1", "owner1", new ScanResult(SecurityStatus.Flagged, findings), policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        // Reset via MarkPendingAsync
        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        var scan = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(scan).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(scan.PolicyVersion).IsNull();
            await Assert.That(scan.RequiredPolicyVersion).IsEqualTo(2);
            await Assert.That(scan.Findings).IsEmpty();
            await Assert.That(scan.ScannedAt).IsNull();
            await Assert.That(scan.LeaseOwner).IsNull();
            await Assert.That(scan.LeaseUntil).IsNull();
        }
    }

    [Test]
    public async Task MarkPendingAsync_LowerRequiredPolicyVersion_KeepsExistingRequirement()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        var scan = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(scan!.RequiredPolicyVersion).IsEqualTo(3);
    }

    [Test]
    public async Task EnsurePendingAsync_AlreadyPending_KeepsOriginalRequirement()
    {
        var repo = CreateRepository();

        await repo.EnsurePendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await repo.EnsurePendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 5, ct: TestContext.Current!.Execution.CancellationToken);

        var scan = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(scan).IsNotNull();
        await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(scan.RequiredPolicyVersion).IsEqualTo(2);
    }

    [Test]
    public async Task TryClaimPendingScanAsync_OlderWorkerPolicy_ReturnsNullAndNewerClaims()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);

        var staleClaim = await repo.TryClaimPendingScanAsync("v2-worker", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(staleClaim).IsNull();

        var claim = await repo.TryClaimPendingScanAsync("v3-worker", TimeSpan.FromMinutes(1), workerPolicyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        var persisted = await repo.CompleteScanAsync("pkg", "rev-1", "v3-worker", new ScanResult(SecurityStatus.Verified, []), policyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(persisted).IsTrue();
    }

    [Test]
    public async Task RequeueOutdatedAsync_PolicyRaise_FencesInFlightClaimFromOlderWorker()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var claim = await repo.TryClaimPendingScanAsync("v2-worker", TimeSpan.FromMinutes(10), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        var requeued = await repo.RequeueOutdatedAsync(3, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(requeued).IsEqualTo(1);

        var afterRaise = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        using (Assert.Multiple())
        {
            await Assert.That(afterRaise!.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(afterRaise.RequiredPolicyVersion).IsEqualTo(3);
            await Assert.That(afterRaise.LeaseOwner).IsNull();
            await Assert.That(afterRaise.LeaseUntil).IsNull();
        }

        var completionRejected = await repo.CompleteScanAsync("pkg", "rev-1", "v2-worker", new ScanResult(SecurityStatus.Verified, []), policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var errorRejected = await repo.MarkScanErrorAsync("pkg", "rev-1", "v2-worker", policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        using (Assert.Multiple())
        {
            await Assert.That(completionRejected).IsFalse().Because("late v2 completion is rejected");
            await Assert.That(errorRejected).IsFalse().Because("late v2 error is rejected");
        }

        var stillPending = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(stillPending!.Status).IsEqualTo(SecurityStatus.Pending);

        var reclaimer = await repo.TryClaimPendingScanAsync("v3-worker", TimeSpan.FromMinutes(1), workerPolicyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(reclaimer).IsNotNull();
        var persisted = await repo.CompleteScanAsync("pkg", "rev-1", "v3-worker", new ScanResult(SecurityStatus.Verified, []), policyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(persisted).IsTrue();
    }

    [Test]
    public async Task CompleteScanAsync_AfterLeaseRelease_RejectsCompletionAndError()
    {
        var repo = CreateRepository();

        await repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var claim = await repo.TryClaimPendingScanAsync("owner1", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        await repo.ReleaseScanClaimAsync("pkg", "rev-1", "owner1", TestContext.Current!.Execution.CancellationToken);
        var completion = await repo.CompleteScanAsync("pkg", "rev-1", "owner1", new ScanResult(SecurityStatus.Verified, []), policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        var error = await repo.MarkScanErrorAsync("pkg", "rev-1", "owner1", policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(completion).IsFalse();
            await Assert.That(error).IsFalse();
        }

        var scan = await repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(scan!.Status).IsEqualTo(SecurityStatus.Pending);
    }

    [Test]
    public async Task RequeueOutdatedAsync_OlderPolicyVersions_RequeuesAndPreservesCurrentOrNewer()
    {
        var repo = CreateRepository();

        // 1. Verified scan from an older policy
        await repo.MarkPendingAsync("legacy-verified", "rev-1", true, requiredPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);
        _ = await repo.TryClaimPendingScanAsync("o1", TimeSpan.FromMinutes(1), workerPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);
        await repo.CompleteScanAsync("legacy-verified", "rev-1", "o1", new ScanResult(SecurityStatus.Verified, []), policyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);

        await repo.MarkPendingAsync("legacy-flagged", "rev-1", true, requiredPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);
        _ = await repo.TryClaimPendingScanAsync("o2", TimeSpan.FromMinutes(1), workerPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);
        var findings = new List<SecurityFinding> { new("old-rule", FindingSeverity.Medium, "old finding", "", "PKGBUILD") };
        await repo.CompleteScanAsync("legacy-flagged", "rev-1", "o2", new ScanResult(SecurityStatus.Flagged, findings), policyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);

        // 3. Error from an older policy
        await repo.MarkPendingAsync("v1-error", "rev-1", false, requiredPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);
        _ = await repo.TryClaimPendingScanAsync("o3", TimeSpan.FromMinutes(1), workerPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);
        await repo.MarkScanErrorAsync("v1-error", "rev-1", "o3", policyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);

        // 4. Document scanned under the current policy
        await repo.MarkPendingAsync("v2-verified", "rev-1", true, requiredPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        _ = await repo.TryClaimPendingScanAsync("o4", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await repo.CompleteScanAsync("v2-verified", "rev-1", "o4", new ScanResult(SecurityStatus.Verified, []), policyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);

        // 5. Document produced by a newer worker during a rolling deployment
        await repo.MarkPendingAsync("v3-verified", "rev-1", true, requiredPolicyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);
        _ = await repo.TryClaimPendingScanAsync("o5", TimeSpan.FromMinutes(1), workerPolicyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);
        await repo.CompleteScanAsync("v3-verified", "rev-1", "o5", new ScanResult(SecurityStatus.Verified, []), policyVersion: 3, ct: TestContext.Current!.Execution.CancellationToken);

        // 6. Pending scan with an outdated requirement
        await repo.MarkPendingAsync("already-pending", "rev-1", true, requiredPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);

        // Requeue outdated with current version 2
        var requeued = await repo.RequeueOutdatedAsync(2, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(requeued).IsEqualTo(4);

        // Verify status resets
        var doc1 = await repo.GetAsync("legacy-verified", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc1!.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(doc1.PolicyVersion).IsNull();
        await Assert.That(doc1.RequiredPolicyVersion).IsEqualTo(2);
        await Assert.That(doc1.ScannedAt).IsNull();

        var doc2 = await repo.GetAsync("legacy-flagged", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc2!.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(doc2.PolicyVersion).IsNull();
        await Assert.That(doc2.Findings).IsEmpty();

        var doc3 = await repo.GetAsync("v1-error", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc3!.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(doc3.PolicyVersion).IsNull();
        await Assert.That(doc3.IsHead).IsFalse();

        var doc6 = await repo.GetAsync("already-pending", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc6!.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(doc6.RequiredPolicyVersion).IsEqualTo(2);

        var doc4 = await repo.GetAsync("v2-verified", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc4!.Status).IsEqualTo(SecurityStatus.Verified);
        await Assert.That(doc4.PolicyVersion).IsEqualTo(2);

        var doc5 = await repo.GetAsync("v3-verified", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc5!.Status).IsEqualTo(SecurityStatus.Verified);
        await Assert.That(doc5.PolicyVersion).IsEqualTo(3);

        // Idempotency
        var requeuedAgain = await repo.RequeueOutdatedAsync(2, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(requeuedAgain).IsEqualTo(0);
    }

    [Test]
    public async Task RequeueOutdatedAsync_RequirementNewerThanTarget_RequeuesNothing()
    {
        var repo = CreateRepository();

        // Completed result produced by a v4 worker.
        await repo.MarkPendingAsync("done-v4", "rev-1", true, requiredPolicyVersion: 4, ct: TestContext.Current!.Execution.CancellationToken);
        _ = await repo.TryClaimPendingScanAsync("o1", TimeSpan.FromMinutes(1), workerPolicyVersion: 4, ct: TestContext.Current!.Execution.CancellationToken);
        await repo.CompleteScanAsync("done-v4", "rev-1", "o1", new ScanResult(SecurityStatus.Verified, []), policyVersion: 4, ct: TestContext.Current!.Execution.CancellationToken);
        // Pending work already raised to v4 by a newer reconciler.
        await repo.MarkPendingAsync("pending-v4", "rev-1", true, requiredPolicyVersion: 4, ct: TestContext.Current!.Execution.CancellationToken);

        var requeued = await repo.RequeueOutdatedAsync(3, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(requeued).IsEqualTo(0);

        var pending = await repo.GetAsync("pending-v4", "rev-1", TestContext.Current!.Execution.CancellationToken);
        var done = await repo.GetAsync("done-v4", "rev-1", TestContext.Current!.Execution.CancellationToken);
        using (Assert.Multiple())
        {
            await Assert.That(pending!.RequiredPolicyVersion).IsEqualTo(4);
            await Assert.That(pending.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(done!.RequiredPolicyVersion).IsEqualTo(4);
            await Assert.That(done.Status).IsEqualTo(SecurityStatus.Verified);
            await Assert.That(done.PolicyVersion).IsEqualTo(4);
        }
    }

    [Test]
    public async Task DeleteRevisionsAsync_EvictedIds_RemovesOnlyThoseRows()
    {
        var repo = CreateRepository();
        var ct = TestContext.Current!.Execution.CancellationToken;
        await repo.MarkPendingAsync("pkg", "rev-1", false, requiredPolicyVersion: 1, ct: ct);
        await repo.MarkPendingAsync("pkg", "rev-2", false, requiredPolicyVersion: 1, ct: ct);
        await repo.MarkPendingAsync("pkg", "rev-3", true, requiredPolicyVersion: 1, ct: ct);
        await repo.MarkPendingAsync("other", "rev-1", true, requiredPolicyVersion: 1, ct: ct);

        // Unknown ids are tolerated; the empty list is a no-op.
        await repo.DeleteRevisionsAsync("pkg", ["rev-1", "rev-2", "missing"], ct);
        await repo.DeleteRevisionsAsync("pkg", [], ct);

        var deleted = await repo.GetAsync("pkg", "rev-1", ct);
        var retained = await repo.GetAsync("pkg", "rev-3", ct);
        var otherPackage = await repo.GetAsync("other", "rev-1", ct);
        using (Assert.Multiple())
        {
            await Assert.That(deleted).IsNull();
            await Assert.That(retained).IsNotNull();
            await Assert.That(otherPackage).IsNotNull();
        }
    }
}
