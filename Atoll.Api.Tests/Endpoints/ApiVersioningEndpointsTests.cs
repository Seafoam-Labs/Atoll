using System.Net;
using Atoll.Api.Tests.Support;

namespace Atoll.Api.Tests.Endpoints;

public sealed class ApiVersioningEndpointsTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly ApiTestFactory _factory;

    public ApiVersioningEndpointsTests()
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
    public async Task GetV1Search_ServedWithApiSupportedVersionsHeader()
    {
        var response = await _client.GetAsync("/v1/search?query=portable-kit", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.TryGetValues("api-supported-versions", out var versions) &&
            versions.SequenceEqual(["1.0"], StringComparer.Ordinal)).IsTrue().Because("Expected api-supported-versions: 1.0");
    }

    [Test]
    public async Task MapEndpoints_UnversionedRestRoutes_Return404()
    {
        var search = await _client.GetAsync("/search?query=portable-kit", TestContext.Current!.Execution.CancellationToken);
        var packages = await _client.GetAsync("/packages", TestContext.Current!.Execution.CancellationToken);
        var package = await _client.GetAsync("/packages/portable-kit", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(search.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(packages.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(package.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
    }

    [Test]
    public async Task MapEndpoints_UnsupportedUrlSegmentVersion_Returns404()
    {
        var search = await _client.GetAsync("/v2/search?query=portable-kit", TestContext.Current!.Execution.CancellationToken);
        var packages = await _client.GetAsync("/v2/packages", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(search.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(packages.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
    }

    [Test]
    public async Task MapEndpoints_QueryStringVersioning_IsNotHonored()
    {
        var response = await _client.GetAsync("/packages?api-version=1.0", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task MapEndpoints_ProtocolFixedSurfaces_RemainVersionNeutral()
    {
        var health = await _client.GetAsync("/health", TestContext.Current!.Execution.CancellationToken);
        var rpc = await _client.GetAsync("/rpc?v=5&type=suggest&arg=portable", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(health.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(rpc.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
    }

    [Test]
    public async Task GetOpenApiV1Json_ServedPerVersionWithSubstitutedPaths()
    {
        var v1 = await _client.GetAsync("/openapi/v1.json", TestContext.Current!.Execution.CancellationToken);
        var bare = await _client.GetAsync("/openapi/1.0.json", TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(v1.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(bare.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }

        var json = await v1.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var paths = doc.RootElement.GetProperty("paths");

        using (Assert.Multiple())
        {
            await Assert.That(paths.TryGetProperty("/v1/packages", out _)).IsTrue();
            await Assert.That(paths.TryGetProperty("/packages", out _)).IsFalse();
            await Assert.That(paths.TryGetProperty("/rpc", out _)).IsTrue();
        }
    }
}
