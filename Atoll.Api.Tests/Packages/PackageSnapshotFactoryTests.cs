using System.Security.Cryptography;
using System.Text;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Tests.Support;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Packages;

public class PackageSnapshotFactoryTests
{
    private const int DefaultMaxFileBytes = 5_242_880;

    private static readonly byte[] PngLikePayload =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0xFF, 0xFE, 0x80, 0x41, 0x42
    ];

    [Test]
    public async Task Create_Utf8Content_MeasuresSizeAndHashOverEncodedBytes()
    {
        var content = "héllo → 🌍";
        var name = "ünïcode.txt";
        var bytes = Encoding.UTF8.GetBytes(content);

        var snapshot = PackageSnapshotFactory.Create(
            "pkg", new Dictionary<string, byte[]>(StringComparer.Ordinal) { [name] = bytes },
            DefaultMaxFileBytes, "aur", "seed from AUR");

        var file = snapshot.Content.Files[name];
        var expectedHash = $"sha256:{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}";

        using (Assert.Multiple())
        {
            await Assert.That(file.Size).IsEqualTo(bytes.Length);
            await Assert.That(file.Size).IsNotEqualTo(content.Length);
            await Assert.That(file.Content).IsEquivalentTo(bytes, CollectionOrdering.Matching);
            await Assert.That(file.Hash).IsEqualTo(expectedHash);
        }
    }

    [Test]
    public async Task Create_InvalidUtf8Content_PreservesRawBytesAndHashesThemDirectly()
    {
        var snapshot = PackageSnapshotFactory.Create(
            "burpsuite",
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["icon64.png"] = PngLikePayload },
            DefaultMaxFileBytes, "aur", "seed from AUR");

        var file = snapshot.Content.Files["icon64.png"];
        var expectedHash = $"sha256:{Convert.ToHexString(SHA256.HashData(PngLikePayload)).ToLowerInvariant()}";

        using (Assert.Multiple())
        {
            await Assert.That(file.Size).IsEqualTo(PngLikePayload.Length);
            await Assert.That(file.ContentBytes).IsEquivalentTo(PngLikePayload, CollectionOrdering.Matching);
            await Assert.That(file.Content).IsEquivalentTo(PngLikePayload, CollectionOrdering.Matching);
            await Assert.That(file.Hash).IsEqualTo(expectedHash);
            await Assert.That(file.Content.AsSpan().IndexOf("\uFFFD"u8)).IsEqualTo(-1);
        }
    }

    [Test]
    public async Task Create_TextRevision_ProducesThePinnedPreFixRevisionId()
    {
        // Pins the existing revision-id format: changing it would rewrite every package's
        // history. The value was computed with the pre-fix string-based factory.
        var snapshot = PackageSnapshotFactory.Create(
            "shelly", TestFiles.Text(("PKGBUILD", "pkgname=shelly\n")),
            DefaultMaxFileBytes, "aur", "seed from AUR");

        await Assert.That(snapshot.RevisionId).IsEqualTo("917327d5b73d8f15e7617d797cffc2544077ba870d75b202d1e86f1a6615eabd");
    }

    [Test]
    public async Task Create_ReorderedFiles_ProducesDeterministicRevisionId()
    {
        var first = TestFiles.Text(("a.txt", "one"), ("b.txt", "two"), ("c.txt", "three"));
        var reordered = TestFiles.Text(("c.txt", "three"), ("a.txt", "one"), ("b.txt", "two"));
        var changed = TestFiles.Text(("a.txt", "one"), ("b.txt", "two"), ("c.txt", "changed"));

        var snapshot1 = PackageSnapshotFactory.Create("pkg", first, DefaultMaxFileBytes, "aur", "seed from AUR");
        var snapshot2 = PackageSnapshotFactory.Create("pkg", reordered, DefaultMaxFileBytes, "aur", "seed from AUR");
        var snapshot3 = PackageSnapshotFactory.Create("pkg", changed, DefaultMaxFileBytes, "aur", "seed from AUR");

        using (Assert.Multiple())
        {
            await Assert.That(snapshot2.RevisionId).IsEqualTo(snapshot1.RevisionId);
            await Assert.That(snapshot3.RevisionId).IsNotEqualTo(snapshot1.RevisionId);
            await Assert.That(snapshot1.RevisionId).Matches("^[0-9a-f]{64}$");
        }
    }

    [Test]
    public async Task Create_Snapshot_PopulatesContentAndMetadataDocuments()
    {
        var snapshot = PackageSnapshotFactory.Create(
            "shelly", TestFiles.Text(("PKGBUILD", "pkgname=shelly\n")),
            DefaultMaxFileBytes, "aur", "seed from AUR");

        using (Assert.Multiple())
        {
            await Assert.That(snapshot.Content.Id).IsEqualTo($"shelly:{snapshot.RevisionId}");
            await Assert.That(snapshot.Content.PackageName).IsEqualTo("shelly");
            await Assert.That(snapshot.Content.RevisionId).IsEqualTo(snapshot.RevisionId);
            await Assert.That(snapshot.Content.Author).IsEqualTo("aur");
            await Assert.That(snapshot.Content.Message).IsEqualTo("seed from AUR");
            await Assert.That(snapshot.Content.CreatedAt).IsEqualTo(snapshot.CreatedAt);
            await Assert.That(snapshot.Content.Files.Keys).IsEquivalentTo(new[] { "PKGBUILD" });
            await Assert.That(snapshot.Metadata.RevisionId).IsEqualTo(snapshot.RevisionId);
            await Assert.That(snapshot.Metadata.CreatedAt).IsEqualTo(snapshot.CreatedAt);
            await Assert.That(snapshot.Metadata.Author).IsEqualTo("aur");
            await Assert.That(snapshot.Metadata.Message).IsEqualTo("seed from AUR");
            await Assert.That(snapshot.CreatedAt).IsEqualTo(DateTimeOffset.UtcNow).Within(TimeSpan.FromMinutes(5));
        }
    }

    [Test]
    public async Task Create_SerializedRevision_WritesContentBytesAndNoLegacyContent()
    {
        var snapshot = PackageSnapshotFactory.Create(
            "burpsuite",
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["icon64.png"] = PngLikePayload },
            DefaultMaxFileBytes, "aur", "seed from AUR");

        var bson = snapshot.Content.ToBsonDocument();
        var file = bson["files"].AsBsonDocument["icon64.png"].AsBsonDocument;

        using (Assert.Multiple())
        {
            await Assert.That(file.Contains("contentBytes")).IsTrue();
            await Assert.That(file.Contains("content")).IsFalse();
            await Assert.That(file["contentBytes"].BsonType).IsEqualTo(BsonType.Binary);
            await Assert.That(file["contentBytes"].AsByteArray).IsEquivalentTo(PngLikePayload, CollectionOrdering.Matching);
        }

        var roundTripped = BsonSerializer.Deserialize<PackageRevisionContentDocument>(bson);
        await Assert.That(roundTripped.Files["icon64.png"].Content).IsEquivalentTo(PngLikePayload, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Deserialize_LegacyContentString_ReEncodesToTheSameBytes()
    {
        var content = "pkgname=shelly\n";
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = $"sha256:{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}";
        var legacy = new BsonDocument
        {
            ["_id"] = "shelly:legacy",
            ["packageName"] = "shelly",
            ["revisionId"] = "legacy",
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

        var document = BsonSerializer.Deserialize<PackageRevisionContentDocument>(legacy);
        var file = document.Files["PKGBUILD"];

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
    public async Task Create_FileExactlyAtPerFileLimit_Accepts()
    {
        var snapshot = PackageSnapshotFactory.Create(
            "pkg", TestFiles.Text(("a.txt", new string('a', 10))), 10, "aur", "seed from AUR");

        await Assert.That(snapshot.Content.Files["a.txt"].Size).IsEqualTo(10);
    }

    [Test]
    public async Task Create_FileOverPerFileLimit_Rejects()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => PackageSnapshotFactory.Create(
            "pkg", TestFiles.Text(("big.txt", new string('a', 11))), 10, "aur", "seed from AUR"));

        await Assert.That(ex.Message).IsEqualTo("File 'big.txt' is 11 bytes which exceeds the per-file limit of 10 bytes.");
    }

    [Test]
    public async Task Create_BinaryFileOverPerFileLimit_RejectsOnRawByteCount()
    {
        var oversized = Enumerable.Repeat((byte)0xFF, 11).ToArray();

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => PackageSnapshotFactory.Create(
            "pkg", new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["icon.png"] = oversized },
            10, "aur", "seed from AUR"));

        await Assert.That(ex.Message).IsEqualTo("File 'icon.png' is 11 bytes which exceeds the per-file limit of 10 bytes.");
    }

    [Test]
    public async Task Create_MultiByteContentOverPerFileLimit_RejectsOnUtf8Bytes()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => PackageSnapshotFactory.Create(
            "pkg", TestFiles.Text(("a.txt", "🌍🌍")), 7, "aur", "seed from AUR"));

        await Assert.That(ex.Message).IsEqualTo("File 'a.txt' is 8 bytes which exceeds the per-file limit of 7 bytes.");
    }
}
