using System.Net;
using System.Text.Json;
using Atoll.Api.Services.Catalog.Rpc;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Endpoints;

public sealed class AurRpcEndpointsTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly ApiTestFactory _factory;

    public AurRpcEndpointsTests()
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
    public async Task GetRpc_InfoRequest_ReturnsAurwebV5ContractAndClonePath()
    {
        var response = await _client.GetAsync("/rpc?v=5&type=info&arg[]=shelly-bin&arg[]=missing", TestContext.Current!.Execution.CancellationToken);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken));
        var root = body.RootElement;
        var package = root.GetProperty("results")[0];

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(root.GetProperty("version").GetInt32()).IsEqualTo(5);
            await Assert.That(root.GetProperty("type").GetString()).IsEqualTo("multiinfo");
            await Assert.That(root.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
            await Assert.That(package.GetProperty("ID").GetInt64()).IsEqualTo(101);
            await Assert.That(package.GetProperty("Name").GetString()).IsEqualTo("shelly-bin");
            await Assert.That(package.GetProperty("PackageBase").GetString()).IsEqualTo("shelly");
            await Assert.That(package.GetProperty("URLPath").GetString()).IsEqualTo("/shelly.git");
            await Assert.That(package.GetProperty("Depends")[0].GetString()).IsEqualTo("pacman>=6");
            await Assert.That(package.GetProperty("CheckDepends")[0].GetString()).IsEqualTo("bats");
            await Assert.That(package.GetProperty("Groups")[0].GetString()).IsEqualTo("atoll-test");
            await Assert.That(package.GetProperty("Replaces")[0].GetString()).IsEqualTo("shelly-old");
        }
    }

    [Test]
    public async Task PostRpc_ParuFormEncodedInfoRequest_ReturnsMultiinfoResult()
    {
        using var content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("v", "5"),
            new KeyValuePair<string, string>("type", "info"),
            new KeyValuePair<string, string>("arg[]", "shelly-bin"),
            new KeyValuePair<string, string>("arg[]", "missing")
        ]);

        var response = await _client.PostAsync("/rpc", content, TestContext.Current!.Execution.CancellationToken);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body.RootElement.GetProperty("type").GetString()).IsEqualTo("multiinfo");
            await Assert.That(body.RootElement.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
            await Assert.That(body.RootElement.GetProperty("results")[0].GetProperty("Name").GetString()).IsEqualTo("shelly-bin");
        }
    }

    [Test]
    public async Task GetRpc_Search_SupportsDefaultAndRelationFields()
    {
        var byDescription = await JsonAsync("/rpc?v=5&type=search&arg=modern");
        var byProvides = await JsonAsync("/rpc?v=5&type=search&arg=shelly&by=provides");
        var byCheckDepends = await JsonAsync("/rpc?v=5&type=search&arg=bats&by=checkdepends");

        using (Assert.Multiple())
        {
            await Assert.That(byDescription.GetProperty("results")[0].GetProperty("Name").GetString()).IsEqualTo("shelly-bin");
            await Assert.That(byProvides.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
            await Assert.That(byCheckDepends.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
        }
    }

    [Test]
    public async Task MapAurRpcEndpoints_PathRoutesAndSuggestions_AreServed()
    {
        var info = await JsonAsync("/rpc/v5/info/shelly-bin");
        var search = await JsonAsync("/rpc/v5/search/portable?by=name");
        var suggestions = await JsonAsync("/rpc/v5/suggest/port");
        var packageBaseSuggestions = await JsonAsync("/rpc/v5/suggest-pkgbase/shel");

        using (Assert.Multiple())
        {
            await Assert.That(info.GetProperty("type").GetString()).IsEqualTo("multiinfo");
            await Assert.That(search.GetProperty("resultcount").GetInt32()).IsEqualTo(2);
            await Assert.That(suggestions.GetArrayLength()).IsEqualTo(2);
            await Assert.That(packageBaseSuggestions[0].GetString()).IsEqualTo("shelly");
        }
    }

    [Test]
    [Arguments("/rpc?type=info&arg=shelly-bin", "Please specify an API version.")]
    [Arguments("/rpc?v=4&type=info&arg=shelly-bin", "Invalid version specified.")]
    [Arguments("/rpc?v=5&type=search&arg=x", "Query arg too small.")]
    [Arguments("/rpc?v=5&type=search&arg=shelly&by=unknown", "Incorrect by field specified.")]
    public async Task GetRpc_InvalidRequests_ReturnAurwebErrorEnvelopes(string path, string expectedError)
    {
        var body = await JsonAsync(path);

        using (Assert.Multiple())
        {
            await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("error");
            await Assert.That(body.GetProperty("resultcount").GetInt32()).IsEqualTo(0);
            await Assert.That(body.GetProperty("error").GetString()).IsEqualTo(expectedError);
        }
    }

    [Test]
    public async Task GetRpc_InfoResult_CarriesExactUppercaseWireFieldSet()
    {
        var body = await JsonAsync("/rpc?v=5&type=info&arg=shelly-bin");

        var fields = body.GetProperty("results")[0].EnumerateObject().Select(property => property.Name);

        await Assert.That(fields).IsEquivalentTo([
                "ID", "Name", "PackageBaseID", "PackageBase", "Version", "Description", "URL",
                "NumVotes", "Popularity", "OutOfDate", "Maintainer", "FirstSubmitted", "LastModified",
                "URLPath", "Depends", "CheckDepends", "Provides", "Replaces", "Groups", "License", "Keywords"
            ], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task GetRpc_SearchFieldPredicates_MatchAurwebSemantics()
    {
        var providesExact = await JsonAsync("/rpc?v=5&type=search&arg=shel&by=provides");
        var providesHit = await JsonAsync("/rpc?v=5&type=search&arg=shelly&by=provides");
        var dependsStripped = await JsonAsync("/rpc?v=5&type=search&arg=pacman&by=depends");
        var dependsWithConstraint = await JsonAsync("/rpc?v=5&type=search&arg=pacman%3E%3D6&by=depends");
        var maintainerExact = await JsonAsync("/rpc?v=5&type=search&arg=alice&by=maintainer");
        var maintainerSubstring = await JsonAsync("/rpc?v=5&type=search&arg=ali&by=maintainer");

        using (Assert.Multiple())
        {
            await Assert.That(providesExact.GetProperty("resultcount").GetInt32()).IsEqualTo(0);
            await Assert.That(providesHit.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
            // Version constraints are stripped from both sides of the comparison.
            await Assert.That(dependsStripped.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
            await Assert.That(dependsWithConstraint.GetProperty("resultcount").GetInt32()).IsEqualTo(0);
            await Assert.That(maintainerExact.GetProperty("resultcount").GetInt32()).IsEqualTo(1);
            await Assert.That(maintainerSubstring.GetProperty("resultcount").GetInt32()).IsEqualTo(0);
        }
    }

    [Test]
    public async Task GetRpc_SearchByName_OrdersMatchesOrdinal()
    {
        await using var factory = new ApiTestFactory { Index = TestData.IndexFromNames(["alpha", "ALPHA", "alpha-b", "alpha_a"]) };
        using var client = factory.CreateClient();

        var body = await JsonAsync(client, "/rpc?v=5&type=search&arg=alph&by=name");

        var names = body.GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("Name").GetString() ?? string.Empty);

        await Assert.That(names).IsEquivalentTo(["ALPHA", "alpha", "alpha-b", "alpha_a"], CollectionOrdering.Matching).Using(StringComparer.Ordinal);
    }

    [Test]
    public async Task GetRpc_SearchAtMaxResults_ReturnsEveryResult()
    {
        await using var factory = BulkFactory(AurRpcService.MaxResults);
        using var client = factory.CreateClient();

        var body = await JsonAsync(client, "/rpc?v=5&type=search&arg=bulk&by=name");

        var results = body.GetProperty("results");
        using (Assert.Multiple())
        {
            await Assert.That(body.GetProperty("resultcount").GetInt32()).IsEqualTo(AurRpcService.MaxResults);
            await Assert.That(results.GetArrayLength()).IsEqualTo(AurRpcService.MaxResults);
            await Assert.That(results[0].GetProperty("Name").GetString()).IsEqualTo("bulk-0000");
            await Assert.That(results[results.GetArrayLength() - 1].GetProperty("Name").GetString()).IsEqualTo("bulk-4999");
        }
    }

    [Test]
    public async Task GetRpc_SearchOverMaxResults_ReturnsTooManyPackageResults()
    {
        await using var factory = BulkFactory(AurRpcService.MaxResults + 1);
        using var client = factory.CreateClient();

        var body = await JsonAsync(client, "/rpc?v=5&type=search&arg=bulk&by=name");

        using (Assert.Multiple())
        {
            await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("error");
            await Assert.That(body.GetProperty("resultcount").GetInt32()).IsEqualTo(0);
            await Assert.That(body.GetProperty("error").GetString()).IsEqualTo("Too many package results.");
        }
    }

    private static ApiTestFactory BulkFactory(int count) => new()
    {
        Index = TestData.IndexFromNames(Enumerable.Range(0, count).Select(i => $"bulk-{i:0000}"))
    };

    private Task<JsonElement> JsonAsync(string path) => JsonAsync(_client, path);

    private static async Task<JsonElement> JsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, TestContext.Current!.Execution.CancellationToken);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken));
        return document.RootElement.Clone();
    }
}
