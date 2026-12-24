namespace Atoll.Api.Tests.Support;

public class GitTestAvailabilityTests
{
    [Test]
    public async Task IsAvailableAsync_RepeatedCalls_ShareOneCachedProbe()
    {
        var first = GitTestAvailability.IsAvailableAsync();
        var second = GitTestAvailability.IsAvailableAsync();

        using (Assert.Multiple())
        {
            await Assert.That(ReferenceEquals(first, second)).IsTrue();
            await Assert.That(await second).IsEqualTo(await first);
        }
    }
}
