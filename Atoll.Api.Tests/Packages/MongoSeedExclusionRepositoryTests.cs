using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Atoll.Api.Tests.Packages;

[Property("Category", "RequiresMongo")]
[ClassDataSource<MongoFixture>(Shared = SharedType.PerAssembly)]
public sealed class MongoSeedExclusionRepositoryTests
{
    private readonly MongoFixture _fixture;
    private IMongoClient _client = null!;
    private string _database = null!;
    private MongoSeedExclusionRepository _repo = null!;

    public MongoSeedExclusionRepositoryTests(MongoFixture fixture)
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
        _repo = MongoRepositoryFactory.CreateSeedExclusionRepository(_fixture, _client, _database);
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_client is not null)
            await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    [Test]
    public async Task RecordDocumentTooLargeAsync_NewExclusion_WritesDatesAsBsonDates()
    {
        await _repo.RecordDocumentTooLargeAsync("huge-base", ["huge-base"], 17_000_000, CancellationToken.None);

        var raw = await _client.GetDatabase(_database).GetCollection<BsonDocument>("seed-exclusions")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "huge-base"))
            .FirstAsync(CancellationToken.None);
        var listed = await _repo.ListDocumentTooLargePackageBasesAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(raw["firstSeenUtc"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(raw["lastSeenUtc"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(listed).Contains("huge-base");
        }
    }

    [Test]
    public async Task GetExclusion_LegacyEmbeddedDates_ReadTickPrecision()
    {
        var instant = new DateTimeOffset(2026, 11, 26, 21, 33, 20, 50, TimeSpan.Zero).AddTicks(8018);
        var legacy = new BsonDocument
        {
            ["_id"] = "huge-base",
            ["packageBase"] = "huge-base",
            ["packageNames"] = new BsonArray { "huge-base" },
            ["reason"] = "mongo-document-too-large",
            ["serializedSizeBytes"] = 17_000_000,
            ["firstSeenUtc"] = BsonValues.LegacyEmbeddedDate(instant),
            ["lastSeenUtc"] = BsonValues.LegacyEmbeddedDate(instant)
        };
        await _client.GetDatabase(_database).GetCollection<BsonDocument>("seed-exclusions")
            .InsertOneAsync(legacy, cancellationToken: CancellationToken.None);

        var stored = await _client.GetDatabase(_database).GetCollection<SeedExclusionDocument>("seed-exclusions")
            .Find(x => x.Id == "huge-base")
            .FirstAsync(CancellationToken.None);
        var listed = await _repo.ListDocumentTooLargePackageBasesAsync(CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(stored.FirstSeenUtc).IsEqualTo(instant);
            await Assert.That(stored.LastSeenUtc).IsEqualTo(instant);
            await Assert.That(listed).Contains("huge-base");
        }
    }
}
