using System.IO;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Git;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Persistence;
using Atoll.Api.Tests.Fakes;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Packages;

public class PackageServiceTests
{
    private static readonly IReadOnlyDictionary<string, byte[]> SampleFiles =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = shelly\n"
        }.AsByteFiles();

    private static PackageService CreateService(
        InMemoryPackageRepository repo,
        IPackageSecurityRepository? securityRepository = null,
        PackageIndexStore? indexStore = null,
        HybridCache? cache = null,
        int rankTtlSeconds = 30)
    {
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 },
            Caching = new CachingOptions { RankTtlSeconds = rankTtlSeconds }
        });
        return new PackageService(repo, options, securityRepository ?? new InMemoryPackageSecurityRepository(), new PkgBuildSecurityScanner(), new GitRepositoryCache(repo, securityRepository ?? new InMemoryPackageSecurityRepository(), options, NullLogger<GitRepositoryCache>.Instance), cache ?? TestHybridCache.New(), indexStore ?? new PackageIndexStore());
    }

    private static async Task<SearchIndexData> LoadIndexAsync(string packagesJson)
    {
        var path = Path.Combine(Path.GetTempPath(), $"atoll-sort-test-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, packagesJson, TestContext.Current!.Execution.CancellationToken);
        try
        {
            return await PackageIndexBuilder.LoadAsync(path, CancellationToken.None);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<PackageIndexStore> CreateIndexStoreAsync(string packagesJson)
    {
        var store = new PackageIndexStore();
        store.Replace(await LoadIndexAsync(packagesJson));
        return store;
    }

    private static AurPackageMetadata Meta(string name, int numVotes, double popularity)
    {
        return new AurPackageMetadata(0, name, 0, name, "1.0", "d", null, numVotes, popularity, null, null, null, 0, 0, "",
            [], [], [], [], [], [], [], []);
    }

    [Test]
    public async Task GetAsync_AfterSeed_ReturnsFiles()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);
        var files = await service.GetAsync("shelly");

        using (Assert.Multiple())
        {
            await Assert.That(files.Files.Keys).IsEquivalentTo(SampleFiles.Keys);
            await Assert.That(files.Files["PKGBUILD"]).IsEqualTo("pkgname=shelly\npkgver=1.0\n");
            await Assert.That(files.Files[".SRCINFO"]).IsEqualTo("pkgname = shelly\n");
            await Assert.That(files.BinaryFiles).IsNull();
        }
    }

    [Test]
    public async Task GetAsync_BinaryFile_MovesToBinaryFiles()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly\n"u8.ToArray(),
            ["icon64.png"] = png
        };

        await service.SeedFilesAsync("shelly", files);
        var result = await service.GetAsync("shelly");

        using (Assert.Multiple())
        {
            await Assert.That(result.Files["PKGBUILD"]).IsEqualTo("pkgname=shelly\n");
            await Assert.That(result.Files.ContainsKey("icon64.png")).IsFalse();
            await Assert.That(result.BinaryFiles!["icon64.png"]).IsEquivalentTo(png, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task GetAsync_ValidUtf8WithNul_StaysInTextFiles()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["blob.txt"] = "abc\0def"u8.ToArray()
        };

        await service.SeedFilesAsync("shelly", files);
        var result = await service.GetAsync("shelly");

        using (Assert.Multiple())
        {
            await Assert.That(result.Files["blob.txt"]).IsEqualTo("abc\0def");
            await Assert.That(result.BinaryFiles).IsNull();
        }
    }

    [Test]
    public async Task GetHistoryAsync_AfterSeed_ReturnsOneRevision()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);
        var history = await service.GetHistoryAsync("shelly");

        var revision = await Assert.That(history).HasSingleItem();
        using (Assert.Multiple())
        {
            await Assert.That(revision.Sha.Length).IsEqualTo(64);
            await Assert.That(revision.Author).IsEqualTo("aur");
            await Assert.That(revision.Message).IsEqualTo("seed from AUR");
        }
    }

    [Test]
    public async Task GetAsync_SeededRevisionSha_ReturnsFiles()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);
        var history = await service.GetHistoryAsync("shelly");
        var sha = history[0].Sha;

        var byRevision = await service.GetAsync("shelly", sha);

        using (Assert.Multiple())
        {
            await Assert.That(byRevision.Files.Keys).IsEquivalentTo(SampleFiles.Keys);
            await Assert.That(byRevision.Files["PKGBUILD"]).IsEqualTo("pkgname=shelly\npkgver=1.0\n");
        }
    }

    [Test]
    public async Task SeedFilesAsync_ExistingPackage_ThrowsPackageConflict()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);

        var ex = (await Assert.ThrowsExactlyAsync<PackageConflictException>(async () => await service.SeedFilesAsync("shelly", SampleFiles)))!;

        await Assert.That(ex.PackageName).IsEqualTo("shelly");
    }

    [Test]
    public async Task SeedFilesAsync_OversizedFile_Throws()
    {
        var repo = new InMemoryPackageRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 1_024, MaxRevisions = 10 }
        });
        var service = new PackageService(repo, options, new InMemoryPackageSecurityRepository(), new PkgBuildSecurityScanner(), new GitRepositoryCache(repo, new InMemoryPackageSecurityRepository(), options, NullLogger<GitRepositoryCache>.Instance), TestHybridCache.New(), new PackageIndexStore());

        var big = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["big.bin"] = new('x', 2_048)
        }.AsByteFiles();

        var ex = (await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await service.SeedFilesAsync("big-pkg", big)))!;

        await Assert.That(ex.Message).Contains("big.bin");
        await Assert.That(await repo.ExistsAsync("big-pkg", TestContext.Current!.Execution.CancellationToken)).IsFalse();
    }

    [Test]
    public async Task SeedFilesAsync_DocumentOverMongoLimit_ThrowsTypedExceptionBeforeInsert()
    {
        var repo = new InMemoryPackageRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 10_485_760, MaxRevisions = 10 }
        });
        var service = new PackageService(repo, options, new InMemoryPackageSecurityRepository(), new PkgBuildSecurityScanner(), new GitRepositoryCache(repo, new InMemoryPackageSecurityRepository(), options, NullLogger<GitRepositoryCache>.Instance), TestHybridCache.New(), new PackageIndexStore());
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["large-1.txt"] = new('x', 9_000_000),
            ["large-2.txt"] = new('x', 9_000_000)
        }.AsByteFiles();

        var ex = (await Assert.ThrowsExactlyAsync<PackageDocumentTooLargeException>(async () => await service.SeedFilesAsync("too-large", files)))!;
        var packageExists = await repo.ExistsAsync("too-large", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(ex.PackageName).IsEqualTo("too-large");
            await Assert.That(ex.SerializedSizeBytes > ex.MaxDocumentSizeBytes).IsTrue();
            await Assert.That(packageExists).IsFalse();
        }
    }

    [Test]
    public async Task AppendRevisionFromUpstreamAsync_OversizedSnapshot_ThrowsBeforeWrite()
    {
        var repo = new InMemoryPackageRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 10_485_760, MaxRevisions = 10 }
        });
        var service = new PackageService(repo, options, new InMemoryPackageSecurityRepository(), new PkgBuildSecurityScanner(), new GitRepositoryCache(repo, new InMemoryPackageSecurityRepository(), options, NullLogger<GitRepositoryCache>.Instance), TestHybridCache.New(), new PackageIndexStore());
        await service.SeedFilesAsync("pkg", SampleFiles);
        var history = await service.GetHistoryAsync("pkg");
        var originalHead = history[0].Sha;
        var oversizedFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["large-1.txt"] = new('x', 9_000_000),
            ["large-2.txt"] = new('x', 9_000_000)
        }.AsByteFiles();

        await Assert.ThrowsExactlyAsync<PackageDocumentTooLargeException>(async () =>
            await service.AppendRevisionFromUpstreamAsync("pkg", oversizedFiles, TestContext.Current!.Execution.CancellationToken));
        var afterHistory = await service.GetHistoryAsync("pkg");
        var packageExists = await repo.ExistsAsync("pkg", TestContext.Current!.Execution.CancellationToken);

        var revision = await Assert.That(afterHistory).HasSingleItem();
        using (Assert.Multiple())
        {
            await Assert.That(revision.Sha).IsEqualTo(originalHead);
            await Assert.That(packageExists).IsTrue();
        }
    }

    [Test]
    public async Task GetAsync_AfterDelete_ThrowsNotFound()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);
        await service.DeleteAsync("shelly", TestContext.Current!.Execution.CancellationToken);

        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await service.GetAsync("shelly"));
    }

    [Test]
    public async Task GetAsync_UnknownPackage_ThrowsNotFound()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await service.GetAsync("missing"));
    }

    [Test]
    public async Task GetAsync_UnknownRevision_ThrowsNotFound()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);

        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await service.GetAsync("shelly", "deadbeef"));
    }

    [Test]
    public async Task ListAsync_SeededPackages_ReturnsNames()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);
        await service.SeedFilesAsync("other", SampleFiles);

        var names = await service.ListAsync();

        await Assert.That(names).IsEquivalentTo(new[] { "shelly", "other" });
    }

    [Test]
    public async Task GetIndexPageAsync_VotesAscending_SortsAcrossPages()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              { "Name": "v-a", "NumVotes": 5 },
              { "Name": "v-b", "NumVotes": 50 },
              { "Name": "v-c", "NumVotes": 50 }
            ]
            """));

        foreach (var name in new[] { "v-a", "v-b", "v-c", "v-missing" })
            await service.SeedFilesAsync(name, SampleFiles);

        var firstPage = await service.GetIndexPageAsync(1, 2, PackageIndexSortBy.Votes, ct: TestContext.Current!.Execution.CancellationToken);
        var secondPage = await service.GetIndexPageAsync(2, 2, PackageIndexSortBy.Votes, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            // Ascending is the uniform default; packages absent from the catalog rank as zero votes.
            await Assert.That(firstPage.Items.Select(item => item.Name)).IsEquivalentTo(["v-missing", "v-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Items.Select(item => item.Name)).IsEquivalentTo(["v-b", "v-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.TotalItems).IsEqualTo(4);
            await Assert.That(secondPage.TotalPages).IsEqualTo(2);
        }
    }

    [Test]
    public async Task GetIndexPageAsync_VotesDescending_SortsWithNameTieBreak()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              { "Name": "v-a", "NumVotes": 5 },
              { "Name": "v-b", "NumVotes": 50 },
              { "Name": "v-c", "NumVotes": 50 }
            ]
            """));

        foreach (var name in new[] { "v-a", "v-b", "v-c", "v-missing" })
            await service.SeedFilesAsync(name, SampleFiles);

        var firstPage = await service.GetIndexPageAsync(1, 2, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);
        var secondPage = await service.GetIndexPageAsync(2, 2, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            // Equal votes tie-break on name; packages absent from the catalog rank as zero votes.
            await Assert.That(firstPage.Items.Select(item => item.Name)).IsEquivalentTo(["v-b", "v-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Items.Select(item => item.Name)).IsEquivalentTo(["v-a", "v-missing"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Items[1].NumVotes).IsNull();
        }
    }

    [Test]
    public async Task GetIndexPageAsync_PopularityDescending_SortsAcrossPages()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              { "Name": "p-a", "Popularity": 2.5 },
              { "Name": "p-b", "Popularity": 10.5 },
              { "Name": "p-c", "Popularity": 2.5 }
            ]
            """));

        foreach (var name in new[] { "p-a", "p-b", "p-c" })
            await service.SeedFilesAsync(name, SampleFiles);

        var firstPage = await service.GetIndexPageAsync(1, 2, PackageIndexSortBy.Popularity, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);
        var secondPage = await service.GetIndexPageAsync(2, 2, PackageIndexSortBy.Popularity, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(firstPage.Items.Select(item => item.Name)).IsEquivalentTo(["p-b", "p-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(firstPage.Items[0].Popularity).IsEqualTo(10.5);
            await Assert.That(secondPage.Items.Select(item => item.Name)).IsEquivalentTo(["p-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task GetIndexPageAsync_VersionDescending_ComparesOrdinallyWithNullsLast()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              { "Name": "ver-a", "Version": "2.0.0-1" },
              { "Name": "ver-b", "Version": "10.0.0-1" },
              { "Name": "ver-c", "Version": "2.0.0-1" }
            ]
            """));

        foreach (var name in new[] { "ver-a", "ver-b", "ver-c", "ver-missing" })
            await service.SeedFilesAsync(name, SampleFiles);

        var firstPage = await service.GetIndexPageAsync(1, 2, PackageIndexSortBy.Version, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);
        var secondPage = await service.GetIndexPageAsync(2, 2, PackageIndexSortBy.Version, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            // Version strings compare ordinally, so "2.0.0-1" outranks "10.0.0-1"; a package
            // absent from the catalog has no version and sorts last.
            await Assert.That(firstPage.Items.Select(item => item.Name)).IsEquivalentTo(["ver-a", "ver-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Items.Select(item => item.Name)).IsEquivalentTo(["ver-b", "ver-missing"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Items[1].Version).IsNull();
        }
    }

    [Test]
    public async Task GetIndexPageAsync_NameDescending_SortsAcrossPages()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        foreach (var name in new[] { "n-a", "n-b", "n-c" })
            await service.SeedFilesAsync(name, SampleFiles);

        var firstPage = await service.GetIndexPageAsync(1, 2, PackageIndexSortBy.Name, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);
        var secondPage = await service.GetIndexPageAsync(2, 2, PackageIndexSortBy.Name, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(firstPage.Items.Select(item => item.Name)).IsEquivalentTo(["n-c", "n-b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(secondPage.Items.Select(item => item.Name)).IsEquivalentTo(["n-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task GetIndexPageAsync_VersionAscending_SortsCatalogAbsentFirst()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              { "Name": "ver-a", "Version": "2.0.0-1" },
              { "Name": "ver-b", "Version": "10.0.0-1" },
              { "Name": "ver-c", "Version": "2.0.0-1" }
            ]
            """));

        foreach (var name in new[] { "ver-a", "ver-b", "ver-c", "ver-missing" })
            await service.SeedFilesAsync(name, SampleFiles);

        var page = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Version, ct: TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            // Absent from the catalog ranks as a null version, which sorts first ascending.
            await Assert.That(page.Items.Select(item => item.Name)).IsEquivalentTo(["ver-missing", "ver-b", "ver-a", "ver-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(page.Items[0].Version).IsNull();
        }
    }

    [Test]
    public async Task GetIndexPageAsync_CatalogRows_JoinsDetailFieldsAndLeavesAbsentNull()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              {
                "Name": "j-shelly",
                "PackageBase": "shelly",
                "License": ["MIT"],
                "Depends": ["pacman>=6"],
                "Provides": ["shelly"],
                "FirstSubmitted": 1700000000,
                "LastModified": 1720000000
              }
            ]
            """));

        await service.SeedFilesAsync("j-shelly", SampleFiles);
        await service.SeedFilesAsync("j-absent", SampleFiles);

        var page = await service.GetIndexPageAsync(1, 10, ct: TestContext.Current!.Execution.CancellationToken);
        var joined = page.Items.Single(item => string.Equals(item.Name, "j-shelly", StringComparison.Ordinal));
        var absent = page.Items.Single(item => string.Equals(item.Name, "j-absent", StringComparison.Ordinal));

        using (Assert.Multiple())
        {
            await Assert.That(joined.PackageBase).IsEqualTo("shelly");
            await Assert.That(joined.FirstSubmitted).IsEqualTo(1700000000);
            await Assert.That(joined.LastModified).IsEqualTo(1720000000);
            await Assert.That(joined.License).IsEquivalentTo(new[] { "MIT" });
            await Assert.That(joined.Depends).IsEquivalentTo(new[] { "pacman>=6" });
            await Assert.That(joined.Provides).IsEquivalentTo(new[] { "shelly" });

            // The dump omits these keys for a package it does carry, so the row reports a known
            // absence as an empty array rather than the missing-from-dump null.
            await Assert.That(joined.MakeDepends).IsEquivalentTo(Array.Empty<string>());
            await Assert.That(joined.OptDepends).IsEquivalentTo(Array.Empty<string>());

            await Assert.That(absent.PackageBase).IsNull();
            await Assert.That(absent.FirstSubmitted).IsNull();
            await Assert.That(absent.LastModified).IsNull();
            await Assert.That(absent.License).IsNull();
            await Assert.That(absent.Depends).IsNull();
            await Assert.That(absent.MakeDepends).IsNull();
            await Assert.That(absent.OptDepends).IsNull();
            await Assert.That(absent.Provides).IsNull();
        }
    }

    [Test]
    public async Task GetIndexPageAsync_CachedRankings_MatchDirectSortsOfSameCorpus()
    {
        // One cached corpus, three sort keys covering both key components: each page must equal a
        // plain LINQ sort of the same names and keys, so a mis-keyed or wrongly unwrapped entry
        // cannot pass.
        var corpus = new (string Name, int NumVotes, double Popularity)[]
        {
            ("o-a", 7, 0.5),
            ("o-b", 3, 0.1),
            ("o-c", 7, 9.9),
            ("o-d", 0, 0.2)
        };

        var store = new PackageIndexStore();
        store.Replace(PackageIndexBuilder.BuildFromPackages(
            [.. corpus.Select(entry => Meta(entry.Name, entry.NumVotes, entry.Popularity))]));

        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: store);
        foreach (var (name, _, _) in corpus)
            await service.SeedFilesAsync(name, SampleFiles);

        var ct = TestContext.Current!.Execution.CancellationToken;
        var votesDesc = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);
        var votesAsc = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Asc, ct);
        var popularity = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Popularity, PackageIndexSortOrder.Desc, ct);

        using (Assert.Multiple())
        {
            await Assert.That(votesDesc.Items.Select(item => item.Name)).IsEquivalentTo(corpus.OrderByDescending(entry => entry.NumVotes).ThenBy(entry => entry.Name, StringComparer.Ordinal).Select(entry => entry.Name), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(votesAsc.Items.Select(item => item.Name)).IsEquivalentTo(corpus.OrderBy(entry => entry.NumVotes).ThenBy(entry => entry.Name, StringComparer.Ordinal).Select(entry => entry.Name), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(popularity.Items.Select(item => item.Name)).IsEquivalentTo(corpus.OrderByDescending(entry => entry.Popularity).ThenBy(entry => entry.Name, StringComparer.Ordinal).Select(entry => entry.Name), CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task GetIndexPageAsync_IndexSwapWithoutWrite_ServesPreviousRanking()
    {
        // An index swap alone does not drop the cached ranking; the worker's swap warm is what
        // rebuilds it (see the prewarm Theory below). A seeded-set write removes the catalog tag,
        // the healing path this test takes.
        var repo = new InMemoryPackageRepository();
        var store = await CreateIndexStoreAsync(
            """
            [
              { "Name": "s-a", "NumVotes": 1 },
              { "Name": "s-b", "NumVotes": 9 }
            ]
            """);
        var service = CreateService(repo, indexStore: store);

        foreach (var name in new[] { "s-a", "s-b" })
            await service.SeedFilesAsync(name, SampleFiles);

        var before = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        store.Replace(await LoadIndexAsync(
            """
            [
              { "Name": "s-a", "NumVotes": 9 },
              { "Name": "s-b", "NumVotes": 1 }
            ]
            """));

        var stale = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        await service.SeedFilesAsync("s-c", SampleFiles);
        var healed = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(before.Items.Select(item => item.Name)).IsEquivalentTo(["s-b", "s-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(stale.Items.Select(item => item.Name)).IsEquivalentTo(["s-b", "s-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(healed.Items.Select(item => item.Name)).IsEquivalentTo(["s-a", "s-b", "s-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    private const string FirstGeneration =
        """
        [
          { "Name": "x-a", "NumVotes": 1, "Popularity": 1.0, "Version": "1.0" },
          { "Name": "x-b", "NumVotes": 2, "Popularity": 2.0, "Version": "2.0" },
          { "Name": "x-c", "NumVotes": 3, "Popularity": 3.0, "Version": "3.0" }
        ]
        """;

    private const string SecondGeneration =
        """
        [
          { "Name": "x-a", "NumVotes": 3, "Popularity": 3.0, "Version": "3.0" },
          { "Name": "x-b", "NumVotes": 2, "Popularity": 2.0, "Version": "2.0" },
          { "Name": "x-c", "NumVotes": 1, "Popularity": 1.0, "Version": "1.0" }
        ]
        """;

    [Test]
    [Arguments(PackageIndexSortBy.Votes, PackageIndexSortOrder.Asc)]
    [Arguments(PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc)]
    [Arguments(PackageIndexSortBy.Popularity, PackageIndexSortOrder.Asc)]
    [Arguments(PackageIndexSortBy.Popularity, PackageIndexSortOrder.Desc)]
    [Arguments(PackageIndexSortBy.Version, PackageIndexSortOrder.Asc)]
    [Arguments(PackageIndexSortBy.Version, PackageIndexSortOrder.Desc)]
    public async Task PrewarmAsync_AfterIndexSwap_RebuildsEveryKeyedRanking(
        PackageIndexSortBy sortBy, PackageIndexSortOrder order)
    {
        // Each request before the swap builds the pair's cached array from the first generation; the
        // swap plus Prewarm must replace it, or the same request would still serve the old ordering.
        // The name sorts are absent because a swap cannot change the Mongo-backed names, so their
        // rebuild has no observable effect.
        var repo = new InMemoryPackageRepository();
        var store = await CreateIndexStoreAsync(FirstGeneration);
        var service = CreateService(repo, indexStore: store);

        foreach (var name in new[] { "x-a", "x-b", "x-c" })
            await service.SeedFilesAsync(name, SampleFiles);

        var ct = TestContext.Current!.Execution.CancellationToken;
        var before = await service.GetIndexPageAsync(1, 10, sortBy, order, ct);

        store.Replace(await LoadIndexAsync(SecondGeneration));
        await service.PrewarmAsync(ct);
        var after = await service.GetIndexPageAsync(1, 10, sortBy, order, ct);

        var ascending = order is PackageIndexSortOrder.Asc;
        var expectedBefore = ascending ? new[] { "x-a", "x-b", "x-c" } : new[] { "x-c", "x-b", "x-a" };
        var expectedAfter = ascending ? new[] { "x-c", "x-b", "x-a" } : new[] { "x-a", "x-b", "x-c" };
        using (Assert.Multiple())
        {
            await Assert.That(before.Items.Select(item => item.Name)).IsEquivalentTo(expectedBefore, CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(after.Items.Select(item => item.Name)).IsEquivalentTo(expectedAfter, CollectionOrdering.Matching).Using(StringComparer.Ordinal);

            // The swap warm re-ranks; the seeded names come from Mongo and are not rescanned.
            await Assert.That(repo.ListCalls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task SeedFilesAsync_AfterSwapWarm_EvictsRankedViews()
    {
        // The warm stores the sorted arrays with SetAsync; the catalog tag must cover those stores
        // exactly as it covers factory-built ones, or a seed would leave them stale for a TTL.
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);
        await service.SeedFilesAsync("g-a", SampleFiles);

        var ct = TestContext.Current!.Execution.CancellationToken;
        await service.PrewarmAsync(ct);
        var warmed = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);

        await service.SeedFilesAsync("g-b", SampleFiles);
        var afterWrite = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, ct);

        using (Assert.Multiple())
        {
            await Assert.That(warmed.Items.Select(item => item.Name)).IsEquivalentTo(["g-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(afterWrite.Items.Select(item => item.Name)).IsEquivalentTo(["g-a", "g-b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task PrewarmAsync_WarmsWithinTtl_RearmsNameList()
    {
        // Every warm lands well inside the 2 s TTL, so filling alone would still let the entry expire
        // on its own clock and hand the repository scan to the next request. The re-store carries it.
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, rankTtlSeconds: 2);
        await service.SeedFilesAsync("r-a", SampleFiles);

        var ct = TestContext.Current!.Execution.CancellationToken;
        await service.PrewarmAsync(ct);
        await Task.Delay(1200, ct);
        await service.PrewarmAsync(ct);
        await Task.Delay(1200, ct);
        await service.PrewarmAsync(ct);

        await Assert.That(repo.ListCalls).IsEqualTo(1);
    }

    [Test]
    public async Task GetIndexPageAsync_SeedThenDelete_TracksMutations()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("m-a", SampleFiles);
        var initial = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        await service.SeedFilesAsync("m-b", SampleFiles);
        var afterSeed = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        await service.DeleteAsync("m-a", TestContext.Current!.Execution.CancellationToken);
        var afterDelete = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(initial.Items.Select(item => item.Name)).IsEquivalentTo(["m-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(afterSeed.Items.Select(item => item.Name)).IsEquivalentTo(["m-a", "m-b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(afterSeed.TotalItems).IsEqualTo(2);
            await Assert.That(afterDelete.Items.Select(item => item.Name)).IsEquivalentTo(["m-b"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(afterDelete.TotalItems).IsEqualTo(1);
        }
    }

    [Test]
    public async Task GetIndexPageAsync_RankingBuiltAcrossSeed_ServesStaleUntilNextWrite()
    {
        // A tag removal landing while a factory is in flight does not evict that factory's later
        // store, so a ranking built across a seed serves stale names until the next write or TTL.
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);
        await service.SeedFilesAsync("r-a", SampleFiles);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.AfterListAsync = () =>
        {
            entered.SetResult();
            return release.Task;
        };

        var inFlight = service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);
        await entered.Task;

        // Seed once the ranking read has snapshotted the names, then let that read return them.
        await service.SeedFilesAsync("r-b", SampleFiles);
        repo.AfterListAsync = null;
        release.SetResult();
        var stale = await inFlight;
        var staleNext = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        await service.SeedFilesAsync("r-c", SampleFiles);
        var healed = await service.GetIndexPageAsync(1, 10, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(stale.Items.Select(item => item.Name)).IsEquivalentTo(["r-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(staleNext.Items.Select(item => item.Name)).IsEquivalentTo(["r-a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(healed.Items.Select(item => item.Name)).IsEquivalentTo(["r-a", "r-b", "r-c"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(healed.TotalItems).IsEqualTo(3);
        }
    }

    [Test]
    public async Task GetIndexPageAsync_TiedSort_PagesDeterministically()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo, indexStore: await CreateIndexStoreAsync(
            """
            [
              { "Name": "t-a", "NumVotes": 5 },
              { "Name": "t-b", "NumVotes": 5 },
              { "Name": "t-c", "NumVotes": 5 },
              { "Name": "t-d", "NumVotes": 5 },
              { "Name": "t-e", "NumVotes": 5 },
              { "Name": "t-f", "NumVotes": 5 },
              { "Name": "t-g", "NumVotes": 5 }
            ]
            """));

        foreach (var name in new[] { "t-d", "t-a", "t-g", "t-b", "t-f", "t-c", "t-e" })
            await service.SeedFilesAsync(name, SampleFiles);

        var names = new List<string>();
        for (var page = 1; page <= 4; page++)
        {
            var response = await service.GetIndexPageAsync(page, 2, PackageIndexSortBy.Votes, PackageIndexSortOrder.Desc, TestContext.Current!.Execution.CancellationToken);
            await Assert.That(response.TotalPages).IsEqualTo(4);
            names.AddRange(response.Items.Select(item => item.Name));
        }

        // Every page is a slice of the same tied-key ranking: name ascending on the tie-break.
        await Assert.That(names).IsEquivalentTo(["t-a", "t-b", "t-c", "t-d", "t-e", "t-f", "t-g"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task SeedFilesAsync_SameContentAcrossInstances_ProducesSameRevisionSha()
    {
        var repo = new InMemoryPackageRepository();
        var service = CreateService(repo);

        await service.SeedFilesAsync("shelly", SampleFiles);
        var firstHistory = await service.GetHistoryAsync("shelly");

        var repo2 = new InMemoryPackageRepository();
        var service2 = CreateService(repo2);
        await service2.SeedFilesAsync("shelly", SampleFiles);
        var secondHistory = await service2.GetHistoryAsync("shelly");

        await Assert.That(firstHistory[0].Sha).IsEqualTo(secondHistory[0].Sha);
    }

    [Test]
    public async Task SeedFilesAsync_EstimateOverLimitButExactBsonUnder_Accepts()
    {
        // Two files totalling 16,776,000 content bytes: the conservative estimate
        // (content + 160/file + 1024) exceeds the 16 MiB BSON limit, but the exact
        // ToBson() measurement stays under it, so the exact second pass must admit it.
        const int perFile = 8_388_000;
        var estimated = 2L * perFile + 2 * (160 + "large-1.txt".Length) + 1024;
        await Assert.That(estimated > 16 * 1024 * 1024).IsTrue().Because("precondition: the conservative estimate must exceed the BSON limit");

        var repo = new InMemoryPackageRepository();
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 10_485_760, MaxRevisions = 10 }
        });
        var service = new PackageService(repo, options, new InMemoryPackageSecurityRepository(), new PkgBuildSecurityScanner(), new GitRepositoryCache(repo, new InMemoryPackageSecurityRepository(), options, NullLogger<GitRepositoryCache>.Instance), TestHybridCache.New(), new PackageIndexStore());
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["large-1.txt"] = new('x', perFile),
            ["large-2.txt"] = new('x', perFile)
        }.AsByteFiles();

        await service.SeedFilesAsync("boundary", files);

        var persisted = await service.GetAsync("boundary");
        var packageExists = await repo.ExistsAsync("boundary", TestContext.Current!.Execution.CancellationToken);
        using (Assert.Multiple())
        {
            await Assert.That(packageExists).IsTrue();
            await Assert.That(persisted.Files["large-1.txt"].Length).IsEqualTo(perFile);
        }
    }

    [Test]
    public async Task DeleteAsync_FailureAfterDerivedCleanup_LeavesPackageDeletable()
    {
        var repo = new InMemoryPackageRepository();
        var security = new InMemoryPackageSecurityRepository();
        var reposRoot = Path.Combine(Path.GetTempPath(), $"atoll-delete-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(reposRoot);
        var options = Options.Create(new AtollOptions
        {
            Mongo = new MongoOptions { MaxFileBytes = 5_242_880, MaxRevisions = 10 },
            Git = new GitOptions { RepositoriesPath = reposRoot }
        });
        var cache = new GitRepositoryCache(repo, security, options, NullLogger<GitRepositoryCache>.Instance);
        var store = new PackageIndexStore();
        var service = new PackageService(repo, options, security, new PkgBuildSecurityScanner(), cache, TestHybridCache.New(), store);
        var failingOnce = new ThrowOnceOnDeleteRepository(repo);
        var retryService = new PackageService(failingOnce, options, security, new PkgBuildSecurityScanner(), cache, TestHybridCache.New(), store);

        try
        {
            await service.SeedFilesAsync("shelly", SampleFiles);
            await Assert.That(await security.CountPendingAsync(TestContext.Current!.Execution.CancellationToken)).IsEqualTo(1);
            var repoDir = cache.GetRepositoryPath("shelly")!;
            Directory.CreateDirectory(repoDir);
            await File.WriteAllTextAsync(Path.Combine(repoDir, "HEAD"), "marker-for-cleanup", TestContext.Current!.Execution.CancellationToken);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await retryService.DeleteAsync("shelly", TestContext.Current!.Execution.CancellationToken));

            var remainingScans = await security.ListForPackageAsync("shelly", TestContext.Current!.Execution.CancellationToken);
            var packageStillExists = await repo.ExistsAsync("shelly", TestContext.Current!.Execution.CancellationToken);
            using (Assert.Multiple())
            {
                // Derived state is removed before the authoritative document, so the failed
                // delete leaves no orphaned scan records or on-disk cache...
                await Assert.That(remainingScans).IsEmpty();
                await Assert.That(Directory.Exists(repoDir)).IsFalse();
                // ...while the package document survives, keeping the delete retryable.
                await Assert.That(packageStillExists).IsTrue();
            }

            await retryService.DeleteAsync("shelly", TestContext.Current!.Execution.CancellationToken);

            await Assert.That(await repo.ExistsAsync("shelly", TestContext.Current!.Execution.CancellationToken)).IsFalse();
        }
        finally
        {
            try
            {
                if (Directory.Exists(reposRoot))
                    Directory.Delete(reposRoot, true);
            }
            catch
            {
                // ignore
            }
        }
    }

    private sealed class ThrowOnceOnDeleteRepository(IPackageRepository inner) : IPackageRepository
    {
        private bool HasThrown { get; set; }

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default)
        {
            return inner.ListAsync(ct);
        }

        public Task<long> CountAsync(CancellationToken ct = default)
        {
            return inner.CountAsync(ct);
        }

        public Task<IReadOnlyList<PackageIndexEntry>> ListIndexPageAsync(int skip, int take, CancellationToken ct = default)
        {
            return inner.ListIndexPageAsync(skip, take, ct);
        }

        public Task<IReadOnlyList<PackageIndexEntry>> ListIndexEntriesAsync(
            IReadOnlyCollection<string> names, CancellationToken ct = default)
        {
            return inner.ListIndexEntriesAsync(names, ct);
        }

        public Task<bool> ExistsAsync(string packageName, CancellationToken ct = default)
        {
            return inner.ExistsAsync(packageName, ct);
        }

        public Task<PackageDocument?> GetHeadAsync(string packageName, CancellationToken ct = default)
        {
            return inner.GetHeadAsync(packageName, ct);
        }

        public Task<string?> GetHeadRevisionIdAsync(string packageName, CancellationToken ct = default)
        {
            return inner.GetHeadRevisionIdAsync(packageName, ct);
        }

        public Task<PackageRevisionContentDocument?> GetRevisionAsync(
            string packageName, string revisionId, CancellationToken ct = default)
        {
            return inner.GetRevisionAsync(packageName, revisionId, ct);
        }

        public Task<IReadOnlyList<PackageVersion>> GetHistoryAsync(string packageName, CancellationToken ct = default)
        {
            return inner.GetHistoryAsync(packageName, ct);
        }

        public Task InsertSeedAsync(
            PackageDocument doc, PackageRevisionContentDocument revision, CancellationToken ct = default)
        {
            return inner.InsertSeedAsync(doc, revision, ct);
        }

        public Task<IReadOnlyList<string>> AppendRevisionAsync(
            string packageName, PackageRevisionContentDocument revision, int maxRevisions,
            CancellationToken ct = default)
        {
            return inner.AppendRevisionAsync(packageName, revision, maxRevisions, ct);
        }

        public Task<RevisionTrimResult> TrimExcessRevisionsAsync(int maxRevisions, CancellationToken ct = default)
        {
            return inner.TrimExcessRevisionsAsync(maxRevisions, ct);
        }

        public Task<IReadOnlyList<PackageSyncState>> ListSyncStatesAsync(CancellationToken ct = default)
        {
            return inner.ListSyncStatesAsync(ct);
        }

        public Task UpdateSyncStateAsync(
            IReadOnlyCollection<string> packageNames, string? upstreamHead, bool succeeded, string? errorMessage,
            CancellationToken ct = default)
        {
            return inner.UpdateSyncStateAsync(packageNames, upstreamHead, succeeded, errorMessage, ct);
        }

        public Task DeleteAsync(string packageName, CancellationToken ct = default)
        {
            if (!HasThrown)
            {
                HasThrown = true;
                throw new InvalidOperationException("simulated delete failure");
            }

            return inner.DeleteAsync(packageName, ct);
        }
    }
}
