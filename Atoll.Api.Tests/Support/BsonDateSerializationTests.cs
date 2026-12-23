using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Services.Security.Persistence;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Atoll.Api.Tests.Support;

/// <summary>
///     Guards the stored BSON shape of date fields, which a repository round-trip cannot catch:
///     writer and reader share a serializer, so the legacy embedded { DateTime, Ticks, Offset }
///     form was self-consistent while silently defeating date range filters and TTL indexes.
/// </summary>
public sealed class BsonDateSerializationTests
{
    // Sub-millisecond digits on purpose: BSON dates keep only milliseconds.
    private static readonly DateTimeOffset Instant = new DateTimeOffset(2026, 11, 26, 21, 33, 20, 50, TimeSpan.Zero).AddTicks(8018);

    [Test]
    public async Task PersistedDocuments_DateMembers_SerializeAsBsonDates()
    {
        var package = new PackageDocument
        {
            CreatedAt = Instant,
            UpdatedAt = Instant,
            LastSyncAttemptAt = Instant,
            LastSyncSucceededAt = Instant,
            Revisions = [new PackageRevisionDocument { CreatedAt = Instant }]
        }.ToBsonDocument();
        var revision = new PackageRevisionContentDocument { CreatedAt = Instant }.ToBsonDocument();
        var scan = new PackageSecurityScanDocument { ScannedAt = Instant, LeaseUntil = Instant }.ToBsonDocument();
        var exclusion = new SeedExclusionDocument { FirstSeenUtc = Instant, LastSeenUtc = Instant }.ToBsonDocument();

        using (Assert.Multiple())
        {
            await Assert.That(package["createdAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(package["updatedAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(package["lastSyncAttemptAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(package["lastSyncSucceededAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(package["revisions"][0]["createdAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(revision["createdAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(scan["scannedAt"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(scan["leaseUntil"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(exclusion["firstSeenUtc"].BsonType).IsEqualTo(BsonType.DateTime);
            await Assert.That(exclusion["lastSeenUtc"].BsonType).IsEqualTo(BsonType.DateTime);
        }
    }

    [Test]
    public async Task DateWrite_KeepsMillisecondsOnly()
    {
        var serialized = new PackageRevisionContentDocument { CreatedAt = Instant }.ToBsonDocument();

        var stored = serialized["createdAt"].AsBsonDateTime.ToUniversalTime();
        await Assert.That(stored).IsEqualTo(new DateTime(2026, 11, 26, 21, 33, 20, 50, DateTimeKind.Utc));
    }

    [Test]
    public async Task LegacyEmbeddedDates_DeserializeWithTickPrecision()
    {
        // The exact shape written before the serializer registration, as found on production.
        var legacy = BsonDocument.Parse(
            $$"""
            {
              "createdAt" : { "DateTime" : ISODate("2026-11-26T21:33:20.050Z"),
                              "Ticks" : NumberLong("{{Instant.Ticks}}"), "Offset" : 0 },
              "lastSyncAttemptAt" : { "DateTime" : ISODate("2026-11-26T21:33:20.050Z"),
                                      "Ticks" : NumberLong("{{Instant.Ticks}}"), "Offset" : 0 },
              "revisions" : [ { "createdAt" : { "DateTime" : ISODate("2026-11-26T21:33:20.050Z"),
                                                "Ticks" : NumberLong("{{Instant.Ticks}}"), "Offset" : 0 } } ]
            }
            """);
        var legacyScan = BsonDocument.Parse(
            $$"""
            { "leaseUntil" : { "DateTime" : ISODate("2026-11-26T21:33:20.050Z"),
                               "Ticks" : NumberLong("{{Instant.Ticks}}"), "Offset" : 0 } }
            """);

        var package = BsonSerializer.Deserialize<PackageDocument>(legacy);
        var scan = BsonSerializer.Deserialize<PackageSecurityScanDocument>(legacyScan);

        using (Assert.Multiple())
        {
            await Assert.That(package.CreatedAt).IsEqualTo(Instant);
            await Assert.That(package.LastSyncAttemptAt).IsEqualTo(Instant);
            await Assert.That(package.Revisions[0].CreatedAt).IsEqualTo(Instant);
            await Assert.That(scan.LeaseUntil).IsEqualTo(Instant);
        }
    }
}
