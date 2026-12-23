using Atoll.Api.Services.Git;

namespace Atoll.Api.Tests.Support;

internal static class GitTestAvailability
{
    public static async Task<bool> IsAvailableAsync()
    {
        try
        {
            var (exitCode, _) = await GitClient.TryExecuteAsync(["--version"], CancellationToken.None);
            return exitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
