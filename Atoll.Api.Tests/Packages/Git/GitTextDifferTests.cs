using System.IO;
using Atoll.Api.Services.Git;
using Atoll.Api.Tests.Support;

namespace Atoll.Api.Tests.Packages.Git;

/// <summary>
///     Pins the CLI contract the diff page depends on: chunk shape, relabeled headers, and the fact that the
///     temp tree does not survive the call - including when the call is cancelled.
/// </summary>
[Property("Category", "RequiresGit")]
[NotInParallel]
public sealed class GitTextDifferTests
{
    private static readonly GitTextDiffer Differ = new();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (!await GitTestAvailability.IsAvailableAsync())
            Skip.Test("git binary is required for these tests");
    }

    [Test]
    public async Task DiffAsync_ChangedFile_RendersUnifiedDiffWithCallerPath()
    {
        var result = await DiffAsync(
            new TextDiffEntry("PKGBUILD", "line1\nline2\nline3\n", "line1\nline2 changed\nline3\n"),
            TestContext.Current!.Execution.CancellationToken);

        var chunk = result["PKGBUILD"];
        using (Assert.Multiple())
        {
            await Assert.That(chunk).Contains("--- a/PKGBUILD");
            await Assert.That(chunk).Contains("+++ b/PKGBUILD");
            await Assert.That(chunk).Contains("@@");
            await Assert.That(chunk).Contains("-line2");
            await Assert.That(chunk).Contains("+line2 changed");
            // The label is ours, so no temp name leaks into the rendered diff.
            await Assert.That(chunk).DoesNotContain("%");
        }
    }

    [Test]
    public async Task DiffAsync_AddedAndRemovedFiles_GetsDevNullOnMissingSide()
    {
        var result = await Differ.DiffAsync(
            [
                new TextDiffEntry("sub/added.txt", null, "brand new\n"),
                new TextDiffEntry("gone.txt", "gone\n", null)
            ],
            TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Count).IsEqualTo(2);
        using (Assert.Multiple())
        {
            // The existence side comes from git's mode line, not from guessing which header to rewrite first.
            await Assert.That(result["sub/added.txt"]).Contains("new file mode");
            await Assert.That(result["sub/added.txt"]).Contains("--- /dev/null");
            await Assert.That(result["sub/added.txt"]).Contains("+++ b/sub/added.txt");

            await Assert.That(result["gone.txt"]).Contains("deleted file mode");
            await Assert.That(result["gone.txt"]).Contains("--- a/gone.txt");
            await Assert.That(result["gone.txt"]).Contains("+++ /dev/null");
        }
    }

    [Test]
    public async Task DiffAsync_EmptyOneSidedFiles_NeverProducesBogusHunk()
    {
        var result = await Differ.DiffAsync(
            [
                new TextDiffEntry("sub/empty.txt", null, ""),
                new TextDiffEntry("sub/empty-gone.txt", "", null)
            ],
            TestContext.Current!.Execution.CancellationToken);

        // Whether git reports an empty one-sided file at all is its business - the contract is that a chunk, if
        // there is one, carries the real path and never a fabricated hunk. The page renders a summary line for
        // the no-chunk case, which is why this asserts a shape rather than a count.
        foreach (var (path, chunk) in result)
        {
            await Assert.That(chunk).Contains($"diff --git a/{path} b/{path}");
            await Assert.That(chunk).DoesNotContain("@@");
        }
    }

    [Test]
    public async Task DiffAsync_SpaceBearingAndNestedPaths_KeepRealPathLabels()
    {
        var result = await DiffAsync(
            new TextDiffEntry("dir with spaces/file name.txt", "old\n", "new\n"),
            TestContext.Current!.Execution.CancellationToken);

        // The temp name is a hash, so it carries no spaces; the returned key is still the real path.
        var chunk = result["dir with spaces/file name.txt"];
        using (Assert.Multiple())
        {
            await Assert.That(chunk).Contains("--- a/dir with spaces/file name.txt");
            await Assert.That(chunk).Contains("+++ b/dir with spaces/file name.txt");
        }
    }

    [Test]
    public async Task DiffAsync_SideLikePathSegments_DoNotConfuseLabel()
    {
        var result = await DiffAsync(
            new TextDiffEntry("a/weird.txt", "old\n", "new\n"), TestContext.Current!.Execution.CancellationToken);

        var chunk = result["a/weird.txt"];
        await Assert.That(chunk).StartsWith("diff --git a/a/weird.txt b/a/weird.txt");
    }

    [Test]
    public async Task DiffAsync_IdenticalPair_ProducesNoChunk()
    {
        var result = await DiffAsync(
            new TextDiffEntry("PKGBUILD", "same\n", "same\n"), TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task DiffAsync_HeaderLikeRemovedLine_StaysBodyText()
    {
        var result = await DiffAsync(
            new TextDiffEntry("PKGBUILD", "keep\n-- not a header\n", "keep\n"),
            TestContext.Current!.Execution.CancellationToken);

        var chunk = result["PKGBUILD"];
        using (Assert.Multiple())
        {
            // A removed line reading "-- not a header" is body text starting with "--- ", so only the one
            // real header may be rewritten.
            await Assert.That(chunk).Contains("--- not a header");
            await Assert.That(chunk.Split('\n').Count(line => string.Equals(line, "--- a/PKGBUILD", StringComparison.Ordinal))).IsEqualTo(1);
        }
    }

    [Test]
    public async Task DiffAsync_MovedFile_ReportedAsRemovalPlusAddition()
    {
        var result = await Differ.DiffAsync(
            [
                new TextDiffEntry("old/name.txt", "same content\n", null),
                new TextDiffEntry("new/name.txt", null, "same content\n")
            ],
            TestContext.Current!.Execution.CancellationToken);

        // --no-renames: identical content on both sides would otherwise fold into a single rename chunk this
        // page cannot label per file, so a move is reported as the removal plus the addition it is.
        await Assert.That(result.Count).IsEqualTo(2);
        using (Assert.Multiple())
        {
            await Assert.That(result["old/name.txt"]).Contains("deleted file mode");
            await Assert.That(result["new/name.txt"]).Contains("new file mode");
        }
    }

    [Test]
    public async Task DiffAsync_TraversalAndRootedPaths_DoNotEscapeTempTree()
    {
        // Stored paths come from upstream tarballs, so neither a ".." segment nor a rooted path may decide
        // where the temp file lands: the temp name is a hash, and the real path only ever labels the output.
        var escaped = Path.Combine(Path.GetTempPath(), "atoll-differ-escape.txt");
        var rooted = Path.Combine(Path.GetTempPath(), "atoll-differ-rooted.txt");
        File.Delete(escaped);
        File.Delete(rooted);

        var result = await Differ.DiffAsync(
            [
                new TextDiffEntry("../../atoll-differ-escape.txt", "old\n", "new\n"),
                new TextDiffEntry(rooted, "old\n", "new\n")
            ],
            TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result.Count).IsEqualTo(2);
        using (Assert.Multiple())
        {
            await Assert.That(File.Exists(escaped)).IsFalse();
            await Assert.That(File.Exists(rooted)).IsFalse();
            await Assert.That(result["../../atoll-differ-escape.txt"]).Contains("--- a/../../atoll-differ-escape.txt");
        }
    }

    [Test]
    public async Task DiffAsync_EmptyEntryList_ReturnsEmpty()
    {
        var result = await Differ.DiffAsync([], TestContext.Current!.Execution.CancellationToken);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task DiffAsync_MissingTrailingNewline_IsReportedAndLabeled()
    {
        var result = await DiffAsync(
            new TextDiffEntry("no-newline.txt", "old", "new"), TestContext.Current!.Execution.CancellationToken);

        var chunk = result["no-newline.txt"];
        using (Assert.Multiple())
        {
            await Assert.That(chunk).Contains("\\ No newline at end of file");
            await Assert.That(chunk).Contains("--- a/no-newline.txt");
        }
    }

    [Test]
    public async Task DiffAsync_SuccessfulDiff_RemovesTempTree()
    {
        var before = TempEntryCount();
        await DiffAsync(new TextDiffEntry("PKGBUILD", "old\n", "new\n"), TestContext.Current!.Execution.CancellationToken);

        await Assert.That(TempEntryCount()).IsEqualTo(before);
    }

    [Test]
    public async Task DiffAsync_Cancelled_ThrowsAndRemovesTempTree()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var before = TempEntryCount();

        // The write loop observes the token and throws, so the finally has to clean up a half-written tree.
        await Assert.That(() =>
            Differ.DiffAsync([new TextDiffEntry("PKGBUILD", "old\n", "new\n")], cts.Token)).Throws<OperationCanceledException>();

        await Assert.That(TempEntryCount()).IsEqualTo(before);
    }

    private static int TempEntryCount() => Directory
        .EnumerateDirectories(Path.GetTempPath())
        .Count(dir =>
        {
            // Only a GitTextDiffer root has an a/ and a b/ side, so unrelated temp dirs cannot be
            // mistaken for a leak.
            try
            {
                return Directory.Exists(Path.Combine(dir, "a")) && Directory.Exists(Path.Combine(dir, "b"));
            }
            catch
            {
                return false;
            }
        });

    private static Task<IReadOnlyDictionary<string, string>> DiffAsync(
        TextDiffEntry entry,
        CancellationToken ct) => Differ.DiffAsync([entry], ct);
}
