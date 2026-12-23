using Atoll.Api.Services.Security.Scanning;

namespace Atoll.Api.Tests.Security.Scanning;

public class PackageBuildFileClassifierTests
{
    [Test]
    [Arguments("PKGBUILD", true)]
    // case-insensitive match
    [Arguments("pkgbuild", true)]
    [Arguments("PKGBuild", true)]
    // basename match regardless of directory
    [Arguments("dir/PKGBUILD", true)]
    [Arguments("/tmp/build/PKGBUILD", true)]
    // basename must be exactly PKGBUILD
    [Arguments("PKGBUILD.txt", false)]
    [Arguments("foo.PKGBUILD", false)]
    [Arguments("PKGBUILDS", false)]
    [Arguments("SRCINFO", false)]
    [Arguments("", false)]
    public async Task IsPkgbuild_OnlyExactPkgbuildBasenameMatches(string path, bool expected)
    {
        await Assert.That(PackageBuildFileClassifier.IsPkgbuild(path)).IsEqualTo(expected);
    }

    [Test]
    // PKGBUILD is always scannable
    [Arguments("PKGBUILD", true)]
    [Arguments("package.install", true)]
    [Arguments("data.bin", false)]
    [Arguments("README.md", false)]
    // extension is .gz, not a script
    [Arguments("source.tar.gz", false)]
    [Arguments("archive.tar.bz2", false)]
    public async Task IsScannable_FilenameAndExtension_FiltersNonScripts(string path, bool expected)
    {
        await Assert.That(PackageBuildFileClassifier.IsScannable(path)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(".sh")]
    [Arguments(".bash")]
    [Arguments(".install")]
    [Arguments(".hook")]
    [Arguments(".py")]
    [Arguments(".pl")]
    [Arguments(".rb")]
    [Arguments(".service")]
    [Arguments(".csh")]
    [Arguments(".zsh")]
    public async Task IsScannable_KnownScriptExtensions_AllAccepted(string extension)
    {
        await Assert.That(PackageBuildFileClassifier.IsScannable($"script{extension}")).IsTrue();
    }

    [Test]
    // uppercase extension
    [Arguments("script.SH")]
    // uppercase + nested directory
    [Arguments("scripts/build.PY")]
    public async Task IsScannable_UppercaseExtensions_Accepted(string path)
    {
        await Assert.That(PackageBuildFileClassifier.IsScannable(path)).IsTrue();
    }

    [Test]
    public async Task IsScannable_FileWithoutExtension_ReturnsFalse()
    {
        await Assert.That(PackageBuildFileClassifier.IsScannable("plainfile")).IsFalse();
    }
}
