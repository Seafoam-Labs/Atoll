using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Packages;

public class PackageRevisionCompactionWorkerTests
{
    private static PackageRevisionCompactionWorker CreateWorker(
        InMemoryPackageRepository repo,
        int maxRevisions,
        InMemoryPackageSecurityRepository? security = null)
    {
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxRevisions = maxRevisions }
        });
        return new PackageRevisionCompactionWorker(
            repo, security ?? new InMemoryPackageSecurityRepository(), options,
            NullLogger<PackageRevisionCompactionWorker>.Instance);
    }

    /// <summary>Seeds rev-1 and appends rev-2 up to rev-<paramref name="revisionCount"/> without trimming.</summary>
    private static async Task SeedWithHistoryAsync(InMemoryPackageRepository repo, int revisionCount)
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        await repo.InsertSeedAsync(
            new PackageDocument
            {
                Id = "shelly",
                PackageName = "shelly",
                CreatedAt = now,
                UpdatedAt = now,
                HeadRevisionId = "rev-1",
                Revisions =
                [
                    new PackageRevisionDocument
                    {
                        RevisionId = "rev-1",
                        CreatedAt = now,
                        Author = "test",
                        Message = "seed"
                    }
                ]
            },
            RevisionContent("rev-1"), ct);

        for (var i = 2; i <= revisionCount; i++)
            await repo.AppendRevisionAsync("shelly", RevisionContent($"rev-{i}"), maxRevisions: 100, ct);
    }

    private static PackageRevisionContentDocument RevisionContent(string revisionId)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId("shelly", revisionId),
            PackageName = "shelly",
            RevisionId = revisionId,
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = revisionId,
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        };
    }

    [Test]
    public async Task CompactAsync_OverMaxRevisions_TrimsHistoryAndDeletesEvictedRevisions()
    {
        var repo = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        await SeedWithHistoryAsync(repo, revisionCount: 7);
        for (var i = 1; i <= 7; i++)
            await security.MarkPendingAsync("shelly", $"rev-{i}", i == 7, requiredPolicyVersion: 1,
                TestContext.Current!.Execution.CancellationToken);
        var worker = CreateWorker(repo, maxRevisions: 5, security);

        var trimmed = await worker.CompactAsync(TestContext.Current!.Execution.CancellationToken);

        var head = await repo.GetHeadAsync("shelly", TestContext.Current!.Execution.CancellationToken);
        var evicted = await repo.GetRevisionAsync("shelly", "rev-2", TestContext.Current!.Execution.CancellationToken);
        var retained = await repo.GetRevisionAsync("shelly", "rev-3", TestContext.Current!.Execution.CancellationToken);
        var evictedScan = await security.GetAsync("shelly", "rev-2", TestContext.Current!.Execution.CancellationToken);
        var retainedScan = await security.GetAsync("shelly", "rev-3", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(trimmed).IsEqualTo(1);
            await Assert.That(head).IsNotNull();
            await Assert.That(head.Revisions.Select(r => r.RevisionId)).IsEquivalentTo(["rev-7", "rev-6", "rev-5", "rev-4", "rev-3"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(head.HeadRevisionId).IsEqualTo("rev-7");
            await Assert.That(evicted).IsNull();
            await Assert.That(retained).IsNotNull();
            // Scan rows cascade with the revision documents they describe.
            await Assert.That(evictedScan).IsNull();
            await Assert.That(retainedScan).IsNotNull();
        }
    }

    [Test]
    public async Task CompactAsync_AtMaxRevisions_LeavesPackageUntouched()
    {
        var repo = new InMemoryPackageRepository();
        await SeedWithHistoryAsync(repo, revisionCount: 5);
        var worker = CreateWorker(repo, maxRevisions: 5);

        var trimmed = await worker.CompactAsync(TestContext.Current!.Execution.CancellationToken);

        var head = await repo.GetHeadAsync("shelly", TestContext.Current!.Execution.CancellationToken);
        var oldest = await repo.GetRevisionAsync("shelly", "rev-1", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(trimmed).IsEqualTo(0);
            await Assert.That(head!.Revisions.Count).IsEqualTo(5);
            await Assert.That(oldest).IsNotNull();
        }
    }

    [Test]
    public async Task StartAsync_Startup_RunsCompactionPass()
    {
        var repo = new InMemoryPackageRepository();
        await SeedWithHistoryAsync(repo, revisionCount: 7);
        var worker = CreateWorker(repo, maxRevisions: 5);

        await worker.StartAsync(TestContext.Current!.Execution.CancellationToken);
        // ExecuteAsync starts on the calling thread and would keep running past StartAsync at its
        // first incomplete await; awaiting the task keeps StopAsync from cancelling it before it trims.
        await worker.ExecuteTask!;
        await worker.StopAsync(TestContext.Current!.Execution.CancellationToken);

        var head = await repo.GetHeadAsync("shelly", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(head!.Revisions.Count).IsEqualTo(5);
    }
}
