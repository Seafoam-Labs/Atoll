using Atoll.Api.Services.Git;

namespace Atoll.Api.Tests.Support;

internal static class GitTestAvailability
{
    private static readonly Lazy<Task<bool>> Availability = new(
        ProbeAsync,
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>One process-wide <c>git --version</c> probe; each test's real git work stays isolated.</summary>
    public static Task<bool> IsAvailableAsync() => Availability.Value;

    private static async Task<bool> ProbeAsync()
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
