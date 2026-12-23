using Atoll.Api.Components;

namespace Atoll.Api.Tests.Ui;

public class UiFormattingTests
{
    [Test]
    public async Task PackageMetaDescription_FallsBackToTheSiteBlurbWithoutAnAurDescription()
    {
        using (Assert.Multiple())
        {
            await Assert.That(UiFormatting.PackageMetaDescription("Atoll", null)).IsEqualTo(UiFormatting.SiteMetaDescription("Atoll"));
            await Assert.That(UiFormatting.PackageMetaDescription("Atoll", "  ")).IsEqualTo(UiFormatting.SiteMetaDescription("Atoll"));
            await Assert.That(UiFormatting.PackageMetaDescription("Atoll", " A prebuilt binary. ")).IsEqualTo("A prebuilt binary.");
        }
    }
}
