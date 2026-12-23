using Atoll.Api.Services.Security;
using System.Net;
using Atoll.Api.Tests.Support;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Ui;

public sealed class StatusPageTests : IDisposable
{
    private SecurityTestFactory _factory = null!;
    private HttpClient _client = null!;

    public StatusPageTests()
    {
        _factory = new SecurityTestFactory();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static PackageDocument Doc(string name)
    {
        return new PackageDocument
        {
            Id = name,
            PackageName = name,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            HeadRevisionId = "rev-1",
            Revisions =
            [
                new PackageRevisionDocument
                {
                    RevisionId = "rev-1",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Author = "test",
                    Message = "seed"
                }
            ]
        };
    }

    private static PackageRevisionContentDocument SeedRevision(string name)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId(name, "rev-1"),
            PackageName = name,
            RevisionId = "rev-1",
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = "seed",
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test\n", size: 12)
            }
        };
    }

    [Test]
    public async Task StatusPage_RendersOverviewStatsAndWorkerCards()
    {
        await _factory.Repository.InsertSeedAsync(Doc("shelly-bin"), SeedRevision("shelly-bin"), TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.MarkPendingAsync("shelly-bin", "rev-1", true, PkgBuildSecurityScanner.CurrentPolicyVersion, TestContext.Current!.Execution.CancellationToken);
        await _factory.SeedExclusions.RecordDocumentTooLargeAsync("huge-base", ["huge-base"], 20_000_000, TestContext.Current!.Execution.CancellationToken);

        var response = await _client.GetAsync("/status", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/html");
            await Assert.That(body).Contains("Index packages");
            await Assert.That(body).Contains(">3</dd>");
            await Assert.That(body).Contains("Seeded packages");
            await Assert.That(body).Contains(">1</dd>");
            await Assert.That(body).Contains("Pending scans");
            await Assert.That(body).Contains("Excluded package bases");
            await Assert.That(body).Contains("huge-base");
            await Assert.That(body).Contains("Seeding - direct");
            await Assert.That(body).Contains("Cycles started");
            await Assert.That(body).Contains("Package refresh");
            await Assert.That(body).Contains("disabled");
            await Assert.That(body).Contains("Security scanner");
            await Assert.That(body).Contains("cumulative");
            await Assert.That(body).Contains("href=\"/metrics\"");
            await Assert.That(body).Contains("Data assembled");
            await Assert.That(body).Contains("Never");
        }
    }

    [Test]
    public async Task StatusPage_ShowsBypassedBannerWhenSecurityDisabled()
    {
        await _factory.DisposeAsync();
        _client.Dispose();
        _factory = new SecurityTestFactory { SecurityEnabled = false };
        _client = _factory.CreateClient();

        var response = await _client.GetAsync("/status", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Content checks bypassed by configuration");
            // The enabled-mode explanation of the cumulative counters must not render.
            await Assert.That(body).DoesNotContain("cumulative counters since the process started");
        }
    }

    [Test]
    public async Task StatusPage_ShowsNotLoadedYetWithEmptyIndex()
    {
        await _factory.DisposeAsync();
        _client.Dispose();
        _factory = new SecurityTestFactory { LoadSampleIndex = false };
        _client = _factory.CreateClient();

        var response = await _client.GetAsync("/status", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Index packages");
            await Assert.That(body).Contains(">0</dd>");
            await Assert.That(body).Contains("Not loaded yet");
        }
    }

    [Test]
    public async Task StatusPage_HidesGrafanaLinkWhenUnconfigured()
    {
        var response = await _client.GetAsync("/status", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).DoesNotContain("Grafana");
    }

    [Test]
    public async Task StatusPage_ShowsOpenApiLink()
    {
        var response = await _client.GetAsync("/status", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(body).Contains("/scalar");
    }
}
