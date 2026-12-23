using Atoll.Api.Components;

namespace Atoll.Api.Tests.Ui;

public class FileViewerTests
{
    [Test]
    [Arguments("PKGBUILD", "pkgbuild")]
    [Arguments("post-install.install", "bash")]
    [Arguments(".SRCINFO", "ini")]
    [Arguments("Makefile", "makefile")]
    [Arguments("src/main.py", "python")]
    [Arguments("fixes.patch", "diff")]
    [Arguments("org.example.desktop", "ini")]
    [Arguments("20-atool.hook", "ini")]
    [Arguments("99-udev.rules", "ini")]
    [Arguments("Pipfile", "ini")]
    [Arguments(".editorconfig", "ini")]
    [Arguments("LICENSE", "plaintext")]
    [Arguments(".gitignore", "plaintext")]
    [Arguments("README.txt", "plaintext")]
    [Arguments("nested/dir/Dockerfile", null)]
    [Arguments("image.bin", null)]
    [Arguments("", null)]
    [Arguments(null, null)]
    public async Task MapLanguage_FilesCommonInAurPackages_ReturnsPinnedLanguages(string? path, string? expected)
    {
        await Assert.That(FileViewer.MapLanguage(path)).IsEqualTo(expected);
    }
}
