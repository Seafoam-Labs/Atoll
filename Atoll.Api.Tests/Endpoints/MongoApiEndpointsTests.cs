using System.Net;
using System.Text.Json;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Driver;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Endpoints;

[Property("Category", "RequiresMongo")]
[ClassDataSource<MongoFixture>(Shared = SharedType.PerAssembly)]
public sealed class MongoApiEndpointsTests
{
    private readonly MongoFixture _fixture;
    private MongoApiTestFactory _factory = null!;
    private HttpClient _client = null!;
    private IMongoClient _mongo = null!;

    public MongoApiEndpointsTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    [Before(Test)]
    public void Initialize()
    {
        if (!_fixture.IsAvailable)
            Skip.Test($"Mongo unavailable: {_fixture.UnavailableReason}");

        _factory = new MongoApiTestFactory(_fixture);
        _client = _factory.CreateClient();
        _mongo = MongoRepositoryFactory.CreateClient(_fixture);
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        var database = _factory?.Database;
        _client?.Dispose();
        if (_factory is not null)
            await _factory.DisposeAsync();
        if (_mongo is not null && database is not null)
            await MongoRepositoryFactory.DropDatabaseAsync(_mongo, database);
    }

    [Test]
    public async Task GetV1Packages_SeededPackage_IsServedFromMongoStorage()
    {
        var repo = _factory.CreatePackageRepository();
        var now = DateTimeOffset.UtcNow;
        var revisionContent = new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId("atoll-test", "rev-1"),
            PackageName = "atoll-test",
            RevisionId = "rev-1",
            CreatedAt = now,
            Author = "test",
            Message = "seed",
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=atoll-test\n", size: 18)
            }
        };
        await repo.InsertSeedAsync(new PackageDocument
        {
            Id = "atoll-test",
            PackageName = "atoll-test",
            CreatedAt = now,
            UpdatedAt = now,
            HeadRevisionId = "rev-1",
            Revisions =
            [
                new PackageRevisionDocument { RevisionId = "rev-1", CreatedAt = now, Author = "test", Message = "seed" }
            ]
        }, revisionContent, TestContext.Current!.Execution.CancellationToken);

        var list = await _client.GetAsync("/v1/packages", TestContext.Current!.Execution.CancellationToken);
        var head = await _client.GetAsync("/v1/packages/atoll-test", TestContext.Current!.Execution.CancellationToken);
        var versions = await _client.GetAsync("/v1/packages/atoll-test/versions", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(versions.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var listBody = await list.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(listBody);
        var items = doc.RootElement.GetProperty("items");
        await Assert.That(items.GetArrayLength()).IsEqualTo(1);
        await Assert.That(items[0].GetProperty("name").GetString()).IsEqualTo("atoll-test");
    }

    [Test]
    public async Task GetV1Packages_RealMongoCorpus_ReturnsRequestedPageWithEnvelope()
    {
        var repo = _factory.CreatePackageRepository();
        var now = DateTimeOffset.UtcNow;

        foreach (var name in new[] { "zulu", "alpha", "mike" })
        {
            await repo.InsertSeedAsync(new PackageDocument
            {
                Id = name,
                PackageName = name,
                CreatedAt = now,
                UpdatedAt = now,
                HeadRevisionId = "rev-1",
                Revisions =
                [
                    new PackageRevisionDocument { RevisionId = "rev-1", CreatedAt = now, Author = "test", Message = "seed" }
                ]
            }, new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(name, "rev-1"),
                PackageName = name,
                RevisionId = "rev-1",
                CreatedAt = now,
                Author = "test",
                Message = "seed",
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
                {
                    ["PKGBUILD"] = PackageFileFactory.FromText($"pkgname={name}\n", size: 8 + name.Length)
                }
            }, TestContext.Current!.Execution.CancellationToken);
        }

        var response = await _client.GetAsync("/v1/packages?limit=2&page=2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        using (Assert.Multiple())
        {
            await Assert.That(root.GetProperty("page").GetInt32()).IsEqualTo(2);
            await Assert.That(root.GetProperty("limit").GetInt32()).IsEqualTo(2);
            await Assert.That(root.GetProperty("totalItems").GetInt64()).IsEqualTo(3);
            await Assert.That(root.GetProperty("totalPages").GetInt32()).IsEqualTo(2);

            var items = root.GetProperty("items");
            await Assert.That(items.GetArrayLength()).IsEqualTo(1);
            await Assert.That(items[0].GetProperty("name").GetString()).IsEqualTo("zulu");
            await Assert.That(items[0].GetProperty("headRevisionId").GetString()).IsEqualTo("rev-1");
            await Assert.That(items[0].GetProperty("revisionCount").GetInt32()).IsEqualTo(1);
            await Assert.That(items[0].TryGetProperty("upstreamPackageBase", out _)).IsFalse();
        }
    }

    [Test]
    public async Task DeleteV1PackagesName_RealMongo_CascadesRevisionAndScanDocuments()
    {
        var repo = _factory.CreatePackageRepository();
        var now = DateTimeOffset.UtcNow;
        var revisionContent = new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId("to-delete", "rev-1"),
            PackageName = "to-delete",
            RevisionId = "rev-1",
            CreatedAt = now,
            Author = "test",
            Message = "seed",
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=to-delete\n", size: 18)
            }
        };
        await repo.InsertSeedAsync(new PackageDocument
        {
            Id = "to-delete",
            PackageName = "to-delete",
            CreatedAt = now,
            UpdatedAt = now,
            HeadRevisionId = "rev-1",
            Revisions =
            [
                new PackageRevisionDocument { RevisionId = "rev-1", CreatedAt = now, Author = "test", Message = "seed" }
            ]
        }, revisionContent, TestContext.Current!.Execution.CancellationToken);

        // A head scan record exists before the delete; the cascade must remove it too.
        var scans = _mongo.GetDatabase(_factory.Database).GetCollection<BsonDocument>("package-security-scans");
        await scans.InsertOneAsync(new BsonDocument
        {
            ["_id"] = "to-delete:rev-1",
            ["packageName"] = "to-delete",
            ["revisionId"] = "rev-1",
            ["isHead"] = true,
            ["status"] = "Pending"
        }, cancellationToken: TestContext.Current!.Execution.CancellationToken);

        var del = await _client.DeleteAsync("/v1/packages/to-delete", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(del.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        await Assert.That(await repo.ExistsAsync("to-delete", TestContext.Current!.Execution.CancellationToken)).IsFalse();

        // Cascade: the deleted package's revision content documents are also gone.
        var revisionDocs = _mongo.GetDatabase(_factory.Database).GetCollection<BsonDocument>("package-revisions");
        await Assert.That(await revisionDocs.CountDocumentsAsync(new BsonDocument("packageName", "to-delete"), cancellationToken: TestContext.Current!.Execution.CancellationToken)).IsEqualTo(0);

        // Cascade: the deleted package's security scan documents are also gone.
        await Assert.That(await scans.CountDocumentsAsync(new BsonDocument("packageName", "to-delete"), cancellationToken: TestContext.Current!.Execution.CancellationToken)).IsEqualTo(0);
    }
}
