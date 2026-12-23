using Atoll.Api.Services.Metrics;
using Atoll.Api.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Atoll.Api.Tests.Endpoints;

public class MetricsScopeIsolationTests
{
    [Test]
    public async Task GetMetrics_ParallelTestingHosts_ScrapeOnlyOwnAtollMeterScope()
    {
        // Guards against the parallel-runner flake: WebApplicationFactory hosts
        // share one process and .NET metric listeners match meters by name
        // process-wide, so every host must expose its own Atoll meter scope.
        await using var other = new ApiTestFactory();
        await using var host = new ApiTestFactory();

        var hostScope = host.Services.GetRequiredService<AtollMetrics>().ScopeName;
        var otherScope = other.Services.GetRequiredService<AtollMetrics>().ScopeName;
        await Assert.That(otherScope).IsNotEqualTo(hostScope);

        var client = host.CreateClient();
        await client.GetAsync("/v1/search?query=portable-kit", TestContext.Current!.Execution.CancellationToken);
        var body = await client.GetStringAsync("/metrics", TestContext.Current!.Execution.CancellationToken);

        var atollLines = body.Split('\n')
            .Where(static line => line.StartsWith("atoll_", StringComparison.Ordinal))
            .ToList();

        await Assert.That(atollLines).IsNotEmpty();
        await Assert.That(atollLines).All(line => line.Contains($"otel_scope_name=\"{hostScope}\"", StringComparison.Ordinal));
    }
}
