using System.Net;
using System.Text.RegularExpressions;
using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Support;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Tests.Ui;

public sealed partial class UiPagesTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly SecurityTestFactory _factory;

    public UiPagesTests()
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

    private async Task SeedAsync(string name, SecurityStatus status, params SecurityFinding[] findings)
    {
        await _factory.Repository.InsertSeedAsync(Doc(name), SeedRevision(name), TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.ScanRevisionAsync(name, "rev-1", status, findings);
    }

    /// <summary>
    ///     Seeds two revisions with distinct PKGBUILD content so pinned views are distinguishable,
    /// completing each revision's scan with the given status (mirrors the append-then-promote flow).
    /// </summary>
    private async Task SeedTwoRevisionsAsync(
        string name,
        SecurityStatus oldStatus,
        SecurityStatus headStatus,
        IReadOnlyList<SecurityFinding>? oldFindings = null)
    {
        await _factory.Repository.InsertSeedAsync(
            Doc(name),
            RevisionContent(name, "rev-1", "seeded from AUR", "pkgname=old\n"),
            TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.ScanRevisionAsync(
            name, "rev-1", oldStatus, findings: oldFindings?.ToArray() ?? []);

        await _factory.Repository.AppendRevisionAsync(
            name,
            RevisionContent(name, "rev-2", "sync from upstream", "pkgname=new\n"),
            maxRevisions: 10,
            ct: TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.PromoteHeadAsync(name, "rev-2", TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.ScanRevisionAsync(name, "rev-2", headStatus);
    }

    private static PackageRevisionContentDocument RevisionContent(
        string name, string sha, string message, string pkgbuild)
    {
        return new PackageRevisionContentDocument
        {
            Id = PackageSchema.RevisionDocumentId(name, sha),
            PackageName = name,
            RevisionId = sha,
            CreatedAt = DateTimeOffset.UtcNow,
            Author = "test",
            Message = message,
            Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
            {
                ["PKGBUILD"] = PackageFileFactory.FromText(pkgbuild),
                [".SRCINFO"] = PackageFileFactory.FromText("pkgname = test\n", size: 15)
            }
        };
    }

    [Test]
    public async Task RootPage_RendersCatalogWithPackages()
    {
        var response = await _client.GetAsync("/", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("text/html");
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("3 packages");
            await Assert.That(body).Contains("href=\"/package/portable-kit\"");
            await Assert.That(body).Contains("shelly-bin");
            await Assert.That(body).Contains("portable-pro");
            await Assert.That(body).Contains("type=\"submit\"");
            await Assert.That(body).Contains(">Search</button>");
        }
    }

    [Test]
    public async Task RootPage_SearchFormCannotNavigateNatively()
    {
        var body = await (await _client.GetAsync("/", TestContext.Current!.Execution.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        // @onsubmit:preventDefault is a marker only the circuit honors, so until the WebSocket
        // connects Enter submits the form for real and the browser cannot be stopped from
        // navigating. A GET submission replaces the whole query string, so target the current
        // document (action="", which Blazor would otherwise render as action="/") and carry the
        // query in the parameter the page binds ([SupplyParameterFromQuery(Name = "q")]), so the
        // early submit runs a search instead of resetting to an empty catalog.
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("<form class=\"flex min-w-0 gap-2 w-full lg:flex-1 lg:max-w-135\" action=\"\"");
            var formStart = body.IndexOf("<form", StringComparison.Ordinal);
            var form = body[formStart..body.IndexOf("</form>", StringComparison.Ordinal)];
            await Assert.That(form).Contains("name=\"q\"");
            // The embedded reset control has to stay type="button", and Search has to remain the
            // form's only submit control, or clicking it would navigate for real as well.
            await Assert.That(form).Contains("<button type=\"button\"");
            await Assert.That(form.Split("type=\"submit\"").Length).IsEqualTo(2);
        }
    }

    [Test]
    public async Task RootPage_RendersPaginationFooter()
    {
        var body = await (await _client.GetAsync("/", TestContext.Current!.Execution.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(body).Contains("Page 1 of 1");
        await Assert.That(body).Contains("showing 1-3 of 3");
        await Assert.That(body).Contains("aria-label=\"Pagination\"");
        // A single-page result disables both pagination buttons in the prerendered HTML.
        await Assert.That(body).Contains("<button type=\"button\" class=\"btn\" disabled");
        // The page-number strip marks the active page for assistive tech.
        await Assert.That(body).Contains("aria-current=\"page\"");
    }

    [Test]
    public async Task RootPage_RendersLicenseAttribution()
    {
        var body = await (await _client.GetAsync("/", TestContext.Current!.Execution.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        var footerStart = body.IndexOf("<footer", StringComparison.Ordinal);
        var footerEnd = body.IndexOf("</footer>", StringComparison.Ordinal);
        await Assert.That(footerStart >= 0 && footerEnd > footerStart).IsTrue();
        var footer = body[footerStart..footerEnd];

        using (Assert.Multiple())
        {
            await Assert.That(footer).Contains("Atoll by");
            await Assert.That(footer).Contains("Seafoam Labs</a>");
            await Assert.That(footer).Contains("© 2026");
            await Assert.That(footer).Contains("GPL-3.0");
            await Assert.That(footer).Contains("no warranty");
            await Assert.That(footer).Contains("https://github.com/Seafoam-Labs/Atoll");
            await Assert.That(footer).Contains("https://www.patreon.com/cw/SeafoamLabs");
        }
    }

    [Test]
    public async Task RootPage_RanksWithBestMatchByDefault()
    {
        var body = await GetBodyAsync("/?q=portable");

        // portable-pro matches provides exactly; portable-kit only starts with the term.
        await Assert.That(body.IndexOf("href=\"/package/portable-pro\"", StringComparison.Ordinal)
            < body.IndexOf("href=\"/package/portable-kit\"", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task RootPage_ExplicitLegacyModeKeepsNameOrder()
    {
        var body = await GetBodyAsync("/?q=portable&mode=name");

        await Assert.That(body.IndexOf("href=\"/package/portable-kit\"", StringComparison.Ordinal)
            < body.IndexOf("href=\"/package/portable-pro\"", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task RootPage_ShowsSortArrowsOnlyForNonRankedOrders()
    {
        var ranked = await GetBodyAsync("/?q=portable");
        var blank = await GetBodyAsync("/");
        var explicitName = await GetBodyAsync("/?q=portable&sort=name-asc");

        using (Assert.Multiple())
        {
            // The ranked order is not a column sort, so no header carries an arrow.
            await Assert.That(ranked).DoesNotContain("class=\"arrow\"");
            // A blank query lists everything in name order, so the Name header keeps its arrow.
            await Assert.That(blank).Contains("class=\"arrow\"");
            // An explicit sort still wins over the ranked default.
            await Assert.That(explicitName).Contains("class=\"arrow\"");
        }
    }

    [Test]
    public async Task RootPage_ShowsEmptyStateForUnmatchedRankedQuery()
    {
        var body = await GetBodyAsync("/?q=brwose");

        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("0 packages");
            await Assert.That(body).Contains("No packages found");
        }
    }

    [Test]
    public async Task RootPage_OffersBestMatchMode()
    {
        var body = await GetBodyAsync("/");

        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("value=\"Relevance\"");
            await Assert.That(body).Contains("Best match");
            // The legacy matchers stay selectable as explicit modes.
            await Assert.That(body).Contains("value=\"Name\"");
            await Assert.That(body).Contains("value=\"Words\"");
            await Assert.That(body).Contains("value=\"Provides\"");
        }
    }

    [Test]
    public async Task RootPage_CompressesResponseWithGzip()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.AcceptEncoding.ParseAdd("gzip");

        using var response = await _client.SendAsync(request, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentEncoding).Contains("gzip");
    }

    [Test]
    public async Task RootPage_CompressesResponseWithBrotli()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.AcceptEncoding.ParseAdd("br");

        using var response = await _client.SendAsync(request, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentEncoding).Contains("br");
    }

    [Test]
    public async Task RootPage_CompressesResponseOverForwardedHttps()
    {
        // The deployed proxy terminates TLS and forwards the https scheme, so the app observes
        // HTTPS on every request and the framework's EnableForHttps default would silently
        // disable compression there.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.AcceptEncoding.ParseAdd("br");
        request.Headers.Add("X-Forwarded-Proto", "https");

        using var response = await _client.SendAsync(request, TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentEncoding).Contains("br");
    }

    [Test]
    public async Task RootPage_DecoratesRowsWithBadges()
    {
        await SeedAsync("shelly-bin", SecurityStatus.Verified);
        await SeedAsync("portable-pro", SecurityStatus.Flagged);

        var body = await (await _client.GetAsync("/", TestContext.Current!.Execution.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            // Unseeded catalog rows are index-only.
            await Assert.That(body).Contains("badge-pending");
            await Assert.That(body).Contains("Index-only");
            // A non-verified head status is surfaced; a verified seeded row stays clean.
            await Assert.That(body).Contains("badge-flagged");
            await Assert.That(body).DoesNotContain("badge-verified");
        }
    }

    [Test]
    public async Task RootPage_BadgesOrphanedPackages()
    {
        var body = await GetBodyAsync("/");

        // shelly-bin has a maintainer in the sample corpus; portable-kit and portable-pro do not.
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains(">orphan</span>");
            await Assert.That(body.Split(">orphan</span>").Length).IsEqualTo(3);
            await Assert.That(body).DoesNotContain("maintained by alice");
        }
    }

    [Test]
    public async Task PackageDetails_RendersMetadataForKnownUnseededPackage()
    {
        var response = await _client.GetAsync("/package/portable-kit", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Handheld gaming toolkit 1337 i3");
            await Assert.That(body).Contains("Metadata");
            await Assert.That(body).Contains("not seeded yet");
            await Assert.That(body).Contains("Seed from AUR");
            await Assert.That(body).Contains("<dt>Maintainer</dt><dd>Orphan</dd>");
            await Assert.That(body).Contains(">orphan</span>");
        }
    }

    [Test]
    public async Task PackageDetails_RendersMaintainerInsteadOfOrphanBadge()
    {
        var body = await (await _client.GetAsync("/package/shelly-bin", TestContext.Current!.Execution.CancellationToken))
            .Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("<dt>Maintainer</dt><dd>alice</dd>");
            await Assert.That(body).Contains("maintained by alice");
            await Assert.That(body).DoesNotContain(">orphan</span>");
        }
    }

    [Test]
    public async Task PackageDetails_HidesSeedButtonWhenMutationsDisabled()
    {
        await using var disabled = new SecurityTestFactory { MutationsEnabled = false };
        using var client = disabled.CreateClient();

        var response = await client.GetAsync("/package/portable-kit", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).DoesNotContain("Seed from AUR");
        // The read-only AUR link remains available.
        await Assert.That(body).Contains("href=\"https://aur.archlinux.org/packages/portable-kit\"");
    }

    [Test]
    public async Task PackageDetails_HidesRescanButtonWhenMutationsDisabled()
    {
        await using var disabled = new SecurityTestFactory { MutationsEnabled = false };
        using var client = disabled.CreateClient();

        await disabled.Repository.InsertSeedAsync(Doc("shelly-bin"), SeedRevision("shelly-bin"), TestContext.Current!.Execution.CancellationToken);
        await disabled.SecurityRepository.ScanRevisionAsync("shelly-bin", "rev-1", SecurityStatus.Verified);

        var response = await client.GetAsync("/package/shelly-bin", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).Contains("badge-seeded");
        await Assert.That(body).DoesNotContain("Rescan");
        // Content is still served when verified; only the mutation button is hidden.
        await Assert.That(body).Contains("git clone");
    }

    [Test]
    public async Task PackageDetails_RendersCloneBlockAndFindingsWhenSeededAndVerified()
    {
        var findings = new[]
        {
            new SecurityFinding(
                "long-line", FindingSeverity.Medium, "line longer than 4096 characters", "", "PKGBUILD")
        };
        await SeedAsync("shelly-bin", SecurityStatus.Verified, findings);

        var response = await _client.GetAsync("/package/shelly-bin", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("shelly install aur shelly-bin --aur-url http://localhost:5290");
            await Assert.That(body).Contains("git clone http://localhost:5290/packages/shelly-bin.git");
            await Assert.That(body).Contains("https://www.seafoam-labs.org/shelly-alpm/docs/config/");
            await Assert.That(body).Contains("badge-verified");
            await Assert.That(body).Contains("long-line");
            await Assert.That(body).Contains("Rescan");
        }
    }

    [Test]
    public async Task PackageDetails_RendersCustomExternalBaseUrlInCloneBlock()
    {
        await using var factory = new SecurityTestFactory { ExternalBaseUrl = "https://atoll.example.com" };
        using var client = factory.CreateClient();
        await factory.Repository.InsertSeedAsync(Doc("shelly-bin"), SeedRevision("shelly-bin"), TestContext.Current!.Execution.CancellationToken);
        await factory.SecurityRepository.ScanRevisionAsync("shelly-bin", "rev-1", SecurityStatus.Verified);

        var response = await client.GetAsync("/package/shelly-bin", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("shelly install aur shelly-bin --aur-url https://atoll.example.com");
            await Assert.That(body).Contains("git clone https://atoll.example.com/packages/shelly-bin.git");
        }
    }

    [Test]
    public async Task PackageDetails_TrimsTrailingSlashFromExternalBaseUrlInCloneBlock()
    {
        await using var factory = new SecurityTestFactory { ExternalBaseUrl = "https://atoll.example.com/" };
        using var client = factory.CreateClient();
        await factory.Repository.InsertSeedAsync(Doc("shelly-bin"), SeedRevision("shelly-bin"), TestContext.Current!.Execution.CancellationToken);
        await factory.SecurityRepository.ScanRevisionAsync("shelly-bin", "rev-1", SecurityStatus.Verified);

        var response = await client.GetAsync("/package/shelly-bin", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("shelly install aur shelly-bin --aur-url https://atoll.example.com");
            await Assert.That(body).Contains("git clone https://atoll.example.com/packages/shelly-bin.git");
            await Assert.That(body).DoesNotContain("//packages");
        }
    }

    [Test]
    public async Task PackageDetails_RendersBlockedBannerWhenFlagged()
    {
        await SeedAsync("shelly-bin", SecurityStatus.Flagged);

        var response = await _client.GetAsync("/package/shelly-bin", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Flagged");
            await Assert.That(body).Contains("gated");
            await Assert.That(body).DoesNotContain("/packages/shelly-bin.git");
            await Assert.That(body).DoesNotContain("shelly install aur");
        }
    }

    [Test]
    public async Task PackageDetails_UnknownPackage_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/package/no-such-package", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task NotFoundPage_UnknownRoute_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/some/unknown/route", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task PackageDetails_RendersTabLinks()
    {
        var response = await _client.GetAsync("/package/portable-kit", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("href=\"/package/portable-kit/revisions\"");
            await Assert.That(body).Contains("href=\"/package/portable-kit/files\"");
            await Assert.That(body).Contains("tab-count");
        }
    }

    [Test]
    public async Task RevisionsTab_RendersHistoryRowsWithBadges()
    {
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Flagged, SecurityStatus.Verified);

        var response = await _client.GetAsync("/package/shelly-bin/revisions", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("rev-list");
            await Assert.That(body).Contains("sync from upstream");
            await Assert.That(body).Contains(">seed</p>");
            await Assert.That(body).Contains("badge-verified");
            await Assert.That(body).Contains("badge-flagged");
            await Assert.That(body).Contains(">head</span>");
            await Assert.That(body).Contains("href=\"/package/shelly-bin?rev=rev-1\"");
            await Assert.That(body).Contains("href=\"/package/shelly-bin/files?rev=rev-2\"");
        }
    }

    [Test]
    public async Task RevisionsTab_ShowsUnseededStateForIndexOnlyPackage()
    {
        var response = await _client.GetAsync("/package/portable-kit/revisions", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).Contains("not seeded");
    }

    [Test]
    public async Task FilesTab_ShowsWarningBannerAndFilesForFlaggedRevision()
    {
        await SeedAsync("shelly-bin", SecurityStatus.Flagged);

        var response = await _client.GetAsync("/package/shelly-bin/files", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Flagged");
            await Assert.That(body).Contains("remain blocked");
            await Assert.That(body).Contains("file-tree");
            await Assert.That(body).Contains("PKGBUILD");
        }
    }

    [Test]
    public async Task FilesTab_RendersTreeAndKeepsSelectionInUrl()
    {
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Verified, SecurityStatus.Verified);

        var response = await _client.GetAsync("/package/shelly-bin/files", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("file-tree");
            await Assert.That(body).Contains("rev=rev-2&amp;path=PKGBUILD");
            await Assert.That(body).Contains("rev=rev-2&amp;path=.SRCINFO");
            // Directory-free sample keeps the root order ordinal: .SRCINFO before PKGBUILD.
            await Assert.That(body.IndexOf("path=.SRCINFO", StringComparison.Ordinal)
                < body.IndexOf("path=PKGBUILD", StringComparison.Ordinal)).IsTrue();
            await Assert.That(body).Contains("Pick a file to preview");
        }
    }

    [Test]
    public async Task FilesTab_RendersSelectedFileContent()
    {
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Verified, SecurityStatus.Verified);

        var head = await _client.GetAsync("/package/shelly-bin/files?path=PKGBUILD", TestContext.Current!.Execution.CancellationToken);
        var headBody = await head.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(headBody).Contains("code-view");
            await Assert.That(headBody).Contains("language-pkgbuild");
            await Assert.That(headBody).Contains("pkgname=new");
            await Assert.That(headBody).Contains("PKGBUILD");
        }

        var pinned = await _client.GetAsync("/package/shelly-bin/files?rev=rev-1&path=PKGBUILD", TestContext.Current!.Execution.CancellationToken);
        var pinnedBody = await pinned.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(pinned.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(pinnedBody).Contains("pkgname=old");
    }

    [Test]
    public async Task FilesTab_InvalidUtf8File_RendersBinaryPlaceholder()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];
        await _factory.Repository.InsertSeedAsync(
            Doc("shelly-bin"),
            new PackageRevisionContentDocument
            {
                Id = PackageSchema.RevisionDocumentId("shelly-bin", "rev-1"),
                PackageName = "shelly-bin",
                RevisionId = "rev-1",
                CreatedAt = DateTimeOffset.UtcNow,
                Author = "test",
                Message = "seed",
                Files = new Dictionary<string, PackageFile>(StringComparer.Ordinal)
                {
                    ["PKGBUILD"] = PackageFileFactory.FromText("pkgname=test\n", size: 12),
                    ["icon64.png"] = PackageFileFactory.FromBytes(png)
                }
            },
            TestContext.Current!.Execution.CancellationToken);
        await _factory.SecurityRepository.ScanRevisionAsync(
            "shelly-bin", "rev-1", SecurityStatus.Verified);

        var response = await _client.GetAsync(
            "/package/shelly-bin/files?path=icon64.png", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Binary file");
            await Assert.That(body).Contains("is not previewed");
            await Assert.That(body).DoesNotContain("code-view");
        }
    }

    [Test]
    public async Task FilesTab_FallsBackToHeadForUnknownRevision()
    {
        await SeedAsync("shelly-bin", SecurityStatus.Verified);

        var response = await _client.GetAsync("/package/shelly-bin/files?rev=garbage", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Revision not found");
            await Assert.That(body).Contains("PKGBUILD");
        }
    }

    [Test]
    public async Task FilesTab_MarksMissingPathAsNotFound()
    {
        await SeedAsync("shelly-bin", SecurityStatus.Verified);

        var response = await _client.GetAsync("/package/shelly-bin/files?path=nope.txt", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).Contains("File not found");
    }

    [Test]
    public async Task PackageOverview_PinsToRevisionAndShowsItsScan()
    {
        var findings = new[]
        {
            new SecurityFinding("evil-curl", FindingSeverity.High, "pipes curl into sh", "", "PKGBUILD")
        };
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Flagged, SecurityStatus.Verified, findings);

        var response = await _client.GetAsync("/package/shelly-bin?rev=rev-1", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            // Head is verified, so the page renders; the pinned revision's own scan and findings show instead.
            await Assert.That(body).Contains("evil-curl");
            await Assert.That(body).Contains("(not head)");
            await Assert.That(body).Contains("Revision findings");
            await Assert.That(body).Contains("href=\"/package/shelly-bin/files?rev=rev-1\"");
            await Assert.That(body).Contains("back to head");
        }
    }

    [Test]
    public async Task PackageOverview_FallsBackToHeadForUnknownRevision()
    {
        await SeedAsync("shelly-bin", SecurityStatus.Verified);

        var response = await _client.GetAsync("/package/shelly-bin?rev=garbage", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("Revision not found");
            await Assert.That(body).Contains("Metadata");
        }
    }

    [Test]
    public async Task PackageDetails_UnknownPackageOnPhase2Tabs_ReturnsNotFound()
    {
        var revisions = await _client.GetAsync("/package/no-such-package/revisions", TestContext.Current!.Execution.CancellationToken);
        var files = await _client.GetAsync("/package/no-such-package/files", TestContext.Current!.Execution.CancellationToken);
        var diff = await _client.GetAsync("/package/no-such-package/diff", TestContext.Current!.Execution.CancellationToken);

        await Assert.That(revisions.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(files.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(diff.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task DiffTab_ShowsSameRevisionForIdenticalRange()
    {
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Verified, SecurityStatus.Verified);

        var response = await _client.GetAsync(
            "/package/shelly-bin/diff?from=rev-1&to=rev-1", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("These are the same revision");
            // Short-circuited before the differ, so no code block is rendered at all.
            await Assert.That(body).DoesNotContain("language-diff");
        }
    }

    [Test]
    public async Task DiffTab_ShowsUnseededStateForIndexOnlyPackage()
    {
        var response = await _client.GetAsync("/package/portable-kit/diff", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).Contains("not seeded");
    }

    [Test]
    public async Task DiffTab_FallsBackToHeadForUnknownRevision()
    {
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Verified, SecurityStatus.Verified);

        var unknownBase = await GetBodyAsync("/package/shelly-bin/diff?from=garbage&to=rev-2");
        var unknownTarget = await GetBodyAsync("/package/shelly-bin/diff?from=rev-1&to=nonsense");

        using (Assert.Multiple())
        {
            await Assert.That(unknownBase).Contains("Revision not found");
            // The banner names the side that did not resolve, not whichever query value happens to be set.
            await Assert.That(unknownBase).Contains("no revision <code>garbage</code>");
            await Assert.That(unknownTarget).Contains("no revision <code>nonsense</code>");
        }
    }

    [Test]
    public async Task RevisionsTab_LinksEachRowToItsDiff()
    {
        await SeedTwoRevisionsAsync("shelly-bin", SecurityStatus.Verified, SecurityStatus.Verified);

        var response = await _client.GetAsync("/package/shelly-bin/revisions", TestContext.Current!.Execution.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        // A single click compares a revision against the one before it, like cgit's commit view.
        await Assert.That(body).Contains("href=\"/package/shelly-bin/diff?to=rev-2\"");
        await Assert.That(body).Contains("href=\"/package/shelly-bin/diff?to=rev-1\"");
        // The hint names the base the link resolves to, not the row's own SHA.
        await Assert.That(body).Contains("against the previous revision at rev-1");
        await Assert.That(body).Contains("the oldest stored revision, so every file reads as added");
    }

    private async Task<string> GetBodyAsync(string path)
    {
        var response = await _client.GetAsync(path, TestContext.Current!.Execution.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);
    }

    [Test]
    [Arguments("/", "Packages - Atoll")]
    [Arguments("/status", "Status - Atoll")]
    [Arguments("/package/shelly-bin", "shelly-bin - Atoll")]
    [Arguments("/package/shelly-bin/files", "Files - shelly-bin - Atoll")]
    [Arguments("/package/shelly-bin/revisions", "Revisions - shelly-bin - Atoll")]
    [Arguments("/package/shelly-bin/diff", "Diff - shelly-bin - Atoll")]
    [Arguments("/not-found", "Not found - Atoll")]
    [Arguments("/some/unknown/route", "Not found - Atoll")]
    [Arguments("/package/no-such-package", "Not found - Atoll")]
    public async Task EveryRoute_ServesExactlyOneTitle(string path, string expectedTitle)
    {
        var body = await GetBodyAsync(path);

        using (Assert.Multiple())
        {
            await Assert.That(TitleTag.Matches(body)).HasSingleItem();
            await Assert.That(body).Contains(expectedTitle);
        }
    }

    [Test]
    [Arguments("/", "self-hosted Arch User Repository (AUR) mirror")]
    [Arguments("/status", "Live status of the Atoll AUR mirror")]
    [Arguments("/package/shelly-bin", "Shelly: A Modern Arch Package Manager (prebuilt binary)")]
    [Arguments("/package/shelly-bin/files", "Shelly: A Modern Arch Package Manager (prebuilt binary)")]
    [Arguments("/package/shelly-bin/revisions", "Shelly: A Modern Arch Package Manager (prebuilt binary)")]
    [Arguments("/package/shelly-bin/diff", "Shelly: A Modern Arch Package Manager (prebuilt binary)")]
    [Arguments("/not-found", "Nothing lives at this address")]
    public async Task EveryRoute_ServesAMetaDescription(string path, string expectedDescription)
    {
        var body = await GetBodyAsync(path);

        using (Assert.Multiple())
        {
            await Assert.That(body).Contains("name=\"description\"");
            await Assert.That(body).Contains(expectedDescription);
        }
    }

    [Test]
    public async Task PackagePages_ServeOpenGraphAndCanonicalFromExternalBaseUrl()
    {
        await using var factory = new SecurityTestFactory { ExternalBaseUrl = "https://atoll.example.com/" };
        using var client = factory.CreateClient();

        var routes = new[]
        {
            "/package/shelly-bin",
            "/package/shelly-bin/files",
            "/package/shelly-bin/revisions",
            "/package/shelly-bin/diff"
        };
        foreach (var path in routes)
        {
            var response = await client.GetAsync(path, TestContext.Current!.Execution.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current!.Execution.CancellationToken);

            var canonical = $"https://atoll.example.com{path}";
            using (Assert.Multiple())
            {
                await Assert.That(body).Contains("property=\"og:title\"");
                await Assert.That(body).Contains("property=\"og:description\"");
                await Assert.That(body).Contains($"property=\"og:url\" content=\"{canonical}\"");
                await Assert.That(body).Contains($"rel=\"canonical\" href=\"{canonical}\"");
            }
        }
    }

    [GeneratedRegex("<title>", RegexOptions.None, 250)]
    private static partial Regex TitleTag { get; }
}
