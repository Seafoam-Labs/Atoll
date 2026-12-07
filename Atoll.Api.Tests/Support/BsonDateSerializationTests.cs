using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Services.Security.Persistence;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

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

    [Fact]
    public void PersistedDocuments_DateMembers_SerializeAsBsonDates()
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

        Assert.Multiple(() =>
        {
            Assert.Equal(BsonType.DateTime, package["createdAt"].BsonType);
            Assert.Equal(BsonType.DateTime, package["updatedAt"].BsonType);
            Assert.Equal(BsonType.DateTime, package["lastSyncAttemptAt"].BsonType);
            Assert.Equal(BsonType.DateTime, package["lastSyncSucceededAt"].BsonType);
            Assert.Equal(BsonType.DateTime, package["revisions"][0]["createdAt"].BsonType);
            Assert.Equal(BsonType.DateTime, revision["createdAt"].BsonType);
            Assert.Equal(BsonType.DateTime, scan["scannedAt"].BsonType);
            Assert.Equal(BsonType.DateTime, scan["leaseUntil"].BsonType);
            Assert.Equal(BsonType.DateTime, exclusion["firstSeenUtc"].BsonType);
            Assert.Equal(BsonType.DateTime, exclusion["lastSeenUtc"].BsonType);
        });
    }

    [Fact]
    public void DateWrite_KeepsMillisecondsOnly()
    {
        var serialized = new PackageRevisionContentDocument { CreatedAt = Instant }.ToBsonDocument();

        var stored = serialized["createdAt"].AsBsonDateTime.ToUniversalTime();
        Assert.Equal(new DateTime(2026, 11, 26, 21, 33, 20, 50, DateTimeKind.Utc), stored);
    }

    [Fact]
    public void LegacyEmbeddedDates_DeserializeWithTickPrecision()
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

        Assert.Multiple(() =>
        {
            Assert.Equal(Instant, package.CreatedAt);
            Assert.Equal(Instant, package.LastSyncAttemptAt);
            Assert.Equal(Instant, package.Revisions[0].CreatedAt);
            Assert.Equal(Instant, scan.LeaseUntil);
        });
    }
}
