using System.IO;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Packages.Git;

/// <summary>
///     Pins the exact Git objects Atoll synthesizes for a fixed revision history. Refactorings of
///     the materialization pipeline must keep these byte-for-byte stable: served SHAs are the
///     mirror's public namespace and cannot silently change. Inputs are fully deterministic
///     (fixed dates, authors, messages, and file content), so every SHA below is reproducible.
/// </summary>
[Property("Category", "RequiresGit")]
public sealed class GitCommitFixtureTests
{
    private const string Commit1 = "0107149ed7eec5896f1d8e7f35ed86d88f31afe0";
    private const string Commit2 = "e515ecb3c26595938848ce18f710742c0a288395";

    // Exercises trimming and removal of characters Git forbids in author identities.
    private const string WeirdAuthor = "weird <au>thor\nx";
    private static readonly DateTimeOffset T1 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = new(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

    private static IReadOnlyDictionary<string, string> Rev1Files =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=fixture\npkgver=1.0\n",
            ["README.md"] = "# fixture\n",
            ["install.sh"] = "make install\n",
            ["notes.txt"] = "#!/usr/bin/env cat\njust text\n"
        };

    private static IReadOnlyDictionary<string, string> Rev2Files =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=fixture\npkgver=2.0\n",
            ["README.md"] = "# fixture v2\n",
            ["install.sh"] = "make install\n",
            ["notes.txt"] = "#!/usr/bin/env cat\njust text\n"
        };

    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (!await GitTestAvailability.IsAvailableAsync())
            Skip.Test("git binary is required for these tests");
    }

    [Test]
    public async Task EnsureRepositoryAsync_FixedRevisionHistory_ProducesPinnedGitObjects()
    {
        var reposRoot = Path.Combine(Path.GetTempPath(), $"atoll-fixture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(reposRoot);
        try
        {
            var repo = new InMemoryPackageRepository();
            var security = new InMemoryPackageSecurityRepository();
            var options = Options.Create(new AtollOptions
            {
                Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 },
                Git = new GitOptions { RepositoriesPath = reposRoot }
            });
            var cache = new GitRepositoryCache(repo, security, options, NullLogger<GitRepositoryCache>.Instance);

            await InsertVerifiedHistoryAsync(repo, security);
            await cache.EnsureRepositoryAsync("fixture", TestContext.Current!.Execution.CancellationToken);

            var gitDir = cache.GetRepositoryPath("fixture")!;
            var ct = CancellationToken.None;
            var mainRef = (await GitClient.ExecuteAsync(gitDir, ["rev-parse", "refs/heads/main"], null, null, ct)).Trim();
            var commits = (await GitClient.ExecuteAsync(gitDir, ["rev-list", "main"], null, null, ct))
                .Trim().Split('\n');
            var logLines = (await GitClient.ExecuteAsync(
                    gitDir, ["log", "--format=%H|%an|%ae|%at|%cn|%ce|%ct|%s", "main"], null, null, ct))
                .Trim().Split('\n');
            var treeLines = (await GitClient.ExecuteAsync(gitDir, ["ls-tree", "main"], null, null, ct))
                .Trim().Split('\n');

            using (Assert.Multiple())
            {
                await Assert.That(commits.Length).IsEqualTo(2);
                await Assert.That(mainRef).IsEqualTo(Commit2);

                // Newest first: the head revision's commit, then its parent.
                await Assert.That(commits[0]).IsEqualTo(Commit2);
                await Assert.That(commits[1]).IsEqualTo(Commit1);

                // Author identities retain their revision author after removing characters that
                // are invalid in a Git ident. The same sanitized value forms the local email.
                await Assert.That(logLines[0]).IsEqualTo(Commit2 + "|aur|aur@atoll.local"
                                      + "|1767355200|atoll|atoll@local|1767355200|refresh from AUR");
                await Assert.That(logLines[1]).IsEqualTo(Commit1 + "|weird authorx|weird authorx@atoll.local"
                                      + "|1767268800|atoll|atoll@local|1767268800|seed from AUR");

                // install.sh is executable by extension; notes.txt by its #! content; the rest 100644.
                await Assert.That(treeLines[0]).IsEqualTo("100644 blob 9bb14277bc9d9e1c6bed4fe509eecace187af584\tPKGBUILD");
                await Assert.That(treeLines[1]).IsEqualTo("100644 blob 3c7fb5362a50d005e270ecb67a36a05809ba19f2\tREADME.md");
                await Assert.That(treeLines[2]).IsEqualTo("100755 blob e6fe4f7638418d346bbad69e6226fc026b4ef592\tinstall.sh");
                await Assert.That(treeLines[3]).IsEqualTo("100755 blob 0a7e17b41502f961195e1a29eee9150baaf209d2\tnotes.txt");
            }
        }
        finally
        {
            TryCleanup(reposRoot);
        }
    }

    private static async Task InsertVerifiedHistoryAsync(
        InMemoryPackageRepository repo,
        InMemoryPackageSecurityRepository security)
    {
        await repo.InsertSeedAsync(
            new PackageDocument
            {
                Id = "fixture",
                PackageName = "fixture",
                CreatedAt = T1,
                UpdatedAt = T1,
                HeadRevisionId = "rev-1",
                Revisions =
                [
                    new PackageRevisionDocument
                    {
                        RevisionId = "rev-1",
                        CreatedAt = T1,
                        Author = WeirdAuthor,
                        Message = "seed from AUR"
                    }
                ]
            },
            Content("rev-1", T1, WeirdAuthor, "seed from AUR", Rev1Files), TestContext.Current!.Execution.CancellationToken);

        await repo.AppendRevisionAsync(
            "fixture",
            Content("rev-2", T2, "aur", "refresh from AUR", Rev2Files),
            10, TestContext.Current!.Execution.CancellationToken);

        await security.ScanRevisionAsync("fixture", "rev-1", SecurityStatus.Verified);
        await security.ScanRevisionAsync("fixture", "rev-2", SecurityStatus.Verified);
    }

    private static PackageRevisionContentDocument Content(
        string revisionId,
        DateTimeOffset createdAt,
        string author,
        string message,
        IReadOnlyDictionary<string, string> files)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId("fixture", revisionId),
            PackageName = "fixture",
            RevisionId = revisionId,
            CreatedAt = createdAt,
            Author = author,
            Message = message,
            Files = files.ToDictionary(
                kv => kv.Key,
                kv => PackageFileFactory.FromText(kv.Value, hash: "unused", size: 0), StringComparer.Ordinal)
        };
    }

    private static void TryCleanup(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
            // ignore
        }
    }
}
