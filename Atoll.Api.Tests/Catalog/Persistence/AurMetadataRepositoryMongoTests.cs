using Atoll.Api.Services.Catalog.Persistence;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Driver;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog.Persistence;

[Property("Category", "RequiresMongo")]
[ClassDataSource<MongoFixture>(Shared = SharedType.PerAssembly)]
[InheritsTests]
public sealed class AurMetadataRepositoryMongoTests : AurMetadataRepositoryContract{
    private const string CollectionName = "aur-metadata";
    private const string PointerCollectionName = $"{CollectionName}.pointer";
    private const string LegacyBatchIndexName = "batch_1_aur_id_1";

    private readonly MongoFixture _fixture;
    private IMongoClient _client = null!;
    private string _database = null!;

    public AurMetadataRepositoryMongoTests(MongoFixture fixture)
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
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_client is not null)
            await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    private protected override IAurMetadataRepository CreateRepository()
    {
        return MongoRepositoryFactory.CreateAurMetadataRepository(_fixture, _client, _database);
    }

    [Test]
    public async Task MongoAurMetadataRepository_LegacyBatchLayout_IsDroppedOnConstruction()
    {
        await SeedLegacyBatchLayoutAsync();
        await Assert.That(await CollectionNamesAsync()).Contains(CollectionName);

        var repo = CreateRepository();

        var collections = await CollectionNamesAsync();
        var count = await repo.CountAsync(CancellationToken.None);
        var loaded = await repo.LoadAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(collections).DoesNotContain(CollectionName);
            await Assert.That(collections).DoesNotContain(PointerCollectionName);
            await Assert.That(count).IsEqualTo(0);
            await Assert.That(loaded).IsEmpty();
        }
    }

    [Test]
    public async Task MongoAurMetadataRepository_SecondConstruction_DoesNotRecreateLegacyIndex()
    {
        await SeedLegacyBatchLayoutAsync();
        CreateRepository();

        // A second construction must be a no-op rather than a crash on the absent legacy index.
        CreateRepository();

        await Assert.That(await IndexNamesAsync()).DoesNotContain(LegacyBatchIndexName);
    }

    [Test]
    public async Task SyncAsync_EmptyDelta_CreatesNoCollection()
    {
        var repo = CreateRepository();

        await repo.SyncAsync(new AurMetadataDelta([], [], 0), CancellationToken.None);

        await Assert.That(await CollectionNamesAsync()).DoesNotContain(CollectionName);
    }

    [Test]
    public async Task SyncAsync_KeysDocumentsByName_LeavesOnlyTheIdIndex()
    {
        var repo = CreateRepository();

        await repo.SyncAsync(FullSync(SamplePackages()), CancellationToken.None);

        var indexNames = await IndexNamesAsync();
        var docs = await RawDocumentsAsync();

        using (Assert.Multiple())
        {
            // Guards the per-write cost: a secondary index here would be maintained on every upsert.
            await Assert.That(indexNames).IsEquivalentTo(["_id_"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(docs).IsNotEmpty();
            foreach (var doc in docs)
            {
                await Assert.That(doc["_id"].BsonType).IsEqualTo(BsonType.String);
                await Assert.That(doc["_id"].AsString).IsEqualTo(doc["name"].AsString);
                await Assert.That(doc.Contains("batch")).IsFalse();
            }
        }
    }

    private async Task SeedLegacyBatchLayoutAsync()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        var db = _client.GetDatabase(_database);
        var legacy = db.GetCollection<BsonDocument>(CollectionName);

        await legacy.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                new BsonDocument { ["batch"] = 1, ["aur_id"] = 1 },
                new CreateIndexOptions { Unique = true }),
            cancellationToken: ct);

        await legacy.InsertOneAsync(
            new BsonDocument
            {
                ["batch"] = "deadbeef",
                ["aur_id"] = 1L,
                ["name"] = "legacy-pkg",
                ["package_base"] = "legacy-pkg",
                ["version"] = "1.0-1"
            },
            cancellationToken: ct);

        await db.GetCollection<BsonDocument>(PointerCollectionName)
            .InsertOneAsync(new BsonDocument { ["activeBatchId"] = "deadbeef" }, cancellationToken: ct);
    }

    private async Task<List<string>> CollectionNamesAsync()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        using var cursor = await _client.GetDatabase(_database).ListCollectionNamesAsync(cancellationToken: ct);

        return [.. await cursor.ToListAsync(ct)];
    }

    private async Task<List<string>> IndexNamesAsync()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        using var cursor = await _client.GetDatabase(_database)
            .GetCollection<BsonDocument>(CollectionName)
            .Indexes.ListAsync(ct);

        return [.. (await cursor.ToListAsync(ct)).Select(ix => ix["name"].AsString)];
    }

    private async Task<List<BsonDocument>> RawDocumentsAsync()
    {
        return await _client.GetDatabase(_database)
            .GetCollection<BsonDocument>(CollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty)
            .ToListAsync(TestContext.Current!.Execution.CancellationToken);
    }
}
