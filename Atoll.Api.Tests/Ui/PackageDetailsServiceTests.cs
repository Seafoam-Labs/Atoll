using System.Text;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Ui;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Options;
using Xunit;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Ui;

public sealed class PackageDetailsServiceTests : IAsyncLifetime
{
    private PackageIndexStore _store = null!;
    private InMemoryPackageRepository _repository = null!;
    private InMemoryPackageSecurityRepository _securityRepository = null!;
    private PackageDetailsService _service = null!;

    private const string Name = "shelly-bin";

    public ValueTask InitializeAsync()
    {
        _store = new PackageIndexStore();
        _store.Replace(TestData.LoadSampleIndexes());
        _repository = new InMemoryPackageRepository();
        _securityRepository = new InMemoryPackageSecurityRepository();
        _service = new PackageDetailsService(
            _store,
            _repository,
            _securityRepository,
            new PackageSecurityAccess(_repository, _securityRepository, Options.Create(new AtollOptions())),
            new FakeTextDiffer());

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GetRevisionsAsync_OrdersNewestFirstMarksHeadAndJoinsScanStatuses()
    {
        await SeedRevisionAsync("rev-1", "old head", SecurityStatus.Flagged, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "sync from upstream", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var result = await _service.GetRevisionsAsync(Name, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(["rev-2", "rev-1"], result.Rows.Select(row => row.Sha), StringComparer.Ordinal);
        Assert.Equal(2, result.TotalRevisions);
        Assert.False(result.IsTruncated);
        Assert.Equal("rev-2", result.HeadRevisionId);
        Assert.True(result.Rows[0].IsHead);
        Assert.Equal("sync from upstream", result.Rows[0].Message);
        Assert.Equal(SecurityStatus.Verified, result.Rows[0].Status);
        Assert.False(result.Rows[1].IsHead);
        Assert.Equal(SecurityStatus.Flagged, result.Rows[1].Status);
    }

    [Fact]
    public async Task GetAsync_StrayScanRow_IsExcludedFromScans()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified);
        // Orphan shape: a scan row whose revision is absent from the retained history.
        await _securityRepository.MarkPendingAsync(Name, "rev-99", false, requiredPolicyVersion: 1,
            ct: TestContext.Current.CancellationToken);

        var details = await _service.GetAsync(Name, null, TestContext.Current.CancellationToken);

        Assert.Equal(["rev-1"], details!.Scans.Select(scan => scan.RevisionId), StringComparer.Ordinal);
    }

    [Fact]
    public async Task GetRevisionsAsync_MarksUnscannedRevisionsWithNullStatus()
    {
        await SeedRevisionAsync("rev-1", "seed");

        var result = await _service.GetRevisionsAsync(Name, TestContext.Current.CancellationToken);

        Assert.Null(result!.Rows.Single().Status);
    }

    [Fact]
    public async Task GetRevisionsAsync_TruncatesBeyondRenderCap()
    {
        await InsertDocAsync();
        // The seed doc already holds one revision; append more to land above the cap.
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i < PackageDetailsService.RevisionRenderCap + 4; i++)
            await AppendAsync($"rev-{i:000}", start.AddMinutes(i));

        var result = await _service.GetRevisionsAsync(Name, TestContext.Current.CancellationToken);

        Assert.Equal(PackageDetailsService.RevisionRenderCap + 5, result!.TotalRevisions);
        Assert.Equal(PackageDetailsService.RevisionRenderCap, result.Rows.Count);
        Assert.True(result.IsTruncated);
        // Newest first: the last appended revision leads the rendered page.
        Assert.Equal($"rev-{PackageDetailsService.RevisionRenderCap + 3:000}", result.Rows[0].Sha);
    }

    [Fact]
    public async Task GetRevisionsAsync_ReturnsNullForUnknownPackageAndEmptyForUnseeded()
    {
        Assert.Null(await _service.GetRevisionsAsync("no-such-package", TestContext.Current.CancellationToken));

        var unseeded = await _service.GetRevisionsAsync("portable-kit", TestContext.Current.CancellationToken);
        Assert.Empty(unseeded!.Rows);
        Assert.Equal(0, unseeded.TotalRevisions);
    }

    [Fact]
    public async Task GetFilesAsync_ReturnsTreeEntriesSortedDirectoriesFirst()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = File("pkgname=test\n"),
            [".SRCINFO"] = File("pkgname = test\n"),
            ["sub/hook.sh"] = File("#!/bin/sh\n"),
            ["sub/deep/notes.txt"] = File("x\n"),
            ["zzz.txt"] = File("z\n")
        });

        var view = await _service.GetFilesAsync(Name, null, null, TestContext.Current.CancellationToken);

        Assert.True(view!.Access.Allowed);
        Assert.Equal(["sub/deep/notes.txt", "sub/hook.sh", ".SRCINFO", "PKGBUILD", "zzz.txt"],
            view.Entries.Select(entry => entry.Path), StringComparer.Ordinal);
        Assert.True(view.IsHead);
        Assert.Null(view.SelectedPath);
        Assert.False(view.EntriesTruncated);
    }

    [Fact]
    public async Task GetFilesAsync_ReturnsSelectedFileContent()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: Files("line one\nline two\n"));

        var view = await _service.GetFilesAsync(Name, null, "PKGBUILD", TestContext.Current.CancellationToken);

        Assert.Equal("PKGBUILD", view!.SelectedPath);
        Assert.Equal("line one\nline two\n", view.Content);
        Assert.False(view.IsBinary);
        Assert.False(view.IsTruncated);
        Assert.False(view.FileNotFound);
    }

    [Fact]
    public async Task GetFilesAsync_MarksMissingPathAsFileNotFound()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified);

        var view = await _service.GetFilesAsync(Name, null, "not-there.txt", TestContext.Current.CancellationToken);

        Assert.True(view!.FileNotFound);
        Assert.Null(view.Content);
    }

    [Fact]
    public async Task GetFilesAsync_ServesFlaggedRevisionsForUiInspection()
    {
        await SeedRevisionAsync("rev-1", "old", SecurityStatus.Flagged, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "new", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var blocked = await _service.GetFilesAsync(Name, "rev-1", "PKGBUILD", TestContext.Current.CancellationToken);

        Assert.False(blocked!.Access.Allowed);
        Assert.Equal(SecurityAccessReasonCodes.Flagged, blocked.Access.ReasonCode);
        Assert.Equal(["PKGBUILD"], blocked.Entries.Select(entry => entry.Path), StringComparer.Ordinal);
        Assert.Equal("pkgname=old\n", blocked.Content);

        var allowed = await _service.GetFilesAsync(Name, "rev-2", "PKGBUILD", TestContext.Current.CancellationToken);
        Assert.True(allowed!.Access.Allowed);
        Assert.Equal("pkgname=new\n", allowed.Content);
        Assert.True(allowed.IsHead);
    }

    [Fact]
    public async Task GetFilesAsync_FallsBackToHeadForUnknownRevision()
    {
        await SeedRevisionAsync("rev-1", "old", SecurityStatus.Verified, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "new", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var fellBack = await _service.GetFilesAsync(Name, "garbage", "PKGBUILD", TestContext.Current.CancellationToken);
        var pinned = await _service.GetFilesAsync(Name, "rev-1", "PKGBUILD", TestContext.Current.CancellationToken);

        Assert.True(fellBack!.RevisionFellBack);
        Assert.Equal("rev-2", fellBack.RevisionId);
        Assert.Equal("pkgname=new\n", fellBack.Content);

        Assert.False(pinned!.RevisionFellBack);
        Assert.Equal("rev-1", pinned.RevisionId);
        Assert.False(pinned.IsHead);
        Assert.Equal("pkgname=old\n", pinned.Content);
    }

    [Fact]
    public async Task GetFilesAsync_DetectsBinaryFiles()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["blob.bin"] = PackageFileFactory.FromText("abc\0def", size: 7)
        });

        var view = await _service.GetFilesAsync(Name, null, "blob.bin", TestContext.Current.CancellationToken);

        Assert.True(view!.IsBinary);
        Assert.Null(view.Content);
    }

    [Fact]
    public async Task GetFilesAsync_InvalidUtf8_IsBinaryAndReportsRawSize()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["icon64.png"] = PackageFileFactory.FromBytes(png)
        });

        var view = await _service.GetFilesAsync(Name, null, "icon64.png", TestContext.Current.CancellationToken);

        Assert.Multiple(() =>
        {
            Assert.True(view!.IsBinary);
            Assert.Null(view.Content);
            Assert.Equal(png.Length, view.ContentBytes);
        });
    }

    [Fact]
    public async Task GetFilesAsync_Utf8BomAndMultibyteText_IsDisplayedUnchanged()
    {
        const string text = "\uFEFFpkgdesc=\"naïve 日本語\"\n";
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = PackageFileFactory.FromText(text)
        });

        var view = await _service.GetFilesAsync(Name, null, "PKGBUILD", TestContext.Current.CancellationToken);

        Assert.Multiple(() =>
        {
            Assert.False(view!.IsBinary);
            Assert.Equal(text, view.Content);
            Assert.Equal(Encoding.UTF8.GetByteCount(text), view.ContentBytes);
        });
    }

    [Fact]
    public async Task GetFilesAsync_TruncatesLargeContent()
    {
        var large = new string('a', PackageDetailsService.ContentRenderChars + 1000);
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified,
            files: new Dictionary<string, PackageFile>(StringComparer.Ordinal) { ["big.txt"] = PackageFileFactory.FromText(large) });

        var view = await _service.GetFilesAsync(Name, null, "big.txt", TestContext.Current.CancellationToken);

        Assert.True(view!.IsTruncated);
        Assert.Equal(PackageDetailsService.ContentRenderChars, view.Content!.Length);
        Assert.Equal(large.Length, view.ContentBytes);
    }

    [Fact]
    public async Task GetFilesAsync_ReturnsNullForUnknownPackageAndEmptyForUnseeded()
    {
        Assert.Null(await _service.GetFilesAsync("no-such-package", null, null, TestContext.Current.CancellationToken));

        var unseeded = await _service.GetFilesAsync("portable-kit", null, null, TestContext.Current.CancellationToken);
        Assert.Empty(unseeded!.Entries);
        Assert.True(unseeded.Access.Allowed);
    }

    [Fact]
    public async Task GetAsync_ResolvesRevisionPinWithHeadFallback()
    {
        await SeedRevisionAsync("rev-1", "old", SecurityStatus.Flagged, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "new", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var head = await _service.GetAsync(Name, ct: TestContext.Current.CancellationToken);
        var pinned = await _service.GetAsync(Name, "rev-1", TestContext.Current.CancellationToken);
        var garbage = await _service.GetAsync(Name, "garbage", TestContext.Current.CancellationToken);

        Assert.Equal("rev-2", head!.SelectedRevisionId);
        Assert.True(head.SelectedIsHead);
        Assert.False(head.RevisionFellBack);
        Assert.Equal(SecurityStatus.Verified, head.SelectedScan!.Status);

        Assert.Equal("rev-1", pinned!.SelectedRevisionId);
        Assert.False(pinned.SelectedIsHead);
        Assert.False(pinned.RevisionFellBack);
        Assert.Equal(SecurityStatus.Flagged, pinned.SelectedScan!.Status);

        Assert.True(garbage!.RevisionFellBack);
        Assert.Equal("rev-2", garbage.SelectedRevisionId);
    }

    [Fact]
    public async Task GetAsync_ReturnsNullForUnknownPackage()
    {
        Assert.Null(await _service.GetAsync("no-such-package", ct: TestContext.Current.CancellationToken));
    }

    private static Dictionary<string, PackageFile> Files(string pkgbuild)
    {
        return new Dictionary<string, PackageFile>(StringComparer.Ordinal) { ["PKGBUILD"] = File(pkgbuild) };
    }

    private static PackageFile File(string content)
    {
        return PackageFileFactory.FromText(content);
    }

    private async Task InsertDocAsync()
    {
        await _repository.InsertSeedAsync(
            new PackageDocument
            {
                Id = Name,
                PackageName = Name,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                HeadRevisionId = "rev-seed",
                Revisions =
                [
                    new PackageRevisionDocument
                    {
                        RevisionId = "rev-seed",
                        CreatedAt = DateTimeOffset.UtcNow,
                        Author = "test",
                        Message = "seed"
                    }
                ]
            },
            RevisionContent("rev-seed", "seed", DateTimeOffset.UtcNow, Files("pkgname=seed\n")), TestContext.Current.CancellationToken);
    }

    /// <summary>Appends a revision on top of the seed document (mirrors the append-then-promote flow).</summary>
    private async Task AppendAsync(string sha, DateTimeOffset createdAt)
    {
        await _repository.AppendRevisionAsync(
            Name,
            RevisionContent(sha, "appended", createdAt, Files($"pkgname={sha}\n")),
            maxRevisions: 10_000, ct: TestContext.Current.CancellationToken);
        await _securityRepository.PromoteHeadAsync(Name, sha, TestContext.Current.CancellationToken);
    }

    private async Task SeedRevisionAsync(
        string sha,
        string message,
        SecurityStatus? status = null,
        Dictionary<string, PackageFile>? files = null)
    {
        files ??= Files($"pkgname={sha}\n");

        var exists = await _repository.GetHeadAsync(Name, TestContext.Current.CancellationToken);
        if (exists is null)
        {
            await InsertDocWithRevisionAsync(sha, message, files);
        }
        else
        {
            await _repository.AppendRevisionAsync(
                Name,
                RevisionContent(sha, message, DateTimeOffset.UtcNow, files),
                maxRevisions: 10, ct: TestContext.Current.CancellationToken);
            await _securityRepository.PromoteHeadAsync(Name, sha, TestContext.Current.CancellationToken);
        }

        if (status is null)
            return;

        await _securityRepository.ScanRevisionAsync(Name, sha, status.Value);
    }

    private async Task InsertDocWithRevisionAsync(string sha, string message, Dictionary<string, PackageFile> files)
    {
        await _repository.InsertSeedAsync(
            new PackageDocument
            {
                Id = Name,
                PackageName = Name,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                HeadRevisionId = sha,
                Revisions = [RevisionEntry(sha, message, DateTimeOffset.UtcNow)]
            },
            RevisionContent(sha, message, DateTimeOffset.UtcNow, files), TestContext.Current.CancellationToken);
    }

    private static PackageRevisionDocument RevisionEntry(string sha, string message, DateTimeOffset createdAt)
    {
        return new PackageRevisionDocument
        {
            RevisionId = sha,
            CreatedAt = createdAt,
            Author = "test",
            Message = message
        };
    }

    private static PackageRevisionContentDocument RevisionContent(
        string sha,
        string message,
        DateTimeOffset createdAt,
        Dictionary<string, PackageFile> files)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId(Name, sha),
            PackageName = Name,
            RevisionId = sha,
            CreatedAt = createdAt,
            Author = "test",
            Message = message,
            Files = files
        };
    }
}
