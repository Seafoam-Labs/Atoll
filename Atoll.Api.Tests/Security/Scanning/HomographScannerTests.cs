using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Scanning;

namespace Atoll.Api.Tests.Security.Scanning;

public class HomographScannerTests
{
    private static List<SecurityFinding> Scan(string content, string path = "PKGBUILD")
    {
        return [.. HomographScanner.Scan(content, path)];
    }

    private static async Task<SecurityFinding> SingleFindingAsync(string content)
    {
        return await Assert.That(Scan(content)).HasSingleItem();
    }

    // ===== scope: fields and value extraction =====

    [Test]
    [Arguments("pkgname=foo\n")]
    [Arguments("pkgver=1.0\n")]
    [Arguments("pkgdesc=A perfectly ASCII description\n")]
    // comment lines are ignored
    [Arguments("# pkgname=evil\u0430\n")]
    // only assignments at line start match
    [Arguments("echo pkgname=evil\u0430\n")]
    // field names match exactly, not as suffixes
    [Arguments("mypkgname=evil\u0430\n")]
    // space before '=' is not a valid assignment
    [Arguments("pkgname = evil\u0430\n")]
    public async Task Scan_NonFieldAndAsciiLines_NotFlagged(string content)
    {
        await Assert.That(Scan(content)).IsEmpty();
    }

    [Test]
    // pkgname scalar
    [Arguments("pkgname=ev\u0430il")]
    // pkgname array
    [Arguments("pkgname=('ev\u0430il')")]
    // depends array
    [Arguments("depends=('ev\u0430il')")]
    // makedepends array
    [Arguments("makedepends=('ev\u0430il')")]
    // url scalar
    [Arguments("url=\"https://g\u0456thub.com/x\"")]
    // source array
    [Arguments("source=(\"https://g\u0456thub.com/x.tar.gz\")")]
    public async Task Scan_EveryCheckedField_FlagsHomograph(string content)
    {
        var finding = await Assert.That(Scan(content)).HasSingleItem();
        await Assert.That(finding.RuleId).IsEqualTo("homograph");
    }

    [Test]
    public async Task Scan_IndentedAssignmentInsidePackageFunction_Checked()
    {
        var findings = Scan("package() {\n  depends=('pacman' 'ev\u0430il')\n}\n");

        var finding = await Assert.That(findings).HasSingleItem();
        await Assert.That(finding.File).IsEqualTo("PKGBUILD");
    }

    [Test]
    public async Task Scan_NonAsciiInTrailingComment_NotFlagged()
    {
        var findings = Scan("source=(\"https://example.com/x.tar.gz\") # 中文说明，构建时需要网络\n");

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task Scan_NonAsciiAfterClosingQuote_NotFlagged()
    {
        var findings = Scan("url=\"https://example.com\" # комментарий\n");

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task Scan_QuotedAndUnquotedValue_SameFinding()
    {
        // The edge quotes themselves are ASCII; only the value content matters.
        var single = Scan("url='https://g\u0456thub.com/x'");
        var unquoted = Scan("url=https://g\u0456thub.com/x");

        var singleFinding = await Assert.That(single).HasSingleItem();
        var unquotedFinding = await Assert.That(unquoted).HasSingleItem();
        await Assert.That(singleFinding.Message).IsEqualTo(unquotedFinding.Message);
    }

    [Test]
    public async Task Scan_EachArrayElement_CheckedForHomograph()
    {
        var findings = Scan("depends=('ok' '\u0430bc' 'def\u0435')");

        var finding = await Assert.That(findings).HasSingleItem();
        await Assert.That(finding.Message).Contains("[U+0430]bc");
        await Assert.That(finding.Message).Contains("def[U+0435]");
    }

    [Test]
    public async Task Scan_ArrayElementWithSpaces_KeptAsSingleValue()
    {
        var findings = Scan("source=('local file with \u0430 spaces.tar.gz')");

        var finding = await Assert.That(findings).HasSingleItem();
        await Assert.That(finding.Message).Contains("local file with [U+0430] spaces.tar.gz");
    }

    [Test]
    public async Task Scan_HomographFinding_CarriesRuleSeveritySnippetAndFile()
    {
        var finding = await SingleFindingAsync("url=\"https://g\u0456thub.com/x\"");

        await Assert.That(finding.RuleId).IsEqualTo("homograph");
        await Assert.That(finding.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Snippet).IsEqualTo("url=\"https://g\u0456thub.com/x\"");
        await Assert.That(finding.File).IsEqualTo("PKGBUILD");
    }

    // ===== check 1: hidden / invisible characters =====

    [Test]
    // zero-width space
    [Arguments("url=\"https://example.com/\u200Bx\"")]
    // bidi override
    [Arguments("url=\"https://example.com/\u202Ex\"")]
    // zero-width non-joiner
    [Arguments("depends=('a\u200Cb')")]
    public async Task Scan_ZeroWidthAndBidiCharacters_Flagged(string content)
    {
        var finding = await SingleFindingAsync(content);
        await Assert.That(finding.Message).Contains("hidden or invisible character");
    }

    [Test]
    public async Task Scan_CombiningMarkPrependedToUrlScheme_Flagged()
    {
        // The live corpus false negative: U+0670 (Arabic superscript alef) prepended to
        // the scheme in poweriso-gui. NFC normalization cannot compose it away.
        var finding = await SingleFindingAsync("url=\"\u0670http://www.poweriso.com/download.htm\"");

        await Assert.That(finding.Message).Contains("U+0670");
        await Assert.That(finding.Message).Contains("hidden or invisible character");
    }

    [Test]
    public async Task Scan_HiddenCharacter_MessageNamesCodePoint()
    {
        var finding = await SingleFindingAsync("url=\"https://example.com/\u200Bx\"");

        await Assert.That(finding.Message).Contains("U+200B");
    }

    [Test]
    public async Task Scan_HiddenCharacterAlongsideMixedScript_ReportsHiddenFirst()
    {
        // The value also mixes Latin with Cyrillic, but the hidden check fires first.
        var finding = await SingleFindingAsync("url=\"https://\u200Bg\u0456thub.com\"");

        await Assert.That(finding.Message).Contains("hidden or invisible character");
    }

    // ===== check 2: mixed scripts =====

    [Test]
    // Cyrillic i lookalike in host
    [Arguments("url=\"https://g\u0456thub.com/x\"", "Cyrillic")]
    // Greek iota lookalike in host
    [Arguments("url=\"https://g\u03B9thub.com/x\"", "Greek")]
    // Armenian letter in dependency
    [Arguments("depends=('a\u0562c')", "Armenian")]
    public async Task Scan_LatinMixedWithLookalikeScript_Flagged(string content, string scriptName)
    {
        var finding = await SingleFindingAsync(content);

        await Assert.That(finding.Message).Contains("mixes Latin with");
        await Assert.That(finding.Message).Contains(scriptName);
    }

    [Test]
    // CJK and Hangul cannot spoof ASCII
    [Arguments("source=(\"https://开发자양반.info/x.tar.gz\")")]
    // pure CJK IDN without Latin
    [Arguments("source=(\"https://例え.测试/ファイル\")")]
    // pure Cyrillic without Latin is not mixed
    [Arguments("pkgname='\u0430\u0431\u0432'")]
    public async Task Scan_CjkHangulAndSingleScriptValues_NotFlagged(string content)
    {
        await Assert.That(Scan(content)).IsEmpty();
    }

    [Test]
    public async Task Scan_GreekIdn_FlaggedAsAcceptedMixedScript()
    {
        // The corpus pre-flight identified this legitimate IDN (xcursor-plan9) as the one
        // accepted mixed-script detection: Greek is an ASCII-lookalike-prone script.
        var finding = await SingleFindingAsync("url=\"https://\u03C0.duncano.de/x\"");

        await Assert.That(finding.Message).Contains("mixes Latin with");
        await Assert.That(finding.Message).Contains("Greek");
    }

    // ===== check 3: fullwidth characters =====

    [Test]
    // fullwidth lowercase e
    [Arguments("url=\"https://\uFF45xample.com/x\"")]
    // fullwidth a at value start
    [Arguments("pkgname=\uFF41bc")]
    // fullwidth uppercase A
    [Arguments("depends=('\uFF21BC')")]
    public async Task Scan_FullwidthAsciiLookalikes_Flagged(string content)
    {
        var finding = await SingleFindingAsync(content);
        await Assert.That(finding.Message).Contains("fullwidth");
    }

    [Test]
    // U+FF5F is just above the fullwidth ASCII range
    [Arguments("url=\"https://example.com/\uFF5Fx\"")]
    // U+FF00 is just below the fullwidth ASCII range
    [Arguments("url=\"https://example.com/\uFF00x\"")]
    public async Task Scan_CharactersOutsideFullwidthRange_NotFlagged(string content)
    {
        // Neither value matches any check: not hidden, not mixed with lookalike scripts,
        // not fullwidth, and the skeleton is unchanged.
        await Assert.That(Scan(content)).IsEmpty();
    }

    // ===== check 4: confusable skeleton =====

    // The mixed-script check fires first whenever Latin is present, so the skeleton check
    // is only reached by values without Latin letters - single-script confusable strings
    // that fold to pure ASCII.
    [Test]
    // pure Cyrillic confusables in dependency
    [Arguments("depends=('\u0430\u0441\u0435')", "ace")]
    // pure Cyrillic package name
    [Arguments("pkgname='\u0441\u043E\u0440'", "cop")]
    // pure Cyrillic confusables in source
    [Arguments("source=('\u0445\u0435\u0445')", "xex")]
    public async Task Scan_ConfusableSkeletonFoldingToAscii_Flagged(string content, string skeleton)
    {
        var finding = await SingleFindingAsync(content);

        await Assert.That(finding.Message).Contains("resemble ASCII");
        await Assert.That(finding.Message).Contains($"skeleton '{skeleton}'");
    }

    [Test]
    // accented Latin is not confusable
    [Arguments("source=(\"https://appli.r\u00E9seau-constellation.ca/x\")")]
    // accented Latin filename
    [Arguments("source=(\"1.6_Versi\u00F3n.tar.gz\")")]
    // accented Latin outside the fields is irrelevant anyway
    [Arguments("pkgdesc=\"Caf\u00E9 tool\u00FCng\"")]
    public async Task Scan_AccentedLatinValues_NotFlagged(string content)
    {
        await Assert.That(Scan(content)).IsEmpty();
    }

    [Test]
    public async Task Scan_SkeletonStayingNonAscii_NotFlagged()
    {
        // CJK is not in the confusables table, so the skeleton equals the value.
        await Assert.That(Scan("source=(\"https://example.com/\u4E2D\u6587.tar.gz\")")).IsEmpty();
    }

    // ===== messages and presentation =====

    [Test]
    public async Task Scan_NonAsciiValue_MessageRendersCodePointEscapes()
    {
        var finding = await SingleFindingAsync("url=\"https://g\u0456thub.com/x\"");

        await Assert.That(finding.Message).Contains("g[U+0456]thub.com");
        await Assert.That(finding.Message).Contains("in url");
    }

    [Test]
    public async Task Scan_IndentedValueWithNonAscii_SnippetStripsIndentation()
    {
        var finding = Scan("  pkgname=ev\u0430il\n")[0];

        await Assert.That(finding.Snippet).IsEqualTo("pkgname=ev\u0430il");
    }
}
