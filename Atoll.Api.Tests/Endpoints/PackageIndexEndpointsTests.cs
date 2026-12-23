using System.Net;
using System.Text.Json;
using Atoll.Api.Services.Packages.Persistence;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Endpoints;

public sealed class PackageIndexEndpointsTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly SecurityTestFactory _factory;

    public PackageIndexEndpointsTests()
    {
        _factory = new SecurityTestFactory();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Test]
    public async Task GetV1Packages_SecondPage_ReturnsOrderedItemsAndEnvelopeMetadata()
    {
        foreach (var name in new[] { "c-carrot", "a-apple", "e-egg", "b-banana", "d-date", "f-fig", "g-grape" })
            await SeedAsync(name);

        await AppendAsync("e-egg", "rev-2");

        var response = await _client.GetAsync("/v1/packages?limit=3&page=2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        using (Assert.Multiple())
        {
            await Assert.That(root.GetProperty("page").GetInt32()).IsEqualTo(2);
            await Assert.That(root.GetProperty("limit").GetInt32()).IsEqualTo(3);
            await Assert.That(root.GetProperty("totalItems").GetInt64()).IsEqualTo(7);
            await Assert.That(root.GetProperty("totalPages").GetInt32()).IsEqualTo(3);

            var items = root.GetProperty("items");
            await Assert.That(items.GetArrayLength()).IsEqualTo(3);
            await Assert.That(items[0].GetProperty("name").GetString()).IsEqualTo("d-date");
            await Assert.That(items[1].GetProperty("name").GetString()).IsEqualTo("e-egg");
            await Assert.That(items[2].GetProperty("name").GetString()).IsEqualTo("f-fig");

            await Assert.That(items[0].GetProperty("headRevisionId").GetString()).IsEqualTo("rev-1");
            await Assert.That(items[0].GetProperty("revisionCount").GetInt32()).IsEqualTo(1);
            // Dropped from the contract: nothing ever wrote it, so it was always null on the wire.
            await Assert.That(items[0].TryGetProperty("upstreamPackageBase", out _)).IsFalse();
            await Assert.That(items[0].TryGetProperty("createdAt", out var createdAt)).IsTrue();
            await Assert.That(createdAt.GetDateTimeOffset() > DateTimeOffset.MinValue).IsTrue();
            await Assert.That(items[0].GetProperty("description").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(items[0].GetProperty("numVotes").ValueKind).IsEqualTo(JsonValueKind.Null);

            await Assert.That(items[1].GetProperty("headRevisionId").GetString()).IsEqualTo("rev-2");
            await Assert.That(items[1].GetProperty("revisionCount").GetInt32()).IsEqualTo(2);
        }
    }

    [Test]
    public async Task GetV1Packages_OmittedPaging_DefaultsToFirstPageAndDefaultLimit()
    {
        foreach (var name in new[] { "b-banana", "a-apple", "c-carrot" })
            await SeedAsync(name);

        var response = await _client.GetAsync("/v1/packages", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        using (Assert.Multiple())
        {
            await Assert.That(root.GetProperty("page").GetInt32()).IsEqualTo(1);
            await Assert.That(root.GetProperty("limit").GetInt32()).IsEqualTo(50);
            await Assert.That(root.GetProperty("totalItems").GetInt64()).IsEqualTo(3);
            await Assert.That(root.GetProperty("totalPages").GetInt32()).IsEqualTo(1);
            await Assert.That(root.GetProperty("items").GetArrayLength()).IsEqualTo(3);
            await Assert.That(root.GetProperty("items")[0].GetProperty("name").GetString()).IsEqualTo("a-apple");
        }
    }

    [Test]
    public async Task GetV1Packages_OutOfRangeOrMalformedParameters_Return400()
    {
        var zeroPage = await _client.GetAsync("/v1/packages?page=0", TestContext.Current!.Execution.CancellationToken);
        var zeroLimit = await _client.GetAsync("/v1/packages?limit=0", TestContext.Current!.Execution.CancellationToken);
        var overMaxLimit = await _client.GetAsync("/v1/packages?limit=201", TestContext.Current!.Execution.CancellationToken);
        var malformedPage = await _client.GetAsync("/v1/packages?page=abc", TestContext.Current!.Execution.CancellationToken);
        var malformedSort = await _client.GetAsync("/v1/packages?sortBy=bogus", TestContext.Current!.Execution.CancellationToken);
        var malformedOrder = await _client.GetAsync("/v1/packages?order=bogus", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(zeroPage.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(zeroLimit.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(overMaxLimit.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(malformedPage.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(malformedSort.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(malformedOrder.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
    }

    [Test]
    public async Task GetV1Packages_NameSortWithOrder_AppliesBothDirections()
    {
        foreach (var name in new[] { "b-banana", "a-apple", "c-carrot" })
            await SeedAsync(name);

        var descending = await _client.GetAsync("/v1/packages?sortBy=name&order=desc", TestContext.Current!.Execution.CancellationToken);
        var ascending = await _client.GetAsync("/v1/packages?sortBy=name&order=ASC", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(descending.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(ascending.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        var descendingBody = await descending.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var descendingDoc = JsonDocument.Parse(descendingBody);
        var descendingNames = descendingDoc.RootElement.GetProperty("items")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

        var ascendingBody = await ascending.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var ascendingDoc = JsonDocument.Parse(ascendingBody);
        var ascendingNames = ascendingDoc.RootElement.GetProperty("items")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

        using (Assert.Multiple())
        {
            await Assert.That(descendingNames).IsEquivalentTo(new[] { "c-carrot", "b-banana", "a-apple" }, CollectionOrdering.Matching);
            await Assert.That(ascendingNames).IsEquivalentTo(new[] { "a-apple", "b-banana", "c-carrot" }, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task GetV1Packages_VotesSort_OmittedOrderDefaultsToAscending()
    {
        foreach (var name in new[] { "portable-kit", "portable-pro", "shelly-bin", "a-absent" })
            await SeedAsync(name);

        var response = await _client.GetAsync("/v1/packages?sortBy=votes&limit=4", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var names = doc.RootElement.GetProperty("items")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

        // Sample index votes: portable-pro 20, shelly-bin 10, portable-kit 5; "a-absent" ranks as zero.
        await Assert.That(names).IsEquivalentTo(new[] { "a-absent", "portable-kit", "shelly-bin", "portable-pro" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task GetV1Packages_VotesDescending_SortsAcrossPages()
    {
        foreach (var name in new[] { "portable-kit", "portable-pro", "shelly-bin", "a-absent" })
            await SeedAsync(name);

        var firstPage = await _client.GetAsync("/v1/packages?sortBy=votes&order=desc&limit=2&page=1", TestContext.Current!.Execution.CancellationToken);
        var secondPage = await _client.GetAsync("/v1/packages?sortBy=VOTES&order=desc&limit=2&page=2", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(firstPage.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(secondPage.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        var firstBody = await firstPage.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var firstDoc = JsonDocument.Parse(firstBody);
        var firstItems = firstDoc.RootElement.GetProperty("items");

        var secondBody = await secondPage.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var secondDoc = JsonDocument.Parse(secondBody);
        var secondItems = secondDoc.RootElement.GetProperty("items");

        using (Assert.Multiple())
        {
            // Sample index votes: portable-pro 20, shelly-bin 10, portable-kit 5;
            // "a-absent" is not in the index and ranks as zero votes on the last page.
            await Assert.That(firstItems[0].GetProperty("name").GetString()).IsEqualTo("portable-pro");
            await Assert.That(firstItems[1].GetProperty("name").GetString()).IsEqualTo("shelly-bin");
            await Assert.That(secondItems[0].GetProperty("name").GetString()).IsEqualTo("portable-kit");
            await Assert.That(secondItems[1].GetProperty("name").GetString()).IsEqualTo("a-absent");
            await Assert.That(secondItems[1].GetProperty("numVotes").ValueKind).IsEqualTo(JsonValueKind.Null);
        }
    }

    [Test]
    public async Task GetV1Packages_CommaJoinedSortValues_CollapseOntoOneColumn()
    {
        foreach (var name in new[] { "portable-kit", "portable-pro", "shelly-bin" })
            await SeedAsync(name);

        // votes|popularity is 3, which is Version, so the page sorts by a column nobody asked for.
        var combined = await IndexNamesAsync("sortBy=votes,popularity&order=desc");
        var repeated = await IndexNamesAsync("sortBy=votes&sortBy=popularity&order=desc");
        var numeric = await IndexNamesAsync("sortBy=3&order=desc");
        var version = await IndexNamesAsync("sortBy=version&order=desc");
        var votes = await IndexNamesAsync("sortBy=votes&order=desc");
        var popularity = await IndexNamesAsync("sortBy=popularity&order=desc");

        using (Assert.Multiple())
        {
            // Sample index: only shelly-bin carries a version, and every popularity is 0, so all
            // three requested columns order these rows differently and the collapse is observable.
            await Assert.That(version).IsEquivalentTo(["shelly-bin", "portable-kit", "portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(combined).IsEquivalentTo(version, CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(repeated).IsEquivalentTo(version, CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(numeric).IsEquivalentTo(version, CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(votes).IsEquivalentTo(["portable-pro", "shelly-bin", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(popularity).IsEquivalentTo(["portable-kit", "portable-pro", "shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task GetV1Packages_PaddedNumericAndCombinedSortValues_BindDeterministically()
    {
        foreach (var name in new[] { "portable-kit", "portable-pro", "shelly-bin" })
            await SeedAsync(name);

        // asc|desc is 1, so a repeated order silently means Desc; Enum.TryParse trims padding.
        var combinedOrder = await IndexNamesAsync("sortBy=name&order=asc,desc");
        var padded = await IndexNamesAsync("sortBy=%20name&order=DESC");
        var numeric = await IndexNamesAsync("sortBy=0&order=1");
        // Asc is 0, so an undefined order carries no Desc bit and reads as ascending.
        var undefinedOrder = await IndexNamesAsync("sortBy=name&order=2");

        using (Assert.Multiple())
        {
            await Assert.That(combinedOrder).IsEquivalentTo(["shelly-bin", "portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(padded).IsEquivalentTo(combinedOrder, CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(numeric).IsEquivalentTo(combinedOrder, CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(undefinedOrder).IsEquivalentTo(["portable-kit", "portable-pro", "shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task GetV1Packages_UndefinedNumericSort_ReturnsProblemDetails400()
    {
        await SeedAsync("portable-kit");

        // 8 binds like any other number and only the ranker's switch rejects it, so the 400 is a
        // ProblemDetails body rather than the HTML a binding failure produces.
        var response = await _client.GetAsync("/v1/packages?sortBy=8", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
        await Assert.That(body).Contains("sortBy");
    }

    [Test]
    public async Task GetV1Packages_PageBeyondLast_ReturnsEmptyItems()
    {
        foreach (var name in new[] { "b-banana", "a-apple", "c-carrot" })
            await SeedAsync(name);

        var response = await _client.GetAsync("/v1/packages?page=99&limit=3", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        using (Assert.Multiple())
        {
            await Assert.That(root.GetProperty("items").GetArrayLength()).IsEqualTo(0);
            await Assert.That(root.GetProperty("page").GetInt32()).IsEqualTo(99);
            await Assert.That(root.GetProperty("totalItems").GetInt64()).IsEqualTo(3);
            await Assert.That(root.GetProperty("totalPages").GetInt32()).IsEqualTo(1);
        }
    }

    [Test]
    public async Task GetV1Packages_IntMaxPage_ReturnsEmptyItemsWithoutOverflow()
    {
        foreach (var name in new[] { "b-banana", "a-apple", "c-carrot" })
            await SeedAsync(name);

        var response = await _client.GetAsync("/v1/packages?page=2147483647&limit=200", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);

        await Assert.That(doc.RootElement.GetProperty("items").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task GetV1Packages_EmptyCorpus_ReturnsEmptyEnvelope()
    {
        await using var factory = new SecurityTestFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/v1/packages", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        using (Assert.Multiple())
        {
            await Assert.That(root.GetProperty("items").GetArrayLength()).IsEqualTo(0);
            await Assert.That(root.GetProperty("page").GetInt32()).IsEqualTo(1);
            await Assert.That(root.GetProperty("limit").GetInt32()).IsEqualTo(50);
            await Assert.That(root.GetProperty("totalItems").GetInt64()).IsEqualTo(0);
            await Assert.That(root.GetProperty("totalPages").GetInt32()).IsEqualTo(0);
        }
    }

    [Test]
    public async Task GetV1Packages_IndexedNames_CarryCatalogFields()
    {
        await SeedAsync("shelly-bin");
        await SeedAsync("a-apple");

        var response = await _client.GetAsync("/v1/packages?limit=2", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var items = doc.RootElement.GetProperty("items");

        await Assert.That(items.GetArrayLength()).IsEqualTo(2);

        var apple = items[0];
        using (Assert.Multiple())
        {
            await Assert.That(apple.GetProperty("name").GetString()).IsEqualTo("a-apple");
            await Assert.That(apple.GetProperty("description").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("version").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("numVotes").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("popularity").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("outOfDate").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("url").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("maintainer").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("packageBase").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("firstSubmitted").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("lastModified").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("license").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("depends").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("makeDepends").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("optDepends").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(apple.GetProperty("provides").ValueKind).IsEqualTo(JsonValueKind.Null);
        }

        var shelly = items[1];
        using (Assert.Multiple())
        {
            await Assert.That(shelly.GetProperty("name").GetString()).IsEqualTo("shelly-bin");
            await Assert.That(shelly.GetProperty("description").GetString()).IsEqualTo("Shelly: A Modern Arch Package Manager (prebuilt binary)");
            await Assert.That(shelly.GetProperty("version").GetString()).IsEqualTo("1.2.3-1");
            await Assert.That(shelly.GetProperty("numVotes").GetInt32()).IsEqualTo(10);
            await Assert.That(shelly.GetProperty("popularity").GetDouble()).IsEqualTo(0);
            await Assert.That(shelly.GetProperty("outOfDate").GetInt64()).IsEqualTo(1735689600);
            await Assert.That(shelly.GetProperty("url").GetString()).IsEqualTo("https://example.test/shelly");
            await Assert.That(shelly.GetProperty("maintainer").GetString()).IsEqualTo("alice");
            await Assert.That(shelly.GetProperty("packageBase").GetString()).IsEqualTo("shelly");
            await Assert.That(shelly.GetProperty("license").EnumerateArray().Select(e => e.GetString()!)).IsEquivalentTo(new[] { "MIT" });
            await Assert.That(shelly.GetProperty("depends").EnumerateArray().Select(e => e.GetString()!)).IsEquivalentTo(new[] { "pacman>=6" });
            await Assert.That(shelly.GetProperty("provides").EnumerateArray().Select(e => e.GetString()!)).IsEquivalentTo(new[] { "shelly" });
            await Assert.That(shelly.GetProperty("makeDepends").GetArrayLength()).IsEqualTo(0);
            await Assert.That(shelly.GetProperty("optDepends").GetArrayLength()).IsEqualTo(0);
            // The sample dump carries no submission timestamps, so they reach the wire as the
            // catalog's zero value, not as null; null is reserved for rows missing from the dump.
            await Assert.That(shelly.GetProperty("firstSubmitted").GetInt64()).IsEqualTo(0);
            await Assert.That(shelly.GetProperty("lastModified").GetInt64()).IsEqualTo(0);
        }
    }

    [Test]
    public async Task GetV1Search_IndexPageNames_RoundTripThroughNameHydration()
    {
        await SeedAsync("portable-pro");
        await SeedAsync("shelly-bin");
        // Seeded but absent from the AUR metadata index, so hydration must drop it.
        await SeedAsync("zzz-unindexed");

        var pageNames = await IndexNamesAsync("limit=10");

        await Assert.That(pageNames).IsEquivalentTo(["portable-pro", "shelly-bin", "zzz-unindexed"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);

        var searchResponse = await _client.GetAsync(
            $"/v1/search?by=name&query={Uri.EscapeDataString(string.Join(',', pageNames))}",
            TestContext.Current!.Execution.CancellationToken);
        await Assert.That(searchResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var searchBody = await searchResponse.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var searchDoc = JsonDocument.Parse(searchBody);
        var hydrated = searchDoc.RootElement;

        await Assert.That(hydrated.ValueKind).IsEqualTo(JsonValueKind.Array);
        await Assert.That(hydrated.EnumerateArray()
                .Select(item => item.GetProperty("name").GetString() ?? string.Empty)
                .Order(StringComparer.Ordinal)).IsEquivalentTo(["portable-pro", "shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);

        var shelly = hydrated.EnumerateArray().Single(item =>
            string.Equals(item.GetProperty("name").GetString(), "shelly-bin", StringComparison.Ordinal));
        using (Assert.Multiple())
        {
            await Assert.That(shelly.GetProperty("version").GetString()).IsEqualTo("1.2.3-1");
            await Assert.That(shelly.GetProperty("numVotes").GetInt32()).IsEqualTo(10);
            await Assert.That(shelly.GetProperty("packageBase").GetString()).IsEqualTo("shelly");
        }
    }

    private async Task<string[]> IndexNamesAsync(string queryString)
    {
        var response = await _client.GetAsync($"/v1/packages?{queryString}", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken));
        return
        [
            .. document.RootElement.GetProperty("items")
                .EnumerateArray()
                .Select(item => item.GetProperty("name").GetString() ?? string.Empty)
        ];
    }

    private async Task SeedAsync(string name, string revisionId = "rev-1")
    {
        var now = DateTimeOffset.UtcNow;
        await _factory.Repository.InsertSeedAsync(
            new PackageDocument
            {
                Id = name,
                PackageName = name,
                CreatedAt = now,
                UpdatedAt = now,
                HeadRevisionId = revisionId,
                Revisions =
                [
                    new PackageRevisionDocument { RevisionId = revisionId, CreatedAt = now, Author = "test", Message = "seed" }
                ]
            },
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(name, revisionId),
                PackageName = name,
                RevisionId = revisionId,
                CreatedAt = now,
                Author = "test",
                Message = "seed",
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
                {
                    ["PKGBUILD"] = PackageFileFactory.FromText($"pkgname={name}\n", size: 8 + name.Length)
                }
            }, TestContext.Current!.Execution.CancellationToken);
    }

    private async Task AppendAsync(string name, string revisionId)
    {
        var now = DateTimeOffset.UtcNow;
        await _factory.Repository.AppendRevisionAsync(
            name,
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId(name, revisionId),
                PackageName = name,
                RevisionId = revisionId,
                CreatedAt = now,
                Author = "test",
                Message = "append",
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
                {
                    ["PKGBUILD"] = PackageFileFactory.FromText($"pkgname={name}\n# {revisionId}\n", hash: revisionId, size: 10 + name.Length)
                }
            },
            10, TestContext.Current!.Execution.CancellationToken);
    }
}
