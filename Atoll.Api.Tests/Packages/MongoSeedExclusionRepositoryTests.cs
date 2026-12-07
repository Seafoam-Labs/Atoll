using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Atoll.Api.Tests.Packages;

[Trait("Category", "RequiresMongo")]
public sealed class MongoSeedExclusionRepositoryTests : IAsyncLifetime
{
    private readonly IMongoClient _client;
    private readonly string _database;
    private readonly MongoSeedExclusionRepository _repo;

    public MongoSeedExclusionRepositoryTests()
    {
        Assert.SkipUnless(MongoFixture.IsAvailable, $"Mongo unavailable: {MongoFixture.UnavailableReason}");

        _client = MongoRepositoryFactory.CreateClient();
        _database = MongoRepositoryFactory.NewDatabaseName();
        _repo = MongoRepositoryFactory.CreateSeedExclusionRepository(_client, _database);
    }

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await MongoRepositoryFactory.DropDatabaseAsync(_client, _database);
    }

    [Fact]
    public async Task RecordDocumentTooLargeAsync_NewExclusion_WritesDatesAsBsonDates()
    {
        await _repo.RecordDocumentTooLargeAsync("huge-base", ["huge-base"], 17_000_000, CancellationToken.None);

        var raw = await _client.GetDatabase(_database).GetCollection<BsonDocument>("seed-exclusions")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "huge-base"))
            .FirstAsync(CancellationToken.None);
        var listed = await _repo.ListDocumentTooLargePackageBasesAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.Equal(BsonType.DateTime, raw["firstSeenUtc"].BsonType);
            Assert.Equal(BsonType.DateTime, raw["lastSeenUtc"].BsonType);
            Assert.Contains("huge-base", listed);
        });
    }

    [Fact]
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

        Assert.Multiple(() =>
        {
            Assert.Equal(instant, stored.FirstSeenUtc);
            Assert.Equal(instant, stored.LastSeenUtc);
            Assert.Contains("huge-base", listed);
        });
    }
}
