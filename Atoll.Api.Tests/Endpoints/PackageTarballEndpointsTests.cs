using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Endpoints;

public sealed class PackageTarballEndpointsTests : IDisposable
{
    private static readonly UnixFileMode RegularFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private static readonly UnixFileMode ExecutableFileMode = RegularFileMode
        | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private readonly HttpClient _client;
    private readonly SecurityTestFactory _factory;

    public PackageTarballEndpointsTests()
    {
        _factory = new SecurityTestFactory();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private sealed record TarEntryData(string Name, UnixFileMode Mode, TarEntryType EntryType, byte[] Content)
    {
        public string Text => Encoding.UTF8.GetString(Content);
    }

    [Test]
    public async Task TarballAsync_PendingHeadRevision_ServesTarball()
    {
        await SeedAsync(SecurityStatus.Pending);

        var response = await _client.GetAsync("/v1/packages/pkg/tarball", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/gzip");
        await Assert.That(response.Content.Headers.ContentDisposition?.FileName).IsEqualTo("pkg-rev-1.tar.gz");

        var entries = await ReadTarballAsync(response);
        await Assert.That(entries).HasSingleItem();
        using (Assert.Multiple())
        {
            await Assert.That(entries[0].Name).IsEqualTo("pkg/PKGBUILD");
            await Assert.That(entries[0].EntryType).IsEqualTo(TarEntryType.RegularFile);
            await Assert.That(entries[0].Text).IsEqualTo("pkgname=test\n");
            await Assert.That(entries[0].Mode).IsEqualTo(RegularFileMode);
        }
    }

    [Test]
    public async Task TarballAsync_FlaggedHeadRevision_ServesTarballWhileContentJsonForbidden()
    {
        await SeedAsync(SecurityStatus.Flagged);

        var tarball = await _client.GetAsync("/v1/packages/pkg/tarball", TestContext.Current!.Execution.CancellationToken);
        var contentJson = await _client.GetAsync("/v1/packages/pkg", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(tarball.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(contentJson.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }
    }

    [Test]
    public async Task TarballAsync_PinnedRevision_ServesRequestedRevision()
    {
        await SeedTwoRevisionsAsync(verified: SecurityStatus.Verified, flagged: SecurityStatus.Flagged);

        var flagged = await _client.GetAsync("/v1/packages/pkg/tarball?rev=rev-2", TestContext.Current!.Execution.CancellationToken);
        var verified = await _client.GetAsync("/v1/packages/pkg/tarball?rev=rev-1", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(flagged.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(flagged.Content.Headers.ContentDisposition?.FileName).IsEqualTo("pkg-rev-2.tar.gz");
            await Assert.That((await ReadTarballAsync(flagged)).Single().Text).IsEqualTo("pkgname=test2\n");

            await Assert.That(verified.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await ReadTarballAsync(verified)).Single().Text).IsEqualTo("pkgname=test\n");
        }
    }

    [Test]
    public async Task TarballAsync_UnknownRevision_ReturnsNotFoundWithoutHeadFallback()
    {
        await SeedAsync(SecurityStatus.Verified);

        var response = await _client.GetAsync("/v1/packages/pkg/tarball?rev=rev-9", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task TarballAsync_UnknownPackage_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/v1/packages/missing/tarball", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task TarballAsync_ShellScripts_GetSameExecBitsAsClones()
    {
        await _factory.Repository.InsertSeedAsync(Doc("pkg"), SeedRevision("pkg", new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test\n", size: 13),
            ["helper.sh"] = PackageFileFactory.FromText("#!/bin/sh\necho hi\n", hash: "h2", size: 18)
        }), TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.MarkPendingAsync("pkg", "rev-1", true, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);

        var response = await _client.GetAsync("/v1/packages/pkg/tarball", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var entries = await ReadTarballAsync(response);
        using (Assert.Multiple())
        {
            await Assert.That(entries.Single(e => string.Equals(e.Name, "pkg/PKGBUILD", StringComparison.Ordinal)).Mode).IsEqualTo(RegularFileMode);
            await Assert.That(entries.Single(e => string.Equals(e.Name, "pkg/helper.sh", StringComparison.Ordinal)).Mode).IsEqualTo(ExecutableFileMode);
        }
    }

    [Test]
    public async Task TarballAsync_BinaryFile_PreservesRawBytes()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0xFF];
        await _factory.Repository.InsertSeedAsync(Doc("pkg"), SeedRevision("pkg", new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test\n", size: 13),
            ["icon64.png"] = PackageFileFactory.FromBytes(png)
        }), TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.ScanRevisionAsync("pkg", "rev-1", SecurityStatus.Verified);

        var response = await _client.GetAsync("/v1/packages/pkg/tarball", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var entries = await ReadTarballAsync(response);
        await Assert.That(entries.Single(e => string.Equals(e.Name, "pkg/icon64.png", StringComparison.Ordinal)).Content).IsEquivalentTo(png, CollectionOrdering.Matching);
    }

    private async Task SeedAsync(SecurityStatus status)
    {
        await _factory.Repository.InsertSeedAsync(Doc("pkg"), SeedRevision("pkg"), TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.ScanRevisionAsync("pkg", "rev-1", status);
    }

    private async Task SeedTwoRevisionsAsync(SecurityStatus verified, SecurityStatus flagged)
    {
        var rev2 = new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId("pkg", "rev-2"),
            PackageName = "pkg",
            RevisionId = "rev-2",
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = "update",
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test2\n", hash: "h2", size: 14)
            }
        };

        await _factory.Repository.InsertSeedAsync(Doc("pkg"), SeedRevision("pkg"), TestContext.Current!.Execution.CancellationToken);
        await _factory.Repository.AppendRevisionAsync("pkg", rev2, 10, TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.MarkPendingAsync("pkg", "rev-1", false, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.MarkPendingAsync("pkg", "rev-2", true, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.CompleteScanAsync("pkg", verified);
        await _factory.SecurityRepository.CompleteScanAsync("pkg", flagged);
    }

    private static PackageDocument Doc(string name)
    {
        return new PackageDocument
        {
            Id = name,
            PackageName = name,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            HeadRevisionId = "rev-1",
            Revisions =
            [
                new PackageRevisionDocument
                {
                    RevisionId = "rev-1",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Author = "test",
                    Message = "seed"
                }
            ]
        };
    }

    private static PackageRevisionContentDocument SeedRevision(
        string name,
        Dictionary<string, PackageFile>? files = null)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId(name, "rev-1"),
            PackageName = name,
            RevisionId = "rev-1",
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = "seed",
            Files = files ?? new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test\n", size: 13)
            }
        };
    }

    private static async Task<List<TarEntryData>> ReadTarballAsync(HttpResponseMessage response)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current!.Execution.CancellationToken);
        await using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);

        var entries = new List<TarEntryData>();
        while (await tar.GetNextEntryAsync(cancellationToken: TestContext.Current!.Execution.CancellationToken) is { } entry)
        {
            if (entry.DataStream is not { } data) continue;
            using var buffer = new MemoryStream();
            await data.CopyToAsync(buffer, TestContext.Current!.Execution.CancellationToken);
            entries.Add(new TarEntryData(entry.Name, entry.Mode, entry.EntryType, buffer.ToArray()));
        }

        return entries;
    }
}
