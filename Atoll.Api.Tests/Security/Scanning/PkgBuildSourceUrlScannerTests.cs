using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Scanning;

namespace Atoll.Api.Tests.Security.Scanning;

public class PkgBuildSourceUrlScannerTests
{
    private static List<SecurityFinding> Scan(string content, string path = "PKGBUILD")
    {
        return [.. PkgBuildSourceUrlScanner.Scan(content, path)];
    }

    private static async Task<SecurityFinding> SingleFindingAsync(string content, string path = "PKGBUILD")
    {
        return await Assert.That(Scan(content, path)).HasSingleItem();
    }

    [Test]
    public async Task Scan_SourceDeclarationBinaryArchiveUrls_FlagsSuspiciousSourceUrl()
    {
        var findings = PkgBuildSourceUrlScanner.Scan(
            "source=(https://payload.exe https://example.com/source.txt)", "PKGBUILD").ToList();

        var finding = await Assert.That(findings).HasSingleItem();
        await Assert.That(finding.RuleId).IsEqualTo("suspicious-source-url");
        await Assert.That(finding.Snippet).Contains("https://payload.exe");
    }

    [Test]
    [Arguments("https://host.zip")]
    [Arguments("https://host.rar")]
    [Arguments("https://host.7z")]
    [Arguments("https://host.tar.gz")]
    [Arguments("https://host.tar.bz2")]
    [Arguments("https://host.tgz")]
    [Arguments("https://host.exe")]
    [Arguments("https://host.msi")]
    [Arguments("https://host.bin")]
    // case-insensitive extension
    [Arguments("https://host.EXE")]
    // plain http
    [Arguments("http://host.zip")]
    public async Task Scan_KnownBinaryArchiveExtensions_FlagsSuspiciousSourceUrl(string url)
    {
        var findings = Scan($"source=({url})");

        var finding = await Assert.That(findings).HasSingleItem();
        await Assert.That(finding.RuleId).IsEqualTo("suspicious-source-url");
    }

    [Test]
    public async Task Scan_MultipleSuspiciousUrlsOnOneLine_EmitsOneFindingPerUrl()
    {
        var findings = Scan("source=(https://a.exe https://b.zip https://c.rar)");

        await Assert.That(findings.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Scan_SuspiciousUrl_ReportsMediumSeverityAndFilePath()
    {
        var finding = await SingleFindingAsync("source=(https://host.exe)", "subdir/PKGBUILD");

        await Assert.That(finding.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.File).IsEqualTo("subdir/PKGBUILD");
        await Assert.That(finding.RuleId).IsEqualTo("suspicious-source-url");
        await Assert.That(finding.Message).Contains("https://host.exe");
    }

    [Test]
    public async Task Scan_IndentedSourceDeclaration_StillMatches()
    {
        // The scanner matches "source=" anywhere, not just at the start - common for indented declarations.
        var findings = Scan("  source=(https://host.exe)");

        await Assert.That(findings).HasSingleItem();
    }

    [Test]
    public async Task Scan_SourceTokenPrefixedByOtherText_StillMatches()
    {
        // e.g. "_source_extra=..." contains "source=" as a substring.
        var findings = Scan("_custom_source=(https://host.exe)");

        await Assert.That(findings).HasSingleItem();
    }

    [Test]
    public async Task Scan_UrlOutsideSourceDeclaration_Ignored()
    {
        var findings = Scan("url=https://example.com/payload.exe");

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task Scan_SuspiciousExtensionOnUrlPath_Ignored()
    {
        // Pitfall guard: the regex only matches when the extension is on the host, never on a URL path.
        // Broadening this breaks the Shelly/Clean end-to-end regression tests.
        var findings = Scan("source=(https://example.com/downloads/payload.exe)");

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task Scan_FilenamePrefixedRedirectUrl_Ignored()
    {
        // Common PKGBUILD pattern: "${name}-${ver}.tar.gz::https://github.com/x/y/archive/v1.0.tar.gz"
        // The URL ends in .tar.gz, but it's on a path - it must not be flagged.
        var findings = Scan("source=(\"${pkgname}-${pkgver}.tar.gz::https://github.com/x/y/archive/v1.0.tar.gz\")");

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task Scan_UrlWithoutSuspiciousExtension_Ignored()
    {
        var findings = Scan("source=(https://example.com)");

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task Scan_MultipleLines_FlagsOnlySourceDeclarations()
    {
        var findings = Scan("source=(https://a.exe)\nurl=https://b.zip\nsource=(https://c.rar)");

        // Only the two source= lines are flagged.
        await Assert.That(findings.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Scan_EmptyContent_ReturnsEmpty()
    {
        await Assert.That(Scan("")).IsEmpty();
    }

    [Test]
    public async Task Scan_TrailingDelimiters_TrimmedBeforeMatching()
    {
        // The url value gets ) ] } , ; trimmed - this should still match the suspicious extension.
        var findings = Scan("source=(https://host.zip)");

        await Assert.That(findings).HasSingleItem();
    }
}
