using System.Text;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Ui;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Ui;

public sealed class PackageDetailsServiceTests
{
    private PackageIndexStore _store = null!;
    private InMemoryPackageRepository _repository = null!;
    private InMemoryPackageSecurityRepository _securityRepository = null!;
    private PackageDetailsService _service = null!;

    private const string Name = "shelly-bin";

    [Before(Test)]
    public void Initialize()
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
    }


    [Test]
    public async Task GetRevisionsAsync_OrdersNewestFirstMarksHeadAndJoinsScanStatuses()
    {
        await SeedRevisionAsync("rev-1", "old head", SecurityStatus.Flagged, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "sync from upstream", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var result = await _service.GetRevisionsAsync(Name, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result).IsNotNull();
        await Assert.That(result.Rows.Select(row => row.Sha)).IsEquivalentTo(["rev-2", "rev-1"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(result.TotalRevisions).IsEqualTo(2);
        await Assert.That(result.IsTruncated).IsFalse();
        await Assert.That(result.HeadRevisionId).IsEqualTo("rev-2");
        await Assert.That(result.Rows[0].IsHead).IsTrue();
        await Assert.That(result.Rows[0].Message).IsEqualTo("sync from upstream");
        await Assert.That(result.Rows[0].Status).IsEqualTo(SecurityStatus.Verified);
        await Assert.That(result.Rows[1].IsHead).IsFalse();
        await Assert.That(result.Rows[1].Status).IsEqualTo(SecurityStatus.Flagged);
    }

    [Test]
    public async Task GetAsync_StrayScanRow_IsExcludedFromScans()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified);
        // Orphan shape: a scan row whose revision is absent from the retained history.
        await _securityRepository.MarkPendingAsync(Name, "rev-99", false, requiredPolicyVersion: 1,
            ct: TestContext.Current!.Execution.CancellationToken);

        var details = await _service.GetAsync(Name, null, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(details!.Scans.Select(scan => scan.RevisionId)).IsEquivalentTo(["rev-1"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task GetRevisionsAsync_MarksUnscannedRevisionsWithNullStatus()
    {
        await SeedRevisionAsync("rev-1", "seed");

        var result = await _service.GetRevisionsAsync(Name, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result!.Rows.Single().Status).IsNull();
    }

    [Test]
    public async Task GetRevisionsAsync_TruncatesBeyondRenderCap()
    {
        await InsertDocAsync();
        // The seed doc already holds one revision; append more to land above the cap.
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i < PackageDetailsService.RevisionRenderCap + 4; i++)
            await AppendAsync($"rev-{i:000}", start.AddMinutes(i));

        var result = await _service.GetRevisionsAsync(Name, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result!.TotalRevisions).IsEqualTo(PackageDetailsService.RevisionRenderCap + 5);
        await Assert.That(result.Rows.Count).IsEqualTo(PackageDetailsService.RevisionRenderCap);
        await Assert.That(result.IsTruncated).IsTrue();
        // Newest first: the last appended revision leads the rendered page.
        await Assert.That(result.Rows[0].Sha).IsEqualTo($"rev-{PackageDetailsService.RevisionRenderCap + 3:000}");
    }

    [Test]
    public async Task GetRevisionsAsync_ReturnsNullForUnknownPackageAndEmptyForUnseeded()
    {
        await Assert.That(await _service.GetRevisionsAsync("no-such-package", TestContext.Current!.Execution.CancellationToken)).IsNull();

        var unseeded = await _service.GetRevisionsAsync("portable-kit", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(unseeded!.Rows).IsEmpty();
        await Assert.That(unseeded.TotalRevisions).IsEqualTo(0);
    }

    [Test]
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

        var view = await _service.GetFilesAsync(Name, null, null, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(view!.Access.Allowed).IsTrue();
        await Assert.That(view.Entries.Select(entry => entry.Path)).IsEquivalentTo(["sub/deep/notes.txt", "sub/hook.sh", ".SRCINFO", "PKGBUILD", "zzz.txt"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(view.IsHead).IsTrue();
        await Assert.That(view.SelectedPath).IsNull();
        await Assert.That(view.EntriesTruncated).IsFalse();
    }

    [Test]
    public async Task GetFilesAsync_ReturnsSelectedFileContent()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: Files("line one\nline two\n"));

        var view = await _service.GetFilesAsync(Name, null, "PKGBUILD", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(view!.SelectedPath).IsEqualTo("PKGBUILD");
        await Assert.That(view.Content).IsEqualTo("line one\nline two\n");
        await Assert.That(view.IsBinary).IsFalse();
        await Assert.That(view.IsTruncated).IsFalse();
        await Assert.That(view.FileNotFound).IsFalse();
    }

    [Test]
    public async Task GetFilesAsync_MarksMissingPathAsFileNotFound()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified);

        var view = await _service.GetFilesAsync(Name, null, "not-there.txt", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(view!.FileNotFound).IsTrue();
        await Assert.That(view.Content).IsNull();
    }

    [Test]
    public async Task GetFilesAsync_ServesFlaggedRevisionsForUiInspection()
    {
        await SeedRevisionAsync("rev-1", "old", SecurityStatus.Flagged, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "new", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var blocked = await _service.GetFilesAsync(Name, "rev-1", "PKGBUILD", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(blocked!.Access.Allowed).IsFalse();
        await Assert.That(blocked.Access.ReasonCode).IsEqualTo(SecurityAccessReasonCodes.Flagged);
        await Assert.That(blocked.Entries.Select(entry => entry.Path)).IsEquivalentTo(["PKGBUILD"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(blocked.Content).IsEqualTo("pkgname=old\n");

        var allowed = await _service.GetFilesAsync(Name, "rev-2", "PKGBUILD", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(allowed!.Access.Allowed).IsTrue();
        await Assert.That(allowed.Content).IsEqualTo("pkgname=new\n");
        await Assert.That(allowed.IsHead).IsTrue();
    }

    [Test]
    public async Task GetFilesAsync_FallsBackToHeadForUnknownRevision()
    {
        await SeedRevisionAsync("rev-1", "old", SecurityStatus.Verified, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "new", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var fellBack = await _service.GetFilesAsync(Name, "garbage", "PKGBUILD", TestContext.Current!.Execution.CancellationToken);
        var pinned = await _service.GetFilesAsync(Name, "rev-1", "PKGBUILD", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(fellBack!.RevisionFellBack).IsTrue();
        await Assert.That(fellBack.RevisionId).IsEqualTo("rev-2");
        await Assert.That(fellBack.Content).IsEqualTo("pkgname=new\n");

        await Assert.That(pinned!.RevisionFellBack).IsFalse();
        await Assert.That(pinned.RevisionId).IsEqualTo("rev-1");
        await Assert.That(pinned.IsHead).IsFalse();
        await Assert.That(pinned.Content).IsEqualTo("pkgname=old\n");
    }

    [Test]
    public async Task GetFilesAsync_DetectsBinaryFiles()
    {
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["blob.bin"] = PackageFileFactory.FromText("abc\0def", size: 7)
        });

        var view = await _service.GetFilesAsync(Name, null, "blob.bin", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(view!.IsBinary).IsTrue();
        await Assert.That(view.Content).IsNull();
    }

    [Test]
    public async Task GetFilesAsync_InvalidUtf8_IsBinaryAndReportsRawSize()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["icon64.png"] = PackageFileFactory.FromBytes(png)
        });

        var view = await _service.GetFilesAsync(Name, null, "icon64.png", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(view!.IsBinary).IsTrue();
            await Assert.That(view.Content).IsNull();
            await Assert.That(view.ContentBytes).IsEqualTo(png.Length);
        }
    }

    [Test]
    public async Task GetFilesAsync_Utf8BomAndMultibyteText_IsDisplayedUnchanged()
    {
        const string text = "\uFEFFpkgdesc=\"naïve 日本語\"\n";
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified, files: new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = PackageFileFactory.FromText(text)
        });

        var view = await _service.GetFilesAsync(Name, null, "PKGBUILD", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(view!.IsBinary).IsFalse();
            await Assert.That(view.Content).IsEqualTo(text);
            await Assert.That(view.ContentBytes).IsEqualTo(Encoding.UTF8.GetByteCount(text));
        }
    }

    [Test]
    public async Task GetFilesAsync_TruncatesLargeContent()
    {
        var large = new string('a', PackageDetailsService.ContentRenderChars + 1000);
        await SeedRevisionAsync("rev-1", "seed", SecurityStatus.Verified,
            files: new Dictionary<string, PackageFile>(StringComparer.Ordinal) { ["big.txt"] = PackageFileFactory.FromText(large) });

        var view = await _service.GetFilesAsync(Name, null, "big.txt", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(view!.IsTruncated).IsTrue();
        await Assert.That(view.Content!.Length).IsEqualTo(PackageDetailsService.ContentRenderChars);
        await Assert.That(view.ContentBytes).IsEqualTo(large.Length);
    }

    [Test]
    public async Task GetFilesAsync_ReturnsNullForUnknownPackageAndEmptyForUnseeded()
    {
        await Assert.That(await _service.GetFilesAsync("no-such-package", null, null, TestContext.Current!.Execution.CancellationToken)).IsNull();

        var unseeded = await _service.GetFilesAsync("portable-kit", null, null, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(unseeded!.Entries).IsEmpty();
        await Assert.That(unseeded.Access.Allowed).IsTrue();
    }

    [Test]
    public async Task GetAsync_ResolvesRevisionPinWithHeadFallback()
    {
        await SeedRevisionAsync("rev-1", "old", SecurityStatus.Flagged, files: Files("pkgname=old\n"));
        await SeedRevisionAsync("rev-2", "new", SecurityStatus.Verified, files: Files("pkgname=new\n"));

        var head = await _service.GetAsync(Name, ct: TestContext.Current!.Execution.CancellationToken);
        var pinned = await _service.GetAsync(Name, "rev-1", TestContext.Current!.Execution.CancellationToken);
        var garbage = await _service.GetAsync(Name, "garbage", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(head!.SelectedRevisionId).IsEqualTo("rev-2");
        await Assert.That(head.SelectedIsHead).IsTrue();
        await Assert.That(head.RevisionFellBack).IsFalse();
        await Assert.That(head.SelectedScan!.Status).IsEqualTo(SecurityStatus.Verified);

        await Assert.That(pinned!.SelectedRevisionId).IsEqualTo("rev-1");
        await Assert.That(pinned.SelectedIsHead).IsFalse();
        await Assert.That(pinned.RevisionFellBack).IsFalse();
        await Assert.That(pinned.SelectedScan!.Status).IsEqualTo(SecurityStatus.Flagged);

        await Assert.That(garbage!.RevisionFellBack).IsTrue();
        await Assert.That(garbage.SelectedRevisionId).IsEqualTo("rev-2");
    }

    [Test]
    public async Task GetAsync_ReturnsNullForUnknownPackage()
    {
        await Assert.That(await _service.GetAsync("no-such-package", ct: TestContext.Current!.Execution.CancellationToken)).IsNull();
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
            RevisionContent("rev-seed", "seed", DateTimeOffset.UtcNow, Files("pkgname=seed\n")), TestContext.Current!.Execution.CancellationToken);
    }

    /// <summary>Appends a revision on top of the seed document (mirrors the append-then-promote flow).</summary>
    private async Task AppendAsync(string sha, DateTimeOffset createdAt)
    {
        await _repository.AppendRevisionAsync(
            Name,
            RevisionContent(sha, "appended", createdAt, Files($"pkgname={sha}\n")),
            maxRevisions: 10_000, ct: TestContext.Current!.Execution.CancellationToken);
        await _securityRepository.PromoteHeadAsync(Name, sha, TestContext.Current!.Execution.CancellationToken);
    }

    private async Task SeedRevisionAsync(
        string sha,
        string message,
        SecurityStatus? status = null,
        Dictionary<string, PackageFile>? files = null)
    {
        files ??= Files($"pkgname={sha}\n");

        var exists = await _repository.GetHeadAsync(Name, TestContext.Current!.Execution.CancellationToken);
        if (exists is null)
        {
            await InsertDocWithRevisionAsync(sha, message, files);
        }
        else
        {
            await _repository.AppendRevisionAsync(
                Name,
                RevisionContent(sha, message, DateTimeOffset.UtcNow, files),
                maxRevisions: 10, ct: TestContext.Current!.Execution.CancellationToken);
            await _securityRepository.PromoteHeadAsync(Name, sha, TestContext.Current!.Execution.CancellationToken);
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
            RevisionContent(sha, message, DateTimeOffset.UtcNow, files), TestContext.Current!.Execution.CancellationToken);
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
