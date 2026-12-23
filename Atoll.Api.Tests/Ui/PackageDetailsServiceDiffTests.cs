using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Ui;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Ui;

/// <summary>
///     GetDiffAsync classification and cap behavior with a stub differ, so the whole file is git-free.
///     Output shape of the real CLI is pinned separately in Packages/Git/GitTextDifferTests.
/// </summary>
public sealed class PackageDetailsServiceDiffTests
{
    private const string Name = "shelly-bin";

    private PackageIndexStore _store = null!;
    private InMemoryPackageRepository _repository = null!;
    private InMemoryPackageSecurityRepository _securityRepository = null!;
    private FakeTextDiffer _differ = null!;
    private PackageDetailsService _service = null!;

    [Before(Test)]
    public void Initialize()
    {
        _store = new PackageIndexStore();
        _store.Replace(TestData.LoadSampleIndexes());
        _repository = new InMemoryPackageRepository();
        _securityRepository = new InMemoryPackageSecurityRepository();
        _differ = new FakeTextDiffer();
        _service = new PackageDetailsService(
            _store,
            _repository,
            _securityRepository,
            new PackageSecurityAccess(_repository, _securityRepository, Options.Create(new AtollOptions())),
            _differ);
    }


    [Test]
    public async Task GetDiffAsync_UnknownPackageAndUnseeded_ReturnsNullAndEmptyView()
    {
        await Assert.That(await _service.GetDiffAsync("no-such-package", null, null, TestContext.Current!.Execution.CancellationToken)).IsNull();

        var unseeded = await _service.GetDiffAsync("portable-kit", null, null, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(unseeded).IsNotNull();
        await Assert.That(unseeded.Files).IsEmpty();
        await Assert.That(unseeded.ToRevisionId).IsEqualTo(string.Empty);
        await Assert.That(_differ.Calls).IsEmpty();
    }

    [Test]
    public async Task GetDiffAsync_NoRevisionArguments_DefaultsToParentOfHead()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"));
        await AppendAsync("rev-2", Files("pkgname=two\n"));
        await AppendAsync("rev-3", Files("pkgname=three\n"));

        var diff = await _service.GetDiffAsync(Name, null, null, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        await Assert.That(diff.FromRevisionId).IsEqualTo("rev-2");
        await Assert.That(diff.ToRevisionId).IsEqualTo("rev-3");
        await Assert.That(diff.FromFellBack).IsFalse();
        await Assert.That(diff.ToFellBack).IsFalse();
    }

    [Test]
    public async Task GetDiffAsync_OldestRevision_TreatsEveryFileAsAdded()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"));
        await AppendAsync("rev-2", Files("pkgname=two\n"));

        var diff = await _service.GetDiffAsync(Name, null, "rev-1", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        // rev-1 is the oldest, so there is no base: an empty base, not a bogus diff against the newer head.
        await Assert.That(diff.FromRevisionId).IsEqualTo(string.Empty);
        await Assert.That(diff.Identical).IsFalse();
        var file = await Assert.That(diff.Files).HasSingleItem();
        await Assert.That(file.Kind).IsEqualTo(DiffChangeKind.Added);
        await Assert.That(file.OldSize).IsEqualTo(0);
    }

    [Test]
    public async Task GetDiffAsync_SameFromAndTo_ShortCircuitsWithoutCallingDiffer()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"));

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-1", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        await Assert.That(diff.Identical).IsTrue();
        await Assert.That(diff.Files).IsEmpty();
        await Assert.That(diff.ChangedFileCount).IsEqualTo(0);
        await Assert.That(_differ.Calls).IsEmpty();
    }

    [Test]
    public async Task GetDiffAsync_MixedChanges_ClassifiesKindsAndSkipsUnchanged()
    {
        await SeedAsync("rev-1", new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = File("pkgname=old\n"),
            ["gone.txt"] = File("bye\n"),
            ["same.txt"] = File("identical\n")
        });
        await AppendAsync("rev-2",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = File("pkgname=new\n"),
                ["same.txt"] = File("identical\n"),
                ["added.txt"] = File("hello\n")
            });

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var byPath = diff.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        await Assert.That(diff.ChangedFileCount).IsEqualTo(3);
        await Assert.That(byPath["PKGBUILD"].Kind).IsEqualTo(DiffChangeKind.Modified);
        await Assert.That(byPath["added.txt"].Kind).IsEqualTo(DiffChangeKind.Added);
        await Assert.That(byPath["gone.txt"].Kind).IsEqualTo(DiffChangeKind.Removed);
        await Assert.That(byPath.ContainsKey("same.txt")).IsFalse();
        // A null side reports size 0 rather than a placeholder.
        await Assert.That(byPath["gone.txt"].NewSize).IsEqualTo(0);
        await Assert.That(byPath["added.txt"].OldSize).IsEqualTo(0);
        // Every chunk comes back keyed by the caller's path.
        await Assert.That(diff.Files).All(file => file.UnifiedDiff != null);
    }

    [Test]
    public async Task GetDiffAsync_WhitespaceOnlyChange_IsStillModified()
    {
        await SeedAsync("rev-1", Files("pkgname=test\n"));
        await AppendAsync("rev-2", Files("pkgname=test \n"));

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        // No -w/-b: a trailing-space edit in a PKGBUILD is exactly the change a reviewer needs to see.
        var changedFile = await Assert.That(diff.Files).HasSingleItem();
        await Assert.That(changedFile.Kind).IsEqualTo(DiffChangeKind.Modified);
    }

    [Test]
    public async Task GetDiffAsync_BinarySide_ClassifiedWithoutCallingDiffer()
    {
        // A NUL in the leading probe is what LooksBinary keys on; written as an escape so it stays visible.
        const string binaryContent = "\0PNG fake payload";

        await SeedAsync("rev-1", Files("pkgname=old\n"));
        await AppendAsync("rev-2",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = File("pkgname=new\n"),
                ["logo.png"] = File(binaryContent)
            });

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var binary = await Assert.That(diff.Files).HasSingleItem(f => string.Equals(f.Path, "logo.png", StringComparison.Ordinal));
        await Assert.That(binary.Kind).IsEqualTo(DiffChangeKind.Binary);
        await Assert.That(binary.UnifiedDiff).IsNull();
        await Assert.That(_differ.Calls).DoesNotContain(entry => string.Equals(entry.Path, "logo.png", StringComparison.Ordinal));
        // Binary wins over "added", so the size delta is what preserves the direction of the change.
        await Assert.That(binary.OldSize).IsEqualTo(0);
        await Assert.That(binary.NewSize).IsEqualTo(binaryContent.Length);
    }

    [Test]
    public async Task GetDiffAsync_InvalidUtf8Side_ClassifiedBinaryWithoutCallingDiffer()
    {
        // A real PNG signature followed by invalid UTF-8; the whole array fails the strict decode.
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];

        await SeedAsync("rev-1", Files("pkgname=old\n"));
        await AppendAsync("rev-2",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = File("pkgname=new\n"),
                ["icon64.png"] = File(png)
            });

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var binary = await Assert.That(diff.Files).HasSingleItem(f => string.Equals(f.Path, "icon64.png", StringComparison.Ordinal));
        using (Assert.Multiple())
        {
            await Assert.That(binary.Kind).IsEqualTo(DiffChangeKind.Binary);
            await Assert.That(binary.UnifiedDiff).IsNull();
            await Assert.That(binary.NewSize).IsEqualTo(png.Length);
            await Assert.That(_differ.Calls).DoesNotContain(entry => string.Equals(entry.Path, "icon64.png", StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task GetDiffAsync_BinaryToTextChange_ClassifiedBinary()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];

        await SeedAsync("rev-1",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal) { ["icon64.png"] = File(png) });
        // Present on both sides but only one decodes as text: still binary, so the differ is not called.
        await AppendAsync("rev-2",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal) { ["icon64.png"] = File("now text\n") });

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var binary = await Assert.That(diff.Files).HasSingleItem();
        await Assert.That(binary.Kind).IsEqualTo(DiffChangeKind.Binary);
        await Assert.That(_differ.Calls).IsEmpty();
    }

    [Test]
    public async Task GetDiffAsync_OversizedSide_ClassifiedTooLargeWithoutCallingDiffer()
    {
        var huge = new string('x', PackageDetailsService.DiffFileRenderChars + 1);
        await SeedAsync("rev-1", new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["big.txt"] = File(huge)
        });
        await AppendAsync("rev-2",
            new Dictionary<string, PackageFile>(StringComparer.Ordinal) { ["big.txt"] = File(huge + "y") });

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var file = await Assert.That(diff.Files).HasSingleItem();
        await Assert.That(file.Kind).IsEqualTo(DiffChangeKind.TooLarge);
        await Assert.That(file.UnifiedDiff).IsNull();
        await Assert.That(_differ.Calls).IsEmpty();
        // Per-file TooLarge is self-describing on the page, so it is not a list-level truncation.
        await Assert.That(diff.Truncated).IsFalse();
        // Sizes still report, so the page can say what was skipped.
        await Assert.That(file.OldSize).IsEqualTo(huge.Length);
    }

    [Test]
    public async Task GetDiffAsync_TotalCharacterCap_SetsTruncatedAndStopsFeedingDiffer()
    {
        // Each side stays under the per-file cap, so only the aggregate cap can bite.
        var chunk = new string('y', 100_000);
        var files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["a.txt"] = File(chunk),
            ["b.txt"] = File(chunk),
            ["c.txt"] = File(chunk)
        };
        await SeedAsync("rev-1", files);
        await AppendAsync("rev-2", new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            ["a.txt"] = File(chunk + "1"),
            ["b.txt"] = File(chunk + "2"),
            ["c.txt"] = File(chunk + "3")
        });

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        await Assert.That(diff.Truncated).IsTrue();
        await Assert.That(diff.ChangedFileCount).IsEqualTo(3);
        // The first file fits under ContentRenderChars; every later one would push past it.
        await Assert.That(_differ.Calls).HasSingleItem();
        await Assert.That(diff.Files.Count).IsEqualTo(3);
        await Assert.That(diff.Files).Contains(f => f.UnifiedDiff is null);
    }

    [Test]
    public async Task GetDiffAsync_ChangedFileCap_TruncatesRenderedList()
    {
        var old = new Dictionary<string, PackageFile>(StringComparer.Ordinal);
        var changed = new Dictionary<string, PackageFile>(StringComparer.Ordinal);
        for (var i = 0; i < PackageDetailsService.TreeRenderCap + 5; i++)
        {
            old[$"f{i:000}.txt"] = File("a\n");
            changed[$"f{i:000}.txt"] = File("b\n");
        }

        await SeedAsync("rev-1", old);
        await AppendAsync("rev-2", changed);

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        await Assert.That(diff.Files.Count).IsEqualTo(PackageDetailsService.TreeRenderCap);
        await Assert.That(diff.ChangedFileCount).IsEqualTo(PackageDetailsService.TreeRenderCap + 5);
        await Assert.That(diff.Truncated).IsTrue();
    }

    [Test]
    public async Task GetDiffAsync_UnknownFromAndTo_FallsBackWithoutThrowing()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"));
        await AppendAsync("rev-2", Files("pkgname=two\n"));

        var badTo = await _service.GetDiffAsync(Name, null, "garbage", TestContext.Current!.Execution.CancellationToken);
        var badFrom = await _service.GetDiffAsync(Name, "garbage", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(badTo).IsNotNull();
        await Assert.That(badFrom).IsNotNull();
        // An unknown target falls back to head, and the default base is then head's parent.
        await Assert.That(badTo.ToFellBack).IsTrue();
        await Assert.That(badTo.ToRevisionId).IsEqualTo("rev-2");
        await Assert.That(badTo.FromRevisionId).IsEqualTo("rev-1");
        await Assert.That(badTo.Identical).IsFalse();
        // An unknown base falls back to head, which is also the target here - so it is the same-revision case.
        await Assert.That(badFrom.FromFellBack).IsTrue();
        await Assert.That(badFrom.FromRevisionId).IsEqualTo("rev-2");
        await Assert.That(badFrom.Identical).IsTrue();
    }

    [Test]
    public async Task GetDiffAsync_DifferFailure_DegradesInsteadOfThrowing()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"));
        await AppendAsync("rev-2", Files("pkgname=two\n"));
        _differ.Throw = true;

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        await Assert.That(diff.DiffUnavailable).IsTrue();
        // The classified list still renders: paths, kinds, and sizes need no git.
        var changedFile = await Assert.That(diff.Files).HasSingleItem();
        await Assert.That(changedFile.Kind).IsEqualTo(DiffChangeKind.Modified);
        await Assert.That(diff.Files).All(file => file.UnifiedDiff == null);
    }

    [Test]
    public async Task GetDiffAsync_MissingContentDocument_TreatsSideAsEmpty()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"));
        await _repository.AppendRevisionAsync(
            Name,
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(Name, "rev-2"),
                PackageName = Name,
                RevisionId = "rev-2",
                CreatedAt = DateTimeOffset.UtcNow,
                Author = "test",
                Message = "appended",
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            },
            maxRevisions: 10, ct: TestContext.Current!.Execution.CancellationToken);
        await _securityRepository.PromoteHeadAsync(Name, "rev-2", TestContext.Current!.Execution.CancellationToken);

        // rev-2 was never stored, so every file in rev-1 reads as removed rather than dereferencing null.
        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var file = await Assert.That(diff.Files).HasSingleItem();
        await Assert.That(file.Kind).IsEqualTo(DiffChangeKind.Removed);
        await Assert.That(file.NewSize).IsEqualTo(0);
    }

    [Test]
    public async Task GetDiffAsync_HostilePaths_ClassifiedWithoutTouchingFilesystem()
    {
        const string traversal = "../../etc/passwd";
        const string spaced = "dir with spaces/file name.txt";
        const string absolute = "/etc/shadow";
        var old = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            [traversal] = File("old\n"),
            [spaced] = File("old\n"),
            [absolute] = File("same\n")
        };
        var changed = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
        {
            [traversal] = File("new\n"),
            [spaced] = File("new\n"),
            [absolute] = File("same\n")
        };

        await SeedAsync("rev-1", old);
        await AppendAsync("rev-2", changed);

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        var byPath = diff.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        await Assert.That(diff.ChangedFileCount).IsEqualTo(2);
        await Assert.That(byPath.Values).All(file => file.Kind == DiffChangeKind.Modified);
        // The paths reach the differ verbatim; making a temp tree safe is the differ's job, not this layer's.
        await Assert.That(_differ.Calls).Contains(entry => string.Equals(entry.Path, traversal, StringComparison.Ordinal));
        await Assert.That(_differ.Calls).Contains(entry => string.Equals(entry.Path, spaced, StringComparison.Ordinal));
    }

    [Test]
    public async Task GetDiffAsync_FlaggedRevision_GatesBannerButNotDiff()
    {
        await SeedAsync("rev-1", Files("pkgname=one\n"), SecurityStatus.Flagged);
        await AppendAsync("rev-2", Files("pkgname=two\n"));
        await _securityRepository.ScanRevisionAsync(Name, "rev-2", SecurityStatus.Flagged,
            new SecurityFinding("evil-curl", FindingSeverity.High, "pipes curl into sh", "", "PKGBUILD"));

        var diff = await _service.GetDiffAsync(Name, "rev-1", "rev-2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(diff).IsNotNull();
        // Same posture as the Files tab: a flagged revision is still inspectable in the UI.
        await Assert.That(diff.Access.Allowed).IsFalse();
        await Assert.That(diff.Files).HasSingleItem();
    }

    private static PackageFile File(string content) => PackageFileFactory.FromText(content);

    private static PackageFile File(byte[] content) => PackageFileFactory.FromBytes(content);

    private static Dictionary<string, PackageFile> Files(string pkgbuild) =>
        new(StringComparer.Ordinal) { ["PKGBUILD"] = File(pkgbuild) };

    private Task SeedAsync(
        string sha,
        Dictionary<string, PackageFile> files,
        SecurityStatus? status = null)
    {
        return SeedCoreAsync(sha, files, status);
    }

    private async Task SeedCoreAsync(
        string sha,
        Dictionary<string, PackageFile> files,
        SecurityStatus? status)
    {
        await _repository.InsertSeedAsync(
            new PackageDocument
            {
                Id = Name,
                PackageName = Name,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                HeadRevisionId = sha,
                Revisions =
                [
                    new PackageRevisionDocument
                    {
                        RevisionId = sha,
                        CreatedAt = DateTimeOffset.UtcNow,
                        Author = "test",
                        Message = "seed"
                    }
                ]
            },
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(Name, sha),
                PackageName = Name,
                RevisionId = sha,
                CreatedAt = DateTimeOffset.UtcNow,
                Author = "test",
                Message = "seed",
                Files = files
            },
            TestContext.Current!.Execution.CancellationToken);

        if (status is not null)
            await _securityRepository.ScanRevisionAsync(Name, sha, status.Value);
    }

    private Task AppendAsync(string sha, Dictionary<string, PackageFile> files) => AppendCoreAsync(sha, files);

    private async Task AppendCoreAsync(string sha, Dictionary<string, PackageFile> files)
    {
        await _repository.AppendRevisionAsync(
            Name,
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(Name, sha),
                PackageName = Name,
                RevisionId = sha,
                CreatedAt = DateTimeOffset.UtcNow,
                Author = "test",
                Message = "appended",
                Files = files
            },
            maxRevisions: 10, ct: TestContext.Current!.Execution.CancellationToken);
    }
}
