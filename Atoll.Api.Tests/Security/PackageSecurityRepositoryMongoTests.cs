using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Persistence;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Atoll.Api.Tests.Security;

[Property("Category", "RequiresMongo")]
[ClassDataSource<MongoFixture>(Shared = SharedType.PerAssembly)]
[InheritsTests]
public sealed class PackageSecurityRepositoryMongoTests : PackageSecurityRepositoryContract{
    /// <summary>The index set <see cref="MongoPackageSecurityRepository" /> leaves behind, including the primary key.</summary>
    private static readonly string[] EnsuredIndexNames =
    [
        "_id_",
        "status_1_requiredPolicyVersion_1_leaseUntil_1",
        "packageName_1_isHead_1",
        "isHead_1_status_1_packageName_1"
    ];

    private readonly MongoFixture _fixture;
    private IMongoClient _client = null!;
    private string _database = null!;
    private MongoPackageSecurityRepository _repo = null!;

    public PackageSecurityRepositoryMongoTests(MongoFixture fixture)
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
        _repo = MongoRepositoryFactory.CreatePackageSecurityRepository(_fixture, _client, _database);
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_client is not null)
            await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    private IMongoCollection<PackageSecurityScanDocument> Scans =>
        _client.GetDatabase(_database).GetCollection<PackageSecurityScanDocument>("package-security-scans");

    private protected override IPackageSecurityRepository CreateRepository()
    {
        return NewRepository();
    }

    private MongoPackageSecurityRepository NewRepository()
    {
        return MongoRepositoryFactory.CreatePackageSecurityRepository(_fixture, _client, _database);
    }

    private async Task<string[]> IndexNamesAsync()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        using var cursor = await Scans.Indexes.ListAsync(ct);
        var indexes = await cursor.ToListAsync(ct);
        return indexes.Select(index => index["name"].AsString).ToArray();
    }

    [Test]
    public async Task Constructor_SupersededIndexesFromOlderDeployment_DropsThem()
    {
        // Recreate the shapes earlier releases ensured: the pre-policy-aware claim index, the
        // packageName duplicate of the compound head index, and the narrow head-status index.
        var keys = Builders<PackageSecurityScanDocument>.IndexKeys;
        foreach (var superseded in new[]
                 {
                     keys.Ascending(x => x.Status).Ascending(x => x.LeaseUntil),
                     keys.Ascending(x => x.PackageName),
                     keys.Ascending(x => x.IsHead).Ascending(x => x.Status)
                 })
        {
            await Scans.Indexes.CreateOneAsync(new CreateIndexModel<PackageSecurityScanDocument>(superseded), cancellationToken: TestContext.Current!.Execution.CancellationToken);
        }

        await Assert.That(new HashSet<string>(await IndexNamesAsync(), StringComparer.Ordinal)).IsSupersetOf(new HashSet<string>(StringComparer.Ordinal) { "packageName_1", "isHead_1_status_1" });

        NewRepository();

        await Assert.That(await IndexNamesAsync()).IsEquivalentTo(EnsuredIndexNames);
    }

    [Test]
    public async Task Constructor_SupersededIndexesAlreadyAbsent_ConvergesIdempotently()
    {
        NewRepository();

        // A second startup (or a fresh database) finds nothing to drop and must converge on the
        // same index set rather than fail on the missing indexes.
        NewRepository();

        await Assert.That(await IndexNamesAsync()).IsEquivalentTo(EnsuredIndexNames);
    }

    [Test]
    public async Task ClaimAndComplete_WorkQueueDates_AreStoredAsBsonDates()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await _repo.MarkPendingAsync("pkg", "rev-1", true, requiredPolicyVersion: 2, ct);
        var claim = await _repo.TryClaimPendingScanAsync("owner1", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct);
        await Assert.That(claim).IsNotNull();

        var rawScans = _client.GetDatabase(_database).GetCollection<BsonDocument>("package-security-scans");
        var leased = await rawScans.Find(Builders<BsonDocument>.Filter.Eq("_id", "pkg:rev-1")).FirstAsync(ct);

        await _repo.CompleteScanAsync("pkg", "rev-1", "owner1", new ScanResult(SecurityStatus.Verified, []), policyVersion: 2, ct);
        var completed = await rawScans.Find(Builders<BsonDocument>.Filter.Eq("_id", "pkg:rev-1")).FirstAsync(ct);

        using (Assert.Multiple())
        {
            // leaseUntil is part of the work-queue index; a BSON date keeps it one key, not three.
            await Assert.That(leased["leaseUntil"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(completed["scannedAt"].BsonType).IsEqualTo(BsonType.DateTime);
        }
    }

    [Test]
    public async Task GetAsync_LegacyEmbeddedDates_ReadTickPrecision()
    {
        var instant = new DateTimeOffset(2026, 11, 26, 21, 33, 20, 50, TimeSpan.Zero).AddTicks(8018);
        var legacy = new BsonDocument
        {
            ["_id"] = "pkg:rev-1",
            ["packageName"] = "pkg",
            ["revisionId"] = "rev-1",
            ["isHead"] = true,
            ["status"] = "Verified",
            ["scannedAt"] = BsonValues.LegacyEmbeddedDate(instant),
            ["leaseUntil"] = BsonValues.LegacyEmbeddedDate(instant)
        };
        await _client.GetDatabase(_database).GetCollection<BsonDocument>("package-security-scans")
            .InsertOneAsync(legacy, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        var scan = await _repo.GetAsync("pkg", "rev-1", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(scan).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(scan.ScannedAt).IsEqualTo(instant);
            await Assert.That(scan.LeaseUntil).IsEqualTo(instant);
        }
    }

    [Test]
    public async Task ListHeadStatusesAsync_HeadQueryShape_IsCoveredWithoutFetchingDocuments()
    {
        for (var i = 0; i < 25; i++)
        {
            await Scans.InsertOneAsync(new PackageSecurityScanDocument
            {
                Id = PackageSecurityScanDocument.ComposeId($"pkg-{i}", "rev-1"),
                PackageName = $"pkg-{i}",
                RevisionId = "rev-1",
                IsHead = i % 2 == 0,
                Status = SecurityStatus.Verified,
                Findings = [new SecurityFinding("rule", FindingSeverity.High, "payload", "", "PKGBUILD")]
            }, cancellationToken: TestContext.Current!.Execution.CancellationToken);
        }

        // Exercises the query shape used by MongoPackageSecurityRepository.ListHeadStatusesAsync.
        var explain = await _client.GetDatabase(_database).RunCommandAsync(new BsonDocumentCommand<BsonDocument>(new BsonDocument
            {
                {
                    "explain", new BsonDocument
                    {
                        { "find", Scans.CollectionNamespace.CollectionName },
                        { "filter", new BsonDocument("isHead", true) },
                        { "projection", new BsonDocument { { "_id", 0 }, { "packageName", 1 }, { "status", 1 } } },
                        { "limit", 0 }
                    }
                },
                { "verbosity", "executionStats" }
            }), cancellationToken: TestContext.Current!.Execution.CancellationToken);

        var stages = BsonValues.Named(explain, "stage").Select(value => value.AsString).ToArray();
        var docsExamined = BsonValues.Named(explain, "totalDocsExamined").Sum(value => value.ToInt64());

        using (Assert.Multiple())
        {
            await Assert.That(stages).Contains("PROJECTION_COVERED");
            await Assert.That(docsExamined).IsEqualTo(0);
        }
    }

    [Test]
    public async Task TryClaimPendingScanAsync_LegacyPendingWithoutRequirement_IsClaimableAndBackfilled()
    {
        var collection = _client.GetDatabase(_database).GetCollection<PackageSecurityScanDocument>("package-security-scans");
        await collection.InsertOneAsync(new PackageSecurityScanDocument
        {
            Id = PackageSecurityScanDocument.ComposeId("legacy-pending", "rev-1"),
            PackageName = "legacy-pending",
            RevisionId = "rev-1",
            IsHead = true,
            Status = SecurityStatus.Pending,
            Findings = []
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        var claim = await _repo.TryClaimPendingScanAsync("v2-worker", TimeSpan.FromMinutes(1), workerPolicyVersion: 2, ct: TestContext.Current!.Execution.CancellationToken);
        await Assert.That(claim).IsNotNull();

        await _repo.ReleaseScanClaimAsync("legacy-pending", "rev-1", "v2-worker", TestContext.Current!.Execution.CancellationToken);

        var requeued = await _repo.RequeueOutdatedAsync(3, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(requeued).IsEqualTo(1);

        var scan = await _repo.GetAsync("legacy-pending", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(scan).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(scan.RequiredPolicyVersion).IsEqualTo(3);
            await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Pending);
        }
    }

    [Test]
    public async Task RequeueOutdatedAsync_UnversionedAndOlderThanTarget_RequeuesOnlyThose()
    {
        // 1. Legacy unversioned verified document (directly inserted into Mongo)
        var collection = _client.GetDatabase(_database).GetCollection<PackageSecurityScanDocument>("package-security-scans");
        await collection.InsertOneAsync(new PackageSecurityScanDocument
        {
            Id = PackageSecurityScanDocument.ComposeId("legacy-verified", "rev-1"),
            PackageName = "legacy-verified",
            RevisionId = "rev-1",
            IsHead = true,
            Status = SecurityStatus.Verified,
            PolicyVersion = null,
            ScannedAt = DateTimeOffset.UtcNow.AddDays(-5),
            Findings = []
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        // 2. Legacy unversioned flagged document with findings
        await collection.InsertOneAsync(new PackageSecurityScanDocument
        {
            Id = PackageSecurityScanDocument.ComposeId("legacy-flagged", "rev-1"),
            PackageName = "legacy-flagged",
            RevisionId = "rev-1",
            IsHead = true,
            Status = SecurityStatus.Flagged,
            PolicyVersion = null,
            ScannedAt = DateTimeOffset.UtcNow.AddDays(-5),
            Findings = [new SecurityFinding("rule-old", FindingSeverity.High, "old issue", "", "PKGBUILD")]
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        // 3. Document scanned under older policy version (e.g. 1)
        await collection.InsertOneAsync(new PackageSecurityScanDocument
        {
            Id = PackageSecurityScanDocument.ComposeId("v1-error", "rev-1"),
            PackageName = "v1-error",
            RevisionId = "rev-1",
            IsHead = false,
            Status = SecurityStatus.Error,
            PolicyVersion = 1,
            ScannedAt = DateTimeOffset.UtcNow.AddDays(-2),
            Findings = []
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        // 4. Document scanned under current policy version (e.g. 2)
        await collection.InsertOneAsync(new PackageSecurityScanDocument
        {
            Id = PackageSecurityScanDocument.ComposeId("v2-verified", "rev-1"),
            PackageName = "v2-verified",
            RevisionId = "rev-1",
            IsHead = true,
            Status = SecurityStatus.Verified,
            PolicyVersion = 2,
            ScannedAt = DateTimeOffset.UtcNow,
            Findings = []
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        // 5. Document produced by a newer worker during a rolling deployment
        await collection.InsertOneAsync(new PackageSecurityScanDocument
        {
            Id = PackageSecurityScanDocument.ComposeId("v3-verified", "rev-1"),
            PackageName = "v3-verified",
            RevisionId = "rev-1",
            IsHead = true,
            Status = SecurityStatus.Verified,
            PolicyVersion = 3,
            ScannedAt = DateTimeOffset.UtcNow,
            Findings = []
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        // 6. Document currently Pending with an outdated requirement
        await _repo.MarkPendingAsync("already-pending", "rev-1", true, requiredPolicyVersion: 1, ct: TestContext.Current!.Execution.CancellationToken);

        // Requeue outdated scans with current policy version 2
        var requeuedCount = await _repo.RequeueOutdatedAsync(2, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(requeuedCount).IsEqualTo(4);

        // Verify legacy-verified is now Pending, unversioned, timestamps cleared
        var doc1 = await _repo.GetAsync("legacy-verified", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc1).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(doc1.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(doc1.PolicyVersion).IsNull();
            await Assert.That(doc1.RequiredPolicyVersion).IsEqualTo(2);
            await Assert.That(doc1.ScannedAt).IsNull();
            await Assert.That(doc1.Findings).IsEmpty();
            await Assert.That(doc1.IsHead).IsTrue();
        }

        // Verify legacy-flagged is now Pending, findings cleared
        var doc2 = await _repo.GetAsync("legacy-flagged", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc2).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(doc2.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(doc2.PolicyVersion).IsNull();
            await Assert.That(doc2.Findings).IsEmpty();
        }

        // Verify v1-error is now Pending, IsHead preserved
        var doc3 = await _repo.GetAsync("v1-error", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc3).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(doc3.Status).IsEqualTo(SecurityStatus.Pending);
            await Assert.That(doc3.PolicyVersion).IsNull();
            await Assert.That(doc3.IsHead).IsFalse();
        }

        // Verify the pending requirement was raised in place
        var doc6 = await _repo.GetAsync("already-pending", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc6).IsNotNull();
        await Assert.That(doc6.RequiredPolicyVersion).IsEqualTo(2);

        // Verify v2-verified is unchanged
        var doc4 = await _repo.GetAsync("v2-verified", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc4).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(doc4.Status).IsEqualTo(SecurityStatus.Verified);
            await Assert.That(doc4.PolicyVersion).IsEqualTo(2);
        }

        // Verify a newer result is not downgraded by an older worker
        var doc5 = await _repo.GetAsync("v3-verified", "rev-1", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(doc5).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(doc5.Status).IsEqualTo(SecurityStatus.Verified);
            await Assert.That(doc5.PolicyVersion).IsEqualTo(3);
        }

        // Idempotency: Running RequeueOutdatedAsync again returns 0
        var secondRequeue = await _repo.RequeueOutdatedAsync(2, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(secondRequeue).IsEqualTo(0);
    }
}
