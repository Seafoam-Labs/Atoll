using System.Text;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Security;
using Atoll.Api.Services.Security.Scanning;

namespace Atoll.Api.Tests.Security.Scanning;

public class LocalSourceBinaryScannerTests
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static SecurityFinding? Scan(byte[] raw, string path)
    {
        return LocalSourceBinaryScanner.Scan(raw, PackageText.DecodeForScanning(raw), path);
    }

    private static LocalSourceBinaryScanner.LocalSourceBinaryScan Classify(byte[] raw, string path)
    {
        return LocalSourceBinaryScanner.Classify(raw, PackageText.DecodeForScanning(raw), path);
    }

    private static SecurityFinding? Scan(string text, string path)
    {
        return Scan(Encoding.UTF8.GetBytes(text), path);
    }

    private static byte[] Utf8(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }

    private static byte[] Elf(string payload = "ELF payload")
    {
        return [0x7F, 0x45, 0x4C, 0x46, .. Utf8(payload)];
    }

    [Test]
    [Arguments("icon.png")]
    [Arguments("archive/name.ico")]
    public async Task Scan_RawPngMagic_MediumRegardlessOfPath(string path)
    {
        // The upstream bytes, not the U+FFFD-shadowed text the old decoder produced.
        byte[] png = [.. PngMagic, .. Utf8("chunkdata")];

        var finding = Scan(png, path);

        await Assert.That(finding).IsNotNull();
        await Assert.That(finding.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.RuleId).IsEqualTo("local-binary");
    }

    [Test]
    public async Task Scan_RawJpegWithJfifAndExifMarkers_Medium()
    {
        byte[] jfif = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. Utf8("JFIF"), 0x00];
        byte[] exif = [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10, .. Utf8("Exif"), 0x00];

        await Assert.That(Scan(jfif, "photo.jpg")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(exif, "photo.jpeg")!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    // GIF87a
    [Arguments("GIF87a")]
    // GIF89a
    [Arguments("GIF89a")]
    // PDF
    [Arguments("%PDF")]
    // OpenType font
    [Arguments("OTTO")]
    // WOFF font
    [Arguments("wOFF")]
    // WOFF2 font
    [Arguments("wOF2")]
    // FastTracker 2 module
    [Arguments("Extended Module: ")]
    // Impulse Tracker module
    [Arguments("IMPM")]
    // Allegro packed datafile
    [Arguments("slh!")]
    public async Task Scan_KnownAsciiMagicWithBinaryTail_Medium(string magic)
    {
        byte[] raw = [.. Utf8(magic), 0x00, 0x00, .. Utf8("binarydata")];

        var finding = Scan(raw, "file.bin");

        await Assert.That(finding).IsNotNull();
        await Assert.That(finding.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_TrueTypeAndIcoMagicWithNulBytes_Medium()
    {
        byte[] ttf = [0x00, 0x01, 0x00, 0x00, 0x00, 0x0C];
        byte[] ico = [0x00, 0x00, 0x01, 0x00, 0x01, 0x00];

        await Assert.That(Scan(ttf, "font.ttf")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(ico, "icon.ico")!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_RawBmpMagic_Medium()
    {
        byte[] bmp = [0x42, 0x4D, 0x36, 0x04, 0x00, 0x00, 0x00, 0x00, 0x36, 0x00, 0x00, 0x00, 0x28, 0x00];

        await Assert.That(Scan(bmp, "image.bmp")!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_RawWebpMagic_Medium()
    {
        byte[] webp = [.. Utf8("RIFF"), 0x24, 0x00, 0x00, 0x00, .. Utf8("WEBP")];

        await Assert.That(Scan(webp, "image.webp")!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_RiffWithoutWebpSignature_FallsBackToBinaryData()
    {
        byte[] riff = [.. Utf8("RIFF"), 0x24, 0x00, 0x00, 0x00, .. Utf8("WAVE")];

        var finding = Scan(riff, "sound.wav");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary data");
    }

    [Test]
    public async Task Scan_S3mSignatureAtHeaderOffset_Medium()
    {
        // S3M modules carry the "SCRM" signature at byte offset 44, after the 28-byte title
        // and the header fields.
        var header = new byte[48];
        header[16] = 0x10;
        header[44] = (byte)'S';
        header[45] = (byte)'C';
        header[46] = (byte)'R';
        header[47] = (byte)'M';

        var finding = Scan(header, "bgm.s3m");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_S3mSignatureOffHeaderOffset_FallsBackToBinaryData()
    {
        // Raw bytes are authoritative, so only the exact offset counts.
        var header = new byte[48];
        header[16] = 0x10;
        header[43] = (byte)'S';
        header[44] = (byte)'C';
        header[45] = (byte)'R';
        header[46] = (byte)'M';

        var finding = Scan(header, "bgm.s3m");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary data");
    }

    [Test]
    public async Task Scan_ScrmSignatureBeyondHeaderWindow_FallsBackToMedium()
    {
        // Only the S3M header position counts; a match deeper in a binary does not clear it,
        // but unrecognized binary data is non-blocking anyway.
        var raw = new byte[68];
        Utf8("SCRM").CopyTo(raw, 64);

        var finding = Scan(raw, "data.bin");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary data");
    }

    [Test]
    public async Task Scan_PngMagicNamedExe_MagicWinsOverExtension()
    {
        // Content-based detection: a real PNG named .exe is still inert media.
        byte[] png = [.. PngMagic, .. Utf8("data")];

        var finding = Scan(png, "installer.exe");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_ElfWithMediaExtension_StaysCritical()
    {
        var finding = Scan(Elf(), "picture.png");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Critical);
        await Assert.That(finding.Message).Contains("ELF executable");
    }

    [Test]
    [Arguments("libqt5im-nimf.so")]
    [Arguments("libre2.so.5")]
    [Arguments("libgconf-2.so.4.1.5")]
    [Arguments("libpcre.so.3.13.2")]
    // path with directory
    [Arguments("subdir/libsteam_api.so")]
    public async Task Scan_ElfNamedAsSharedLibrary_Medium(string path)
    {
        // A shared library is loaded by other programs as package content - the same trust
        // class as binaries inside a vendored archive - so it is kept for review only.
        var finding = Scan(Elf(), path);

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("shared library");
    }

    [Test]
    [Arguments("tool.so.txt")]
    [Arguments("libfoo.so.5a")]
    public async Task Scan_ElfWithNonLibrarySoSuffix_StaysCritical(string path)
    {
        // Only the linker naming convention counts; anything else keeps blocking severity.
        var finding = Scan(Elf(), path);

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Critical);
    }

    [Test]
    public async Task Scan_WindowsExecutableMagic_Critical()
    {
        byte[] exe = [0x4D, 0x5A, 0x90, 0x00, 0x03];

        var finding = Scan(exe, "icon.png");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Critical);
        await Assert.That(finding.Message).Contains("Windows executable");
    }

    [Test]
    public async Task Scan_TextStartingWithMz_NotExecutable()
    {
        // "MZ" is ASCII, so it only counts as a PE header when the content is binary.
        await Assert.That(Scan("MZ initials in a comment\n", "notes.txt")).IsNull();
    }

    [Test]
    public async Task Scan_KnownArchiveMagics_Medium()
    {
        // Archives cannot execute on their own and are versioned in the repository, so they
        // are retained for review without blocking - unlike a recognized executable format.
        byte[] gzip = [0x1F, 0x8B, 0x08, 0x00];
        byte[] zip = [0x50, 0x4B, 0x03, 0x04, 0x00];
        byte[] zstd = [0x28, 0xB5, 0x2F, 0xFD, 0x04, 0x00, 0x91, 0x22];
        byte[] xz = [0xFD, .. Utf8("7zXZ"), 0x00];
        byte[] bzip2 = [.. Utf8("BZh"), 0x31, 0x00, .. Utf8("data")];
        byte[] sevenZip = [.. Utf8("7z"), 0xBC, 0xAF, 0x27, 0x1C, 0x00, .. Utf8("data")];
        byte[] rar = [.. Utf8("Rar!"), 0x1A, 0x07, 0x00, .. Utf8("data")];

        await Assert.That(Scan(gzip, "image.svgz")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(zip, "files.zip")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(zstd, "files.tar.zst")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(xz, "files.tar.xz")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(bzip2, "files.tar.bz2")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(sevenZip, "files.7z")!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(Scan(rar, "files.rar")!.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_TarMagicAtHeaderOffset_Medium()
    {
        // POSIX tar carries "ustar" at byte offset 257, after the first header block.
        var header = new byte[512];
        Utf8("ustar").CopyTo(header, 257);

        var finding = Scan(header, "files.tar");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary archive");
    }

    [Test]
    public async Task Scan_GzipMagicNamedBin_ArchiveWinsOverExtension()
    {
        byte[] gzip = [0x1F, 0x8B, 0x08, 0x00];

        var finding = Scan(gzip, "payload.bin");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary archive");
    }

    [Test]
    // A valid UTF-8 text file that happens to spell an inert-media magic is text, not media:
    // magic matching only runs after the text view classifies the file as binary.
    [Arguments("GIF89a is a header name in this note\n")]
    [Arguments("BMW owners write notes here\n")]
    [Arguments("%PDF appears in this documentation\n")]
    [Arguments("RIFFxxxxWEBP is not a real image\n")]
    [Arguments("ustar is mentioned in this prose\n")]
    public async Task Scan_AsciiMagicInValidText_NotClassifiedAsBinary(string text)
    {
        await Assert.That(Scan(text, "notes.txt")).IsNull();
    }

    [Test]
    public async Task Scan_TarMagicAtHeaderOffsetInValidText_NotArchive()
    {
        // The binary gate keeps a prose file with 257 leading characters and the word
        // "ustar" at the tar signature offset from being classified as an archive.
        var text = new string('a', 257) + "ustar and more prose\n";

        await Assert.That(Scan(text, "notes.txt")).IsNull();
    }

    [Test]
    public async Task Scan_BomMarkedUtf16Text_UsesBomAwareScanView()
    {
        // The scan-only view preserves the old StreamReader behavior: a BOM-marked UTF-16
        // file decodes to clean text, so it is neither binary nor inert media.
        byte[] raw = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("pkgname=foo\npkgver=1.0\n")];

        await Assert.That(Scan(raw, "PKGBUILD")).IsNull();
    }

    [Test]
    public async Task Scan_Utf8BomText_NotBinary()
    {
        byte[] raw = [0xEF, 0xBB, 0xBF, .. Utf8("pkgname=foo\n")];

        await Assert.That(Scan(raw, "PKGBUILD")).IsNull();
    }

    // ===== Certificates and signatures: extension-based Medium =====

    [Test]
    [Arguments("package.sig")]
    [Arguments("package.asc")]
    [Arguments("key.gpg")]
    [Arguments("cert.cer")]
    // case-insensitive extension
    [Arguments("cert.CRT")]
    [Arguments("chain.pem")]
    public async Task Scan_CertificateAndSignatureExtensions_Medium(string path)
    {
        byte[] raw = [0x89, 0x02, 0x1D, 0x04, .. Utf8("data")];

        var finding = Scan(raw, path);

        await Assert.That(finding).IsNotNull();
        await Assert.That(finding.Severity).IsEqualTo(FindingSeverity.Medium);
    }

    [Test]
    public async Task Scan_ElfContentWithSignatureExtension_StaysCritical()
    {
        var finding = Scan(Elf(), "package.sig");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Critical);
    }

    [Test]
    public async Task Scan_OnlyReplacementCharacters_Medium()
    {
        // Legacy Latin-1/mojibake: undecodable bytes, but no NUL or control characters.
        byte[] legacy = [0x50, 0x61, 0x82, 0x6B, 0x0A];

        var finding = Scan(legacy, "PKGBUILD");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("unrecognized encoding");
    }

    [Test]
    public async Task Scan_ControlCharacters_MediumBinaryData()
    {
        var finding = Scan("abc\0def", "data.bin");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary data");
    }

    [Test]
    // C0 start of heading
    [Arguments("\u0001")]
    // C0 unit separator
    [Arguments("\u001F")]
    // DEL
    [Arguments("\u007F")]
    // C1 NEL
    [Arguments("\u0085")]
    // C1 CSI
    [Arguments("\u009B")]
    public async Task Scan_NonWhitespaceControls_MediumBinaryData(string control)
    {
        var finding = Scan("abc" + control + "def", "data.bin");

        await Assert.That(finding!.Severity).IsEqualTo(FindingSeverity.Medium);
        await Assert.That(finding.Message).Contains("binary data");
    }

    [Test]
    public async Task Scan_PlainText_NoFinding()
    {
        await Assert.That(Scan("pkgname=foo\npkgver=1.0\n", "PKGBUILD")).IsNull();
    }

    [Test]
    public async Task Classify_BinaryContent_ReportsBinary()
    {
        byte[] png = [.. PngMagic, .. Utf8("chunkdata")];
        byte[] nul = [.. Utf8("abc"), 0x00, .. Utf8("def")];

        await Assert.That(Classify(png, "icon.png").IsBinaryContent).IsTrue();
        await Assert.That(Classify(Elf(), "tool").IsBinaryContent).IsTrue();
        await Assert.That(Classify(nul, "data.bin").IsBinaryContent).IsTrue();
    }

    [Test]
    public async Task Classify_PlainText_NotBinary()
    {
        var scan = Classify(Utf8("pkgname=foo\npkgver=1.0\n"), "PKGBUILD");

        await Assert.That(scan.IsBinaryContent).IsFalse();
        await Assert.That(scan.Finding).IsNull();
    }

    [Test]
    public async Task Classify_ReplacementCharactersOnly_StaysText()
    {
        // Legacy Latin-1/mojibake is text in an unrecognized encoding, not unreviewable
        // binary: it keeps its non-blocking finding and remains scannable by text rules.
        byte[] legacy = [0x50, 0x61, 0x82, 0x6B, 0x0A];

        var scan = Classify(legacy, "PKGBUILD");

        await Assert.That(scan.IsBinaryContent).IsFalse();
        await Assert.That(scan.Finding).IsNotNull();
        await Assert.That(scan.Finding.RuleId).IsEqualTo("local-binary");
    }

    [Test]
    [Arguments("green\e[32mtext\e[0m")]
    [Arguments("\e[1;33;40m")]
    [Arguments("a\e[0mb\e[96mc")]
    public async Task Classify_CompleteAnsiCsiSequences_StaysText(string text)
    {
        var scan = Classify(Utf8(text + "\n"), "foo.install");

        await Assert.That(scan.IsBinaryContent).IsFalse();
        await Assert.That(scan.Finding).IsNull();
    }

    [Test]
    // OSC sequence, not CSI
    [Arguments("\u001b]0;title\u0007")]
    // unterminated CSI
    [Arguments("\u001b[32")]
    // bare ESC
    [Arguments("\u001bx")]
    public async Task Classify_NonCsiEscape_ReportsBinaryData(string escape)
    {
        var scan = Classify(Utf8("echo " + escape + "\n"), "foo.install");

        await Assert.That(scan.IsBinaryContent).IsTrue();
        await Assert.That(scan.Finding).IsNotNull();
        await Assert.That(scan.Finding.RuleId).IsEqualTo("local-binary");
    }

    [Test]
    public async Task Scan_WhitespaceControlCharacters_NotBinary()
    {
        await Assert.That(Scan("line1\nline2\r\n\tindented\v\f", "script.sh")).IsNull();
    }

    [Test]
    public async Task Scan_AnyFinding_UsesPathAsSnippetAndFile()
    {
        var finding = Scan("abc\0def", "subdir/data.bin");

        await Assert.That(finding!.File).IsEqualTo("subdir/data.bin");
        await Assert.That(finding.Snippet).IsEqualTo("subdir/data.bin");
    }
}
