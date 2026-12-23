using System.Net;
using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Support;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Endpoints;

public sealed class MutationsEndpointsTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly SecurityTestFactory _factory;

    public MutationsEndpointsTests()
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

    private async Task SeedPackageAsync(string name = "pkg")
    {
        await _factory.Repository.InsertSeedAsync(Doc(name), SeedRevision(name), TestContext.Current!.Execution.CancellationToken);
    }

    [Test]
    public async Task PostV1PackagesNameSeed_MutationsDisabled_Returns403()
    {
        await using var disabled = new SecurityTestFactory { MutationsEnabled = false };
        using var client = disabled.CreateClient();

        var response = await client.PostAsync("/v1/packages/no-such-package/seed", null, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task PostV1PackagesNameSecurityRescan_MutationsDisabled_Returns403()
    {
        await using var disabled = new SecurityTestFactory { MutationsEnabled = false };
        using var client = disabled.CreateClient();

        // The mutation gate takes precedence over package lookup.
        var response = await client.PostAsync("/v1/packages/no-such-package/security/rescan", null, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task DeleteV1PackagesName_MutationsDisabled_Returns403()
    {
        await using var disabled = new SecurityTestFactory { MutationsEnabled = false };
        using var client = disabled.CreateClient();

        await disabled.Repository.InsertSeedAsync(Doc("pkg"), SeedRevision("pkg"), TestContext.Current!.Execution.CancellationToken);

        var response = await client.DeleteAsync("/v1/packages/pkg", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        // The gate runs before repo.DeleteAsync, so the package is not removed.
        var repo = await disabled.Repository.GetHeadAsync("pkg", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(repo).IsNotNull();
    }

    [Test]
    public async Task PostV1PackagesNameSecurityRescan_MutationsEnabled_QueuesHeadPending()
    {
        await SeedPackageAsync();

        var response = await _client.PostAsync("/v1/packages/pkg/security/rescan", null, TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
            await Assert.That(response.Headers.Location?.OriginalString).IsEqualTo("/v1/packages/pkg/security?revision=rev-1");
        }

        var scan = await _factory.SecurityRepository.GetHeadAsync("pkg", TestContext.Current!.Execution.CancellationToken);
        await Assert.That(scan).IsNotNull();
        await Assert.That(scan.Status).IsEqualTo(SecurityStatus.Pending);
        await Assert.That(scan.RevisionId).IsEqualTo("rev-1");
    }
}
