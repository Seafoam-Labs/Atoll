using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Git;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Atoll.Api.Tests.Packages.Git;

[Property("Category", "RequiresGit")]
public sealed class GitSmartHttpEndpointsTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, byte[]> SampleFiles =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PKGBUILD"] = "pkgname=shelly\npkgver=1.0\n",
            [".SRCINFO"] = "pkgname = shelly\n"
        }.AsByteFiles();

    private HttpClient _client = null!;
    private GitTestFactory _factory = null!;
    private PackageService _packages = null!;

    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (!await GitTestAvailability.IsAvailableAsync())
            Skip.Test("git binary is required for these tests");

        _factory = new GitTestFactory();
        _client = _factory.CreateClient();
        _packages = (PackageService)_factory.Services.GetRequiredService<IPackageService>();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task InfoRefs_UnknownPackage_Returns404()
    {
        var response = await _client.GetAsync("/packages/missing.git/info/refs?service=git-upload-pack", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task InfoRefs_NonUploadPackService_Returns403()
    {
        await _packages.SeedFilesAsync("shelly", SampleFiles);

        var response = await _client.GetAsync("/packages/shelly.git/info/refs?service=git-receive-pack", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task InfoRefs_UploadPackService_ReturnsAdvertisementWithExpectedHeaders()
    {
        await _packages.SeedFilesAsync("shelly", SampleFiles);

        var response = await _client.GetAsync("/packages/shelly.git/info/refs?service=git-upload-pack", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/x-git-upload-pack-advertisement");
        await Assert.That(response.Headers.CacheControl?.NoCache).IsTrue().Because("Cache-Control: no-cache expected");

        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current!.Execution.CancellationToken);
        var text = Encoding.ASCII.GetString(body);
        await Assert.That(text).StartsWith("001e# service=git-upload-pack\n");
        await Assert.That(text).Contains("refs/heads/main");
    }

    [Test]
    public async Task RootInfoRefs_SplitPackageBase_ResolvesToSeededPackage()
    {
        await _packages.SeedFilesAsync("shelly-bin", SampleFiles);

        var response = await _client.GetAsync("/shelly.git/info/refs?service=git-upload-pack", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = Encoding.ASCII.GetString(await response.Content.ReadAsByteArrayAsync(TestContext.Current!.Execution.CancellationToken));
        await Assert.That(body).Contains("refs/heads/main");
    }

    [Test]
    public async Task UploadPack_UnknownPackage_Returns404()
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-git-upload-pack-request");

        var response = await _client.PostAsync("/packages/missing.git/git-upload-pack", content, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task UploadPack_StatelessRequest_ReturnsResultContentType()
    {
        await _packages.SeedFilesAsync("shelly", SampleFiles);

        var adv = await _client.GetAsync("/packages/shelly.git/info/refs?service=git-upload-pack", TestContext.Current!.Execution.CancellationToken);
        var advBody = Encoding.ASCII.GetString(await adv.Content.ReadAsByteArrayAsync(TestContext.Current!.Execution.CancellationToken));
        var sha = ExtractHeadSha(advBody);
        await Assert.That(sha).IsNotNull();

        var requestBody = EncodePacketLine($"want {sha}\n") + "0000" + EncodePacketLine("done\n");
        using var content = new ByteArrayContent(Encoding.ASCII.GetBytes(requestBody));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-git-upload-pack-request");

        var response = await _client.PostAsync("/packages/shelly.git/git-upload-pack", content, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/x-git-upload-pack-result");
        await Assert.That(response.Headers.CacheControl?.NoCache).IsTrue();

        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current!.Execution.CancellationToken);
        await Assert.That(body.Length > 0).IsTrue();
    }

    [Test]
    public async Task UploadPack_UnknownWant_ReturnsProtocolErrPacket()
    {
        await _packages.SeedFilesAsync("shelly", SampleFiles);

        const string bogus = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef";
        var requestBody = EncodePacketLine($"want {bogus}\n") + "0000" + EncodePacketLine("done\n");
        using var content = new ByteArrayContent(Encoding.ASCII.GetBytes(requestBody));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-git-upload-pack-request");

        var response = await _client.PostAsync("/packages/shelly.git/git-upload-pack", content, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/x-git-upload-pack-result");

        var body = Encoding.ASCII.GetString(await response.Content.ReadAsByteArrayAsync(TestContext.Current!.Execution.CancellationToken));
        await Assert.That(body).IsEqualTo(EncodePacketLine($"ERR upload-pack: not our ref {bogus}"));
    }

    private static string EncodePacketLine(string line)
    {
        var bytes = Encoding.ASCII.GetBytes(line);
        var length = (bytes.Length + 4).ToString("x4", CultureInfo.InvariantCulture);
        return length + line;
    }

    private static string? ExtractHeadSha(string advertisement)
    {
        const string needle = " refs/heads/main";
        var idx = advertisement.IndexOf(needle, StringComparison.Ordinal);
        if (idx < 1) return null;

        var shaStart = idx - 40;
        if (shaStart < 0) return null;

        var sha = advertisement.Substring(shaStart, 40);
        return sha.All(Uri.IsHexDigit) ? sha : null;
    }
}
