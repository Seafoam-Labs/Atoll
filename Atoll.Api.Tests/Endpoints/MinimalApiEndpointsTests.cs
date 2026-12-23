using System.Net;
using System.Text.Json;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Endpoints;

public sealed class MinimalApiEndpointsTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly ApiTestFactory _factory;

    public MinimalApiEndpointsTests()
    {
        _factory = new ApiTestFactory();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Test]
    public async Task GetHealth_WithHeadVerb_ReturnsOk()
    {
        var get = await _client.GetAsync("/health", TestContext.Current!.Execution.CancellationToken);
        var head = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/health"), TestContext.Current!.Execution.CancellationToken);

        await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task GetV1Search_NameProvidesAndWordsQueries_ReturnExpectedNames()
    {
        var byName = await SearchNamesAsync("query=portable-kit,not-real");
        var byProvides = await SearchNamesAsync("query=shelly&by=provides");
        var byWords = await SearchNamesAsync("query=handheld,portable&by=words");

        await Assert.That(byName).IsEquivalentTo(["portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(byProvides).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        // Words orders by votes descending: portable-pro carries 20, portable-kit 5.
        await Assert.That(byWords).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task GetV1Search_ByName_IsExactCaseSensitiveAndSubstringFree()
    {
        var exact = await SearchNamesAsync("by=name&query=shelly-bin");
        var wrongCase = await SearchNamesAsync("by=name&query=Shelly-Bin");
        var nearMissPrefix = await SearchNamesAsync("by=name&query=portable");
        var providesValue = await SearchNamesAsync("by=name&query=shelly");
        var unknown = await SearchNamesAsync("by=name&query=not-real");

        await Assert.That(exact).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(wrongCase).IsEmpty();
        await Assert.That(nearMissPrefix).IsEmpty();
        await Assert.That(providesValue).IsEmpty();
        await Assert.That(unknown).IsEmpty();
    }

    [Test]
    public async Task GetV1Search_ByWords_RequiresEveryToken()
    {
        var allTokens = await SearchNamesAsync("by=words&query=handheld,emulator");
        var missingToken = await SearchNamesAsync("by=words&query=handheld,missing");
        var wrongCase = await SearchNamesAsync("by=words&query=Handheld");

        await Assert.That(allTokens).IsEquivalentTo(["portable-pro"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(missingToken).IsEmpty();
        await Assert.That(wrongCase).IsEmpty();
    }

    [Test]
    public async Task GetV1Search_ByProvides_IsExactAndFallsBackToSelfName()
    {
        var exact = await SearchNamesAsync("by=provides&query=shelly");
        var nearMissPrefix = await SearchNamesAsync("by=provides&query=shel");
        var selfNameFallback = await SearchNamesAsync("by=provides&query=portable-kit");
        var explicitSelfName = await SearchNamesAsync("by=provides&query=shelly-bin");
        var unknown = await SearchNamesAsync("by=provides&query=not-real");

        await Assert.That(exact).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(nearMissPrefix).IsEmpty();
        await Assert.That(selfNameFallback).IsEquivalentTo(["portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(explicitSelfName).IsEmpty();
        await Assert.That(unknown).IsEmpty();
    }

    [Test]
    public async Task GetV1Search_QueryBinding_PinsSpacesEncodingRepeatsAndEmpties()
    {
        // Legacy modes never treat a space as a separator; "portable kit" stays one literal key.
        var space = await SearchNamesAsync("by=words&query=portable%20kit");
        // Percent-encoded commas and dashes decode before SearchQuery.TryParse runs.
        var encodedComma = await SearchNamesAsync("by=name&query=portable-kit%2Cnot-real");
        var encodedName = await SearchNamesAsync("by=name&query=shelly%2Dbin");
        // Repeated parameters are comma-joined by the binder, so a miss-first pair still batches.
        var repeated = await SearchNamesAsync("by=name&query=not-real&query=portable-kit");
        var empty = await SearchNamesAsync("by=name&query=");
        var emptySegments = await SearchNamesAsync("by=name&query=%2C%2C%20");
        var missing = await SearchNamesAsync("by=name");

        await Assert.That(space).IsEmpty();
        await Assert.That(encodedComma).IsEquivalentTo(["portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(encodedName).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(repeated).IsEquivalentTo(["portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(empty).IsEmpty();
        await Assert.That(emptySegments).IsEmpty();
        await Assert.That(missing).IsEmpty();
    }

    [Test]
    public async Task GetV1Search_RepeatedByValues_CombineAsFlags()
    {
        // "name,words" ORs to Words because Name is 0; an undefined combination is rejected instead.
        var collapsed = await SearchNamesAsync("query=handheld&by=name&by=words");
        var undefined = await _client.GetAsync("/v1/search?query=handheld&by=provides&by=words", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(collapsed).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        await Assert.That(undefined.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task GetV1Search_ByRelevance_ServesRankedBareArray()
    {
        var portable = await SearchNamesAsync("query=portable&by=relevance");
        var upperCase = await SearchNamesAsync("query=SHELLY&by=Relevance");
        var wordTie = await SearchNamesAsync("query=handheld&by=relevance");
        var token = await SearchNamesAsync("query=kit&by=relevance");
        var noHit = await SearchNamesAsync("query=brwose&by=relevance");

        using (Assert.Multiple())
        {
            // Exact provides (portable-pro) outranks the name prefix (portable-kit).
            await Assert.That(portable).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            // Case-insensitive name match still finds shelly-bin while case-sensitive provides misses.
            await Assert.That(upperCase).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            // Pure word-posting tie broken by votes descending (portable-pro 20, portable-kit 5).
            await Assert.That(wordTie).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(token).IsEquivalentTo(["portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(noHit).IsEmpty();
        }
    }

    [Test]
    public async Task GetV1Search_PlusSeparatorAndLiteralPlus_RankIdentically()
    {
        // QueryStringEnumerable.Decode turns '+' into a space before unescaping, so "portable+pro" is
        // two terms; "%2B" unescapes to a literal '+' that survives as one term, which resolves
        // through the "portable"/"pro" postings its segment splits into and ranks on votes.
        var plusAsSeparator = await SearchNamesAsync("query=portable+pro&by=relevance");
        var plusAsLiteral = await SearchNamesAsync("query=portable%2Bpro&by=relevance");

        using (Assert.Multiple())
        {
            // Two-term coverage ranks portable-pro (both terms) above portable-kit (prefix only).
            await Assert.That(plusAsSeparator).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
            await Assert.That(plusAsLiteral).IsEquivalentTo(["portable-pro", "portable-kit"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
        }
    }

    [Test]
    public async Task GetV1Search_RelevanceItem_OmitsScoreAndTierFields()
    {
        var response = await _client.GetAsync("/v1/search?query=portable&by=relevance", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var first = document.RootElement[0];

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.ValueKind).IsEqualTo(JsonValueKind.Array);
            await Assert.That(first.TryGetProperty("name", out _)).IsTrue();
            await Assert.That(first.TryGetProperty("score", out _)).IsFalse();
            await Assert.That(first.TryGetProperty("tier", out _)).IsFalse();
        }
    }

    [Test]
    public async Task GetV1Search_RelevanceQueryOverBound_ReturnsProblemDetails400()
    {
        var overBound = new string('a', 257);

        var response = await _client.GetAsync($"/v1/search?query={overBound}&by=relevance", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        // GlobalExceptionHandler maps ArgumentOutOfRangeException to ProblemDetails, message as title;
        // the message carries the framework's "(Parameter 'raw') / Actual value was 257." suffix.
        using var document = JsonDocument.Parse(body);
        await Assert.That(document.RootElement.GetProperty("title").GetString()).StartsWith("Relevance query must be at most 256 characters.");
    }

    [Test]
    public async Task MapEndpoints_UnknownByValueAndUnknownRoute_Return400And404()
    {
        var invalidBy = await _client.GetAsync("/v1/search?query=shelly&by=unknown", TestContext.Current!.Execution.CancellationToken);
        var unknown = await _client.GetAsync("/does-not-exist", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(invalidBy.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task GetMetrics_AfterSearch_ExposesPrometheusAndAtollSamples()
    {
        _ = await _client.GetAsync("/v1/search?query=portable-kit", TestContext.Current!.Execution.CancellationToken);

        var response = await _client.GetAsync("/metrics", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/plain");

        using (Assert.Multiple())
        {
            // The search request above is counted, and the sample index has 3 names / 3 provides.
            await Assert.That(body).Matches(@"atoll_search_requests_total\{[^}]*\} [1-9]");
            await Assert.That(body).Matches("""atoll_index_size\{[^}]*index="names"[^}]*\} 3""");
            await Assert.That(body).Matches("""atoll_index_size\{[^}]*index="provides"[^}]*\} 3""");
            await Assert.That(body).Matches("""atoll_index_size\{[^}]*index="words"[^}]*\} [1-9]""");

            // Uptime gauge plus ASP.NET Core request metrics from instrumentation.
            await Assert.That(body).Contains("atoll_process_uptime_seconds");
            await Assert.That(body).Contains("http_server_request_duration_seconds");
        }
    }

    private async Task<string[]> SearchNamesAsync(string queryString)
    {
        var response = await _client.GetAsync($"/v1/search?{queryString}", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var document = JsonDocument.Parse(body);
        return
        [
            .. document.RootElement
                .EnumerateArray()
                .Select(element => element.GetProperty("name").GetString() ?? string.Empty)
        ];
    }
}
