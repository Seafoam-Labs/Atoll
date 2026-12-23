using System.Net;
using System.Text.Json;
using Atoll.Api.Tests.Support;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Endpoints;

public sealed class OpenApiEndpointsTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly ApiTestFactory _factory;

    public OpenApiEndpointsTests()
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
    public async Task GetOpenApiV1Json_ExposesTypedEndpointsAndComponents()
    {
        var response = await _client.GetAsync("/openapi/v1.json", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        using (Assert.Multiple())
        {
            await Assert.That(root.TryGetProperty("openapi", out var version)).IsTrue();
            await Assert.That(version.GetString()).IsEqualTo("3.2.0");

            var paths = root.GetProperty("paths");
            await Assert.That(paths.TryGetProperty("/v1/search", out _)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages", out var packagesPath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages/{name}", out var packagePath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages/{name}/seed", out var seedPath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages/{name}/versions", out _)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages/{name}/security", out var securityPath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages/{name}/security/rescan", out var rescanPath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/v1/packages/{name}/tarball", out var tarballPath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/rpc", out _)).IsTrue();
            await Assert.That(paths.TryGetProperty("/rpc/v5/info", out _)).IsTrue();
            await Assert.That(paths.TryGetProperty("/rpc/v5/info/{arg}", out var rpcInfoArgPath)).IsTrue();
            await Assert.That(paths.TryGetProperty("/rpc/v5/search/{arg}", out _)).IsTrue();
            await Assert.That(paths.TryGetProperty("/rpc/v5/suggest/{arg}", out _)).IsTrue();

            // Verify status codes on endpoints
            var getIndexResponses = packagesPath.GetProperty("get").GetProperty("responses");
            await Assert.That(getIndexResponses.TryGetProperty("200", out _)).IsTrue();
            await Assert.That(getIndexResponses.TryGetProperty("400", out _)).IsTrue();
            await Assert.That(JsonSchemaReference(getIndexResponses, "200")).IsEqualTo("#/components/schemas/PackageIndexResponse");

            var getSecurityResponses = securityPath.GetProperty("get").GetProperty("responses");
            await Assert.That(getSecurityResponses.TryGetProperty("200", out _)).IsTrue();
            await Assert.That(getSecurityResponses.TryGetProperty("404", out _)).IsTrue();
            await Assert.That(JsonSchemaReferences(getSecurityResponses, "200")).IsEquivalentTo(new[]
            {
                "#/components/schemas/PackageSecurityHistoryResponse",
                "#/components/schemas/PackageSecurityRevisionResponse"
            });

            var postRescanResponses = rescanPath.GetProperty("post").GetProperty("responses");
            await Assert.That(postRescanResponses.TryGetProperty("202", out _)).IsTrue();
            await Assert.That(postRescanResponses.TryGetProperty("403", out _)).IsTrue();
            await Assert.That(postRescanResponses.TryGetProperty("404", out _)).IsTrue();

            // The tarball is deliberately ungated (human review surface): 200/404 only, no 403.
            var getTarballResponses = tarballPath.GetProperty("get").GetProperty("responses");
            await Assert.That(getTarballResponses.TryGetProperty("200", out _)).IsTrue();
            await Assert.That(getTarballResponses.TryGetProperty("404", out _)).IsTrue();
            await Assert.That(getTarballResponses.GetProperty("200").GetProperty("content").TryGetProperty("application/gzip", out _)).IsTrue();

            var getPackageResponses = packagePath.GetProperty("get").GetProperty("responses");
            await Assert.That(getPackageResponses.TryGetProperty("200", out _)).IsTrue();
            await Assert.That(getPackageResponses.TryGetProperty("403", out _)).IsTrue();

            var deletePackageResponses = packagePath.GetProperty("delete").GetProperty("responses");
            await Assert.That(deletePackageResponses.TryGetProperty("204", out _)).IsTrue();
            await Assert.That(deletePackageResponses.TryGetProperty("403", out _)).IsTrue();

            var seedPackageResponses = seedPath.GetProperty("post").GetProperty("responses");
            await Assert.That(seedPackageResponses.TryGetProperty("201", out _)).IsTrue();
            await Assert.That(seedPackageResponses.TryGetProperty("403", out _)).IsTrue();

            var rpcInfoResponses = rpcInfoArgPath.GetProperty("get").GetProperty("responses");
            await Assert.That(JsonSchemaReference(rpcInfoResponses, "200")).IsEqualTo("#/components/schemas/AurRpcResponse");


            // Verify schemas in components
            var schemas = root.GetProperty("components").GetProperty("schemas");
            await Assert.That(schemas.TryGetProperty("AurPackageMetadata", out _)).IsTrue();
            await Assert.That(schemas.TryGetProperty("AurRpcResponse", out _)).IsTrue();
            await Assert.That(schemas.TryGetProperty("AurRpcPackage", out _)).IsTrue();
            await Assert.That(schemas.TryGetProperty("PackageFiles", out var packageFilesSchema)).IsTrue();
            var packageFilesProperties = packageFilesSchema.GetProperty("properties");
            var packageFilesRequired = packageFilesSchema.GetProperty("required")
                .EnumerateArray()
                .Select(property => property.GetString()!)
                .Order(StringComparer.Ordinal)
                .ToArray();
            await Assert.That(packageFilesRequired).IsEquivalentTo(["files"], CollectionOrdering.Matching);
            // binaryFiles is additive: present only when a file is invalid UTF-8, and byte[] serializes
            // as a base64 string (the generator represents it as string/byte).
            var binaryFilesSchema = packageFilesProperties.GetProperty("binaryFiles");
            var binaryFilesTypes = SchemaTypes(binaryFilesSchema);
            await Assert.That(binaryFilesTypes).Contains("object");
            await Assert.That(binaryFilesTypes).Contains("null");
            var binaryFileValueSchema = binaryFilesSchema.GetProperty("additionalProperties");
            var binaryFileType = await Assert.That(SchemaTypes(binaryFileValueSchema)).HasSingleItem();
            await Assert.That(binaryFileType).IsEqualTo("string");
            await Assert.That(binaryFileValueSchema.GetProperty("format").GetString()).IsEqualTo("byte");
            await Assert.That(schemas.TryGetProperty("PackageVersion", out _)).IsTrue();
            await Assert.That(schemas.TryGetProperty("PackageIndexResponse", out _)).IsTrue();
            await Assert.That(schemas.TryGetProperty("PackageIndexEntry", out var indexEntrySchema)).IsTrue();
            var indexEntryProperties = indexEntrySchema.GetProperty("properties").EnumerateObject()
                .Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
            // upstreamPackageBase was dropped once the wire contract had a populated packageBase.
            await Assert.That(indexEntryProperties).DoesNotContain("upstreamPackageBase");
            await Assert.That(indexEntryProperties).IsSupersetOf(new HashSet<string>(StringComparer.Ordinal)
                {
                    "name", "description", "version", "numVotes", "popularity", "outOfDate", "url", "maintainer",
                    "packageBase", "firstSubmitted", "lastModified", "license", "depends", "makeDepends",
                    "optDepends", "provides"
                });
            await Assert.That(schemas.TryGetProperty("PackageSecurityHistoryResponse", out _)).IsTrue();
            await Assert.That(schemas.TryGetProperty("PackageSecurityRevisionResponse", out _)).IsTrue();
        }
    }

    // Nullable schemas carry type: ["object", "null"]; non-nullable ones carry a single string.
    private static string[] SchemaTypes(JsonElement schema)
    {
        var type = schema.GetProperty("type");
        return type.ValueKind == JsonValueKind.Array
            ? [.. type.EnumerateArray().Select(value => value.GetString() ?? string.Empty)]
            : [type.GetString() ?? string.Empty];
    }

    private static JsonElement JsonSchema(JsonElement responses, string statusCode)
    {
        return responses.GetProperty(statusCode)
            .GetProperty("content")
            .GetProperty("application/json")
            .GetProperty("schema");
    }

    private static string? JsonSchemaReference(JsonElement responses, string statusCode)
    {
        return JsonSchema(responses, statusCode).GetProperty("$ref").GetString();
    }

    private static string[] JsonSchemaReferences(JsonElement responses, string statusCode)
    {
        return
        [
            .. JsonSchema(responses, statusCode)
                .GetProperty("oneOf")
                .EnumerateArray()
                .Select(schema => schema.GetProperty("$ref").GetString()!)
        ];
    }
}
