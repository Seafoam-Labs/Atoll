using System.Security.Cryptography;
using System.Text;
using Atoll.Api.Services.Packages;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Driver;
using Atoll.Api.Services.Packages.Persistence;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Packages;

[Property("Category", "RequiresMongo")]
[ClassDataSource<MongoFixture>(Shared = SharedType.PerAssembly)]
public sealed class MongoPackageRepositoryTests
{
    private const string RevisionCollection = "package-revisions";

    private readonly MongoFixture _fixture;
    private IMongoClient _client = null!;
    private string _database = null!;
    private MongoPackageRepository _repo = null!;

    public MongoPackageRepositoryTests(MongoFixture fixture)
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
        _repo = MongoRepositoryFactory.CreatePackageRepository(_fixture, _client, _database);
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_client is not null)
            await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    [Test]
    public async Task InsertSeedAsync_SameIdTwice_ThrowsPackageConflictException()
    {
        var (firstDoc, firstRevision) = NewSeed("pkg/shelly", "shelly");
        // Different content (and therefore a different revision id) so the second seed gets
        // past the revision-doc insert and reaches the package-doc conflict.
        var (secondDoc, secondRevision) = NewSeed("pkg/shelly", "shelly", "rev-0b");

        await _repo.InsertSeedAsync(firstDoc, firstRevision, CancellationToken.None);

        await Assert.ThrowsExactlyAsync<PackageConflictException>(async () =>
            await _repo.InsertSeedAsync(secondDoc, secondRevision, CancellationToken.None));
    }

    [Test]
    public async Task InsertSeedAsync_NewSeed_StampsCurrentSchemaVersionOnBothDocuments()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        var head = await _repo.GetHeadAsync("shelly", CancellationToken.None);
        var storedRevision = await _repo.GetRevisionAsync("shelly", "rev-0", CancellationToken.None);

        await Assert.That(head).IsNotNull();
        await Assert.That(storedRevision).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(head.SchemaVersion).IsEqualTo(PackageSchema.CurrentVersion);
            await Assert.That(storedRevision.SchemaVersion).IsEqualTo(PackageSchema.CurrentVersion);
        }
    }

    [Test]
    public async Task InsertSeedAsync_NewSeed_WritesContentBytesAndOmitsLegacyContent()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0xFE];
        var revision = NewRevisionContent("burpsuite", "rev-0", "seed from AUR",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["icon64.png"] = PackageFileFactory.FromBytes(png)
            });
        var now = DateTimeOffset.UtcNow;
        var doc = new PackageDocument
        {
            Id = "pkg/burpsuite",
            PackageName = "burpsuite",
            CreatedAt = now,
            UpdatedAt = now,
            HeadRevisionId = "rev-0",
            Revisions =
            [
                new PackageRevisionDocument
                {
                    RevisionId = "rev-0",
                    CreatedAt = revision.CreatedAt,
                    Author = "test",
                    Message = "seed from AUR"
                }
            ]
        };

        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        var raw = await RevisionDocuments
            .Find(Builders<BsonDocument>.Filter.Eq("_id", PackageSchema.RevisionDocumentId("burpsuite", "rev-0")))
            .FirstAsync(CancellationToken.None);
        var file = raw["files"].AsBsonDocument["icon64.png"].AsBsonDocument;

        using (Assert.Multiple())
        {
            await Assert.That(file["contentBytes"].BsonType).IsEqualTo(BsonType.Binary);
            await Assert.That(file.Contains("content")).IsFalse();
            await Assert.That(file["contentBytes"].AsByteArray).IsEquivalentTo(png, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task InsertSeedAsync_NewSeed_WritesDatesAsBsonDates()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        var rawPackage = await _client.GetDatabase(_database).GetCollection<BsonDocument>("packages")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "pkg/shelly"))
            .FirstAsync(CancellationToken.None);
        var rawRevision = await RevisionDocuments
            .Find(Builders<BsonDocument>.Filter.Eq("_id", PackageSchema.RevisionDocumentId("shelly", "rev-0")))
            .FirstAsync(CancellationToken.None);
        // The operator-facing query that silently returned 0 against the legacy embedded shape.
        var recentRevisions = await RevisionDocuments.CountDocumentsAsync(
            Builders<BsonDocument>.Filter.Gte("createdAt", DateTime.UtcNow.AddHours(-1)),
            cancellationToken: CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(rawPackage["createdAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(rawPackage["updatedAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(rawPackage["revisions"][0]["createdAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(rawRevision["createdAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(recentRevisions).IsEqualTo(1);
        }
    }

    [Test]
    public async Task GetHeadAndRevision_LegacyEmbeddedDates_ReadTickPrecision()
    {
        // Documents written before the date serializer was registered stay readable, at full
        // tick precision, so the switch needs no migration or dual-read shim.
        var instant = new DateTimeOffset(2026, 11, 26, 21, 33, 20, 50, TimeSpan.Zero).AddTicks(8018);
        var legacyPackage = new BsonDocument
        {
            ["_id"] = "pkg/legacy",
            ["packageName"] = "legacy",
            ["createdAt"] = BsonValues.LegacyEmbeddedDate(instant),
            ["updatedAt"] = BsonValues.LegacyEmbeddedDate(instant),
            ["headRevisionId"] = "rev-0",
            ["schemaVersion"] = 3,
            ["revisions"] = new BsonArray
            {
                new BsonDocument
                {
                    ["revisionId"] = "rev-0",
                    ["createdAt"] = BsonValues.LegacyEmbeddedDate(instant),
                    ["author"] = "test",
                    ["message"] = "seed from AUR"
                }
            }
        };
        var legacyRevision = new BsonDocument
        {
            ["_id"] = PackageSchema.RevisionDocumentId("legacy", "rev-0"),
            ["packageName"] = "legacy",
            ["revisionId"] = "rev-0",
            ["createdAt"] = BsonValues.LegacyEmbeddedDate(instant),
            ["author"] = "test",
            ["message"] = "seed from AUR",
            ["schemaVersion"] = 3,
            ["files"] = new BsonDocument()
        };
        await _client.GetDatabase(_database).GetCollection<BsonDocument>("packages")
            .InsertOneAsync(legacyPackage, cancellationToken: CancellationToken.None);
        await RevisionDocuments.InsertOneAsync(legacyRevision, cancellationToken: CancellationToken.None);

        var head = await _repo.GetHeadAsync("legacy", CancellationToken.None);
        var stored = await _repo.GetRevisionAsync("legacy", "rev-0", CancellationToken.None);

        await Assert.That(head).IsNotNull();
        await Assert.That(stored).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(head.CreatedAt).IsEqualTo(instant);
            await Assert.That(head.UpdatedAt).IsEqualTo(instant);
            await Assert.That(head.Revisions[0].CreatedAt).IsEqualTo(instant);
            await Assert.That(stored.CreatedAt).IsEqualTo(instant);
        }
    }

    [Test]
    public async Task GetRevisionAsync_LegacyContentString_ReEncodesToTheSameBytes()
    {
        var content = "pkgname=legacy\n";
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = $"sha256:{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}";
        var legacy = new BsonDocument
        {
            ["_id"] = PackageSchema.RevisionDocumentId("legacy", "rev-0"),
            ["packageName"] = "legacy",
            ["revisionId"] = "rev-0",
            ["createdAt"] = new BsonDateTime(DateTime.UtcNow),
            ["author"] = "test",
            ["message"] = "seed from AUR",
            ["schemaVersion"] = 2,
            ["files"] = new BsonDocument
            {
                ["PKGBUILD"] = new BsonDocument
                {
                    ["content"] = content,
                    ["size"] = bytes.Length,
                    ["hash"] = hash
                }
            }
        };
        await RevisionDocuments.InsertOneAsync(legacy, cancellationToken: CancellationToken.None);

        var stored = await _repo.GetRevisionAsync("legacy", "rev-0", CancellationToken.None);
        var file = stored!.Files["PKGBUILD"];

        using (Assert.Multiple())
        {
            await Assert.That(file.ContentBytes).IsNull();
            await Assert.That(file.ContentText).IsEqualTo(content);
            await Assert.That(file.Content).IsEquivalentTo(bytes, CollectionOrdering.Matching);
            await Assert.That(file.Size).IsEqualTo(bytes.Length);
            await Assert.That(file.Hash).IsEqualTo(hash);
        }
    }

    [Test]
    public async Task AppendRevisionAsync_BeyondMaxRevisions_CapsEmbeddedHistory()
    {
        const int maxRevisions = 5;

        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        for (var i = 1; i <= 10; i++)
            await AppendAsync("shelly", NewRevisionContent("shelly", $"rev-{i}", $"commit {i}"), maxRevisions);

        var head = await _repo.GetHeadAsync("shelly", CancellationToken.None);

        await Assert.That(head).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(head.Revisions.Count).IsEqualTo(maxRevisions);
            // Newest revision is pushed at position 0.
            await Assert.That(head.Revisions[0].RevisionId).IsEqualTo("rev-10");
            await Assert.That(head.HeadRevisionId).IsEqualTo("rev-10");
        }
    }

    [Test]
    public async Task AppendRevisionAsync_UnknownPackage_ThrowsKeyNotFoundException()
    {
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await AppendAsync(
            "missing",
            NewRevisionContent("missing", "rev-1", "commit 1")));
    }

    [Test]
    public async Task GetRevisionAsync_AppendedRevision_ReturnsStoredContent()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        await AppendAsync(
            "shelly",
            NewRevisionContent("shelly", "rev-a", "commit a", PkgbuildFiles("shelly", "rev-a")));

        var stored = await _repo.GetRevisionAsync("shelly", "rev-a", CancellationToken.None);

        await Assert.That(stored).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(stored.Id).IsEqualTo(PackageSchema.RevisionDocumentId("shelly", "rev-a"));
            await Assert.That(stored.RevisionId).IsEqualTo("rev-a");
            await Assert.That(stored.Message).IsEqualTo("commit a");
            await Assert.That(stored.Files).ContainsKey("PKGBUILD");
        }
    }

    [Test]
    public async Task GetHistoryAsync_AfterMultipleAppends_ReturnsNewestFirst()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        for (var i = 1; i <= 3; i++)
            await AppendAsync("shelly", NewRevisionContent("shelly", $"rev-{i}", $"commit {i}"));

        var history = await _repo.GetHistoryAsync("shelly", CancellationToken.None);

        await Assert.That(history.Select(v => v.Sha)).IsEquivalentTo(["rev-3", "rev-2", "rev-1", "rev-0"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task DeleteAsync_ExistingPackage_RemovesDocument()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        await Assert.That(await _repo.ExistsAsync("shelly", CancellationToken.None)).IsTrue();

        await _repo.DeleteAsync("shelly", CancellationToken.None);

        await Assert.That(await _repo.ExistsAsync("shelly", CancellationToken.None)).IsFalse();
    }

    [Test]
    public async Task ListIndexPageAsync_ConsecutivePages_ReturnOrderedProjections()
    {
        foreach (var name in new[] { "c-carrot", "a-apple", "e-egg", "b-banana", "d-date" })
        {
            var (doc, revision) = NewSeed("pkg/" + name, name);
            await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        }

        await AppendAsync("a-apple", NewRevisionContent("a-apple", "rev-a2", "second", PkgbuildFiles("a-apple", "rev-a2")));

        var total = await _repo.CountAsync(CancellationToken.None);
        var firstPage = await _repo.ListIndexPageAsync(0, 2, CancellationToken.None);
        var secondPage = await _repo.ListIndexPageAsync(2, 2, CancellationToken.None);
        var lastRow = await _repo.ListIndexPageAsync(4, 2, CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(total).IsEqualTo(5);
            await Assert.That(firstPage.Select(p => p.Name)).IsEquivalentTo(["a-apple", "b-banana"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Select(p => p.Name)).IsEquivalentTo(["c-carrot", "d-date"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(lastRow.Select(p => p.Name)).IsEquivalentTo(["e-egg"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);

            var apple = firstPage.Single(p => string.Equals(p.Name, "a-apple", StringComparison.Ordinal));
            await Assert.That(apple.HeadRevisionId).IsEqualTo("rev-a2");
            await Assert.That(apple.RevisionCount).IsEqualTo(2);
            await Assert.That(apple.CreatedAt > DateTimeOffset.MinValue).IsTrue();
            await Assert.That(apple.UpdatedAt > DateTimeOffset.MinValue).IsTrue();
        }
    }

    [Test]
    public async Task ListIndexPageAsync_OffsetPage_MatchesInMemoryFake()
    {
        var fake = new InMemoryPackageRepository();

        foreach (var name in new[] { "c-carrot", "a-apple", "e-egg", "b-banana", "d-date" })
        {
            var (doc, revision) = NewSeed("pkg/" + name, name);
            await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
            await fake.InsertSeedAsync(doc, revision, CancellationToken.None);
        }

        var fromMongo = await _repo.ListIndexPageAsync(1, 3, CancellationToken.None);
        var fromFake = await fake.ListIndexPageAsync(1, 3, CancellationToken.None);

        await Assert.That(fromFake.Select(p => (p.Name, p.HeadRevisionId, p.RevisionCount))).IsEquivalentTo(fromMongo.Select(p => (p.Name, p.HeadRevisionId, p.RevisionCount)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task ListIndexEntriesAsync_UnorderedNames_DropsUnknownAndMatchesFake()
    {
        var fake = new InMemoryPackageRepository();

        foreach (var name in new[] { "c-carrot", "a-apple", "e-egg" })
        {
            var (doc, revision) = NewSeed("pkg/" + name, name);
            await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
            await fake.InsertSeedAsync(doc, revision, CancellationToken.None);
        }

        await AppendAsync("a-apple", NewRevisionContent("a-apple", "rev-a2", "second", PkgbuildFiles("a-apple", "rev-a2")));
        await fake.AppendRevisionAsync("a-apple", NewRevisionContent("a-apple", "rev-a2", "second", PkgbuildFiles("a-apple", "rev-a2")), 10, TestContext.Current!.Execution.CancellationToken);

        var names = new[] { "e-egg", "missing", "a-apple", "c-carrot" };
        var fromMongo = await _repo.ListIndexEntriesAsync(names, CancellationToken.None);
        var fromFake = await fake.ListIndexEntriesAsync(names, CancellationToken.None);
        var empty = await _repo.ListIndexEntriesAsync([], CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(fromFake.OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => (p.Name, p.HeadRevisionId, p.RevisionCount))).IsEquivalentTo(fromMongo.OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => (p.Name, p.HeadRevisionId, p.RevisionCount)), CollectionOrdering.Matching);
            await Assert.That(fromMongo.Count).IsEqualTo(3);

            var apple = fromMongo.Single(p => string.Equals(p.Name, "a-apple", StringComparison.Ordinal));
            await Assert.That(apple.HeadRevisionId).IsEqualTo("rev-a2");
            await Assert.That(apple.RevisionCount).IsEqualTo(2);
            await Assert.That(apple.CreatedAt > DateTimeOffset.MinValue).IsTrue();
            await Assert.That(apple.UpdatedAt > DateTimeOffset.MinValue).IsTrue();

            await Assert.That(empty).IsEmpty();
        }
    }

    [Test]
    public async Task ListAsync_QueryShape_IsIndexCoveredWithoutDocumentFetches()
    {
        for (var i = 0; i < 25; i++)
        {
            var (doc, revision) = NewSeed($"pkg/pkg-{i:D2}", $"pkg-{i:D2}");
            await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        }

        // Exercises the query shape used by MongoPackageRepository.ListAsync.
        var explain = await _client.GetDatabase(_database).RunCommandAsync(new BsonDocumentCommand<BsonDocument>(new BsonDocument
            {
                {
                    "explain", new BsonDocument
                    {
                        { "find", Packages.CollectionNamespace.CollectionName },
                        { "filter", new BsonDocument() },
                        { "sort", new BsonDocument("packageName", 1) },
                        { "projection", new BsonDocument { { "_id", 0 }, { "packageName", 1 } } },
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
    public async Task ListAsync_SeededNames_ReturnsPackageNameOrder()
    {
        foreach (var name in new[] { "c-carrot", "a-apple", "b-banana" })
        {
            var (doc, revision) = NewSeed("pkg/" + name, name);
            await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        }

        var names = await _repo.ListAsync(CancellationToken.None);

        await Assert.That(names).IsEquivalentTo(["a-apple", "b-banana", "c-carrot"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task AppendRevisionAsync_BeyondMaxRevisions_EvictsRevisionDocuments()
    {
        const int maxRevisions = 5;

        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        IReadOnlyList<string> lastEvicted = [];
        for (var i = 1; i <= 10; i++)
            lastEvicted = await _repo.AppendRevisionAsync(
                "shelly",
                NewRevisionContent("shelly", $"rev-{i}", $"commit {i}", PkgbuildFiles("shelly", $"rev-{i}")),
                maxRevisions,
                CancellationToken.None);

        var head = await _repo.GetHeadAsync("shelly", CancellationToken.None);
        await Assert.That(head).IsNotNull();

        var retained = new List<PackageRevisionContentDocument?>();
        for (var i = 6; i <= 10; i++)
            retained.Add(await _repo.GetRevisionAsync("shelly", $"rev-{i}", CancellationToken.None));

        var evicted = new List<PackageRevisionContentDocument?>();
        for (var i = 0; i <= 5; i++)
            evicted.Add(await _repo.GetRevisionAsync("shelly", $"rev-{i}", CancellationToken.None));

        var revisionDocCount = await CountRevisionDocsAsync("shelly");

        using (Assert.Multiple())
        {
            await Assert.That(head.Revisions.Count).IsEqualTo(maxRevisions);
            await Assert.That(head.Revisions.Select(r => r.RevisionId)).IsEquivalentTo(["rev-10", "rev-9", "rev-8", "rev-7", "rev-6"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(revisionDocCount).IsEqualTo(maxRevisions);
            await Assert.That(retained).All(x => x != null);
            await Assert.That(evicted).All(x => x == null);
            // The evicted ids are reported so the caller can cascade scan-row deletion.
            await Assert.That(lastEvicted).IsEquivalentTo(["rev-5"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task AppendRevisionAsync_ReappearingContentHash_IsNotEvicted()
    {
        const int maxRevisions = 2;

        var (doc, revision) = NewSeed("pkg/shelly", "shelly", "rev-a");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);

        await AppendAsync("shelly", NewRevisionContent("shelly", "rev-b", "commit b"), maxRevisions);
        await AppendAsync("shelly", NewRevisionContent("shelly", "rev-c", "commit c"), maxRevisions);
        // rev-a is now evicted; append rev-b again - content hashes legitimately reappear, so
        // the freshly upserted document must not be deleted by the eviction sweep.
        await AppendAsync("shelly", NewRevisionContent("shelly", "rev-b", "commit b"), maxRevisions);

        var revB = await _repo.GetRevisionAsync("shelly", "rev-b", CancellationToken.None);
        var revC = await _repo.GetRevisionAsync("shelly", "rev-c", CancellationToken.None);
        var revA = await _repo.GetRevisionAsync("shelly", "rev-a", CancellationToken.None);
        var history = await _repo.GetHistoryAsync("shelly", CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(revB).IsNotNull();
            await Assert.That(revC).IsNotNull();
            await Assert.That(revA).IsNull();
            await Assert.That(history.Select(v => v.Sha)).IsEquivalentTo(["rev-b", "rev-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task TrimExcessRevisionsAsync_OverCap_TrimsAndEvictsRevisionDocuments()
    {
        const int maxRevisions = 5;

        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        for (var i = 1; i <= 6; i++)
            await AppendAsync(
                "shelly",
                NewRevisionContent("shelly", $"rev-{i}", $"commit {i}", PkgbuildFiles("shelly", $"rev-{i}")));

        var (otherDoc, otherRevision) = NewSeed("pkg/other", "other");
        await _repo.InsertSeedAsync(otherDoc, otherRevision, CancellationToken.None);

        var trimmed = await _repo.TrimExcessRevisionsAsync(maxRevisions, CancellationToken.None);

        var head = await _repo.GetHeadAsync("shelly", CancellationToken.None);
        var untouched = await _repo.GetHeadAsync("other", CancellationToken.None);
        var revisionDocCount = await CountRevisionDocsAsync("shelly");
        var evictedFirst = await _repo.GetRevisionAsync("shelly", "rev-0", CancellationToken.None);
        var evictedSecond = await _repo.GetRevisionAsync("shelly", "rev-1", CancellationToken.None);
        var retainedOldest = await _repo.GetRevisionAsync("shelly", "rev-2", CancellationToken.None);
        var secondPass = await _repo.TrimExcessRevisionsAsync(maxRevisions, CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(trimmed.TrimmedPackages).IsEqualTo(1);
            await Assert.That(secondPass.TrimmedPackages).IsEqualTo(0);
            await Assert.That(secondPass.Evicted).IsEmpty();
            await Assert.That(head).IsNotNull();
            await Assert.That(head.Revisions.Select(r => r.RevisionId))
                .IsEquivalentTo(["rev-6", "rev-5", "rev-4", "rev-3", "rev-2"], CollectionOrdering.Matching)
                .Using(StringComparer.Ordinal);
            await Assert.That(head.HeadRevisionId).IsEqualTo("rev-6");
            await Assert.That(revisionDocCount).IsEqualTo(maxRevisions);
            await Assert.That(evictedFirst).IsNull();
            await Assert.That(evictedSecond).IsNull();
            await Assert.That(retainedOldest).IsNotNull();
            await Assert.That(untouched!.Revisions).HasSingleItem();
            // Evicted ids are reported per package for the scan-row cascade.
            var evicted = await Assert.That(trimmed.Evicted).HasSingleItem();
            await Assert.That(evicted.PackageName).IsEqualTo("shelly");
            await Assert.That(evicted.RevisionIds)
                .IsEquivalentTo(["rev-1", "rev-0"], CollectionOrdering.Matching)
                .Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task TrimExcessRevisionsAsync_UnderCap_IsNoOp()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        await AppendAsync("shelly", NewRevisionContent("shelly", "rev-1", "commit 1"));

        var trimmed = await _repo.TrimExcessRevisionsAsync(5, CancellationToken.None);

        var head = await _repo.GetHeadAsync("shelly", CancellationToken.None);
        var revisionDocCount = await CountRevisionDocsAsync("shelly");

        using (Assert.Multiple())
        {
            await Assert.That(trimmed.TrimmedPackages).IsEqualTo(0);
            await Assert.That(trimmed.Evicted).IsEmpty();
            await Assert.That(head).IsNotNull();
            await Assert.That(head.Revisions.Count).IsEqualTo(2);
            await Assert.That(revisionDocCount).IsEqualTo(2);
        }
    }

    [Test]
    public async Task DeleteAsync_ExistingPackage_CascadesToRevisionDocuments()
    {
        var (doc, revision) = NewSeed("pkg/shelly", "shelly");
        await _repo.InsertSeedAsync(doc, revision, CancellationToken.None);
        await AppendAsync(
            "shelly",
            NewRevisionContent("shelly", "rev-1", "commit 1", PkgbuildFiles("shelly", "rev-1")));

        await _repo.DeleteAsync("shelly", CancellationToken.None);

        var rev0 = await _repo.GetRevisionAsync("shelly", "rev-0", CancellationToken.None);
        var rev1 = await _repo.GetRevisionAsync("shelly", "rev-1", CancellationToken.None);
        var remainingRevisionDocs = await CountRevisionDocsAsync("shelly");

        using (Assert.Multiple())
        {
            await Assert.That(rev0).IsNull();
            await Assert.That(rev1).IsNull();
            await Assert.That(remainingRevisionDocs).IsEqualTo(0);
        }
    }

    [Test]
    public async Task InsertSeedAsync_ConflictingSeed_LeavesNoOrphanRevisionDocument()
    {
        var (firstDoc, firstRevision) = NewSeed("pkg/shelly", "shelly");
        // Same package name but different content: the second revision document inserts before
        // the package-doc conflict, so its orphaned document must be cleaned up.
        var (secondDoc, secondRevision) = NewSeed("pkg/shelly", "shelly", "rev-0b");

        await _repo.InsertSeedAsync(firstDoc, firstRevision, CancellationToken.None);

        await Assert.ThrowsExactlyAsync<PackageConflictException>(async () =>
            await _repo.InsertSeedAsync(secondDoc, secondRevision, CancellationToken.None));

        var remainingRevisionDocs = await CountRevisionDocsAsync("shelly");
        var secondRevisionDoc = await _repo.GetRevisionAsync("shelly", "rev-0b", CancellationToken.None);
        var firstRevisionDoc = await _repo.GetRevisionAsync("shelly", "rev-0", CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(remainingRevisionDocs).IsEqualTo(1);
            await Assert.That(secondRevisionDoc).IsNull();
            await Assert.That(firstRevisionDoc).IsNotNull();
        }
    }

    private Task AppendAsync(string packageName, PackageRevisionContentDocument revision, int maxRevisions = 10)
    {
        return _repo.AppendRevisionAsync(packageName, revision, maxRevisions, CancellationToken.None);
    }

    private Task<long> CountRevisionDocsAsync(string packageName)
    {
        return _client.GetDatabase(_database)
            .GetCollection<BsonDocument>(RevisionCollection)
            .CountDocumentsAsync(
                Builders<BsonDocument>.Filter.Eq("packageName", packageName),
                cancellationToken: CancellationToken.None);
    }

    private IMongoCollection<PackageDocument> Packages =>
        _client.GetDatabase(_database).GetCollection<PackageDocument>("packages");

    private IMongoCollection<BsonDocument> RevisionDocuments =>
        _client.GetDatabase(_database).GetCollection<BsonDocument>(RevisionCollection);

    private static (PackageDocument Doc, PackageRevisionContentDocument Revision) NewSeed(
        string id,
        string packageName,
        string revisionId = "rev-0")
    {
        var now = DateTimeOffset.UtcNow;
        var revision = NewRevisionContent(
            packageName,
            revisionId,
            "seed from AUR",
            PkgbuildFiles(packageName, revisionId));

        var doc = new PackageDocument
        {
            Id = id,
            PackageName = packageName,
            CreatedAt = now,
            UpdatedAt = now,
            HeadRevisionId = revisionId,
            Revisions =
            [
                new PackageRevisionDocument
                {
                    RevisionId = revision.RevisionId,
                    CreatedAt = revision.CreatedAt,
                    Author = revision.Author,
                    Message = revision.Message
                }
            ]
        };

        return (doc, revision);
    }

    private static PackageRevisionContentDocument NewRevisionContent(
        string packageName,
        string revisionId,
        string message,
        Dictionary<string, PackageFile>? files = null)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId(packageName, revisionId),
            PackageName = packageName,
            RevisionId = revisionId,
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = message,
            Files = files ?? new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        };
    }

    private static Dictionary<string, PackageFile> PkgbuildFiles(string packageName, string revisionId)
    {
        var content = $"pkgname={packageName}\n# {revisionId}\n";
        return new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = PackageFileFactory.FromText(content, hash: revisionId)
        };
    }
}
