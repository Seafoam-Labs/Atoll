using Atoll.Api.Services.Git;

namespace Atoll.Api.Tests.Packages.Git;

public class GitSmartHttpTests
{
    [Test]
    public async Task IsSupportedService_UploadPackService_IsAccepted()
    {
        await Assert.That(GitSmartHttp.IsSupportedService(GitSmartHttp.UploadPackService)).IsTrue();
    }

    [Test]
    public async Task IsSupportedService_ReceivePackService_IsRejected()
    {
        await Assert.That(GitSmartHttp.IsSupportedService("git-receive-pack")).IsFalse().Because("serving receive-pack would expose an unauthenticated push target");
    }

    [Test]
    public async Task IsSupportedService_NullEmptyOrWrongCasing_IsRejected()
    {
        using (Assert.Multiple())
        {
            await Assert.That(GitSmartHttp.IsSupportedService(null)).IsFalse();
            await Assert.That(GitSmartHttp.IsSupportedService("")).IsFalse();
            await Assert.That(GitSmartHttp.IsSupportedService("GIT-UPLOAD-PACK")).IsFalse().Because("service names are compared ordinally");
        }
    }
}
