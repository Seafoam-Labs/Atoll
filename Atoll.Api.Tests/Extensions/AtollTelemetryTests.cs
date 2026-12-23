using System.Diagnostics;
using System.Globalization;
using Atoll.Api.Extensions;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Metrics;
using Atoll.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;

namespace Atoll.Api.Tests.Extensions;

public class AtollTelemetryTests
{
    private const string CircuitSource = "Microsoft.AspNetCore.Components.Server.Circuits";

    [Test]
    public async Task ConfigureAtollResource_UsesFixedIdentityWithoutInstanceId()
    {
        var resource = ServiceCollectionExtensions.ConfigureAtollResource(ResourceBuilder.CreateEmpty()).Build();
        var attributes = resource.Attributes.ToDictionary(
            attribute => attribute.Key, attribute => attribute.Value, StringComparer.Ordinal);

        using (Assert.Multiple())
        {
            await Assert.That(attributes["service.name"]).IsEqualTo("atoll-api");
            await Assert.That(attributes["service.namespace"]).IsEqualTo("atoll");
            await Assert.That(attributes["deployment.environment.name"]).IsEqualTo("production");
            await Assert.That(attributes.ContainsKey("service.instance.id")).IsFalse();
        }
    }

    [Test]
    public async Task CircuitSpanNameProcessor_RenamesCircuitSpansAndLeavesOtherSpansAlone()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, CircuitSource, StringComparison.Ordinal)
                                    || string.Equals(source.Name, "OtherActivitySource", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using var circuitSource = new ActivitySource(CircuitSource);
        using var otherSource = new ActivitySource("OtherActivitySource");
        var processor = new CircuitSpanNameProcessor();

        using var circuit = circuitSource.StartActivity("Circuit 0123456789");
        using var route = circuitSource.StartActivity("RouteChange");
        using var other = otherSource.StartActivity("Circuit 0123456789");

        await Assert.That(circuit).IsNotNull();
        await Assert.That(route).IsNotNull();
        await Assert.That(other).IsNotNull();

        processor.OnEnd(circuit);
        processor.OnEnd(route);
        processor.OnEnd(other);

        using (Assert.Multiple())
        {
            await Assert.That(circuit.DisplayName).IsEqualTo("Circuit");
            await Assert.That(route.DisplayName).IsEqualTo("RouteChange");
            await Assert.That(other.DisplayName).IsEqualTo("Circuit 0123456789");
        }
    }

    [Test]
    public async Task HeartbeatAge_UsesInjectedClockAndResetsOnBeat()
    {
        var time = new ManualTime();
        await using var factory = new TelemetryProbeFactory(time);
        using var client = factory.CreateClient();
        var metrics = factory.Services.GetRequiredService<AtollMetrics>();

        time.Advance(TimeSpan.FromSeconds(35));
        await Assert.That(await ReadHeartbeatAgeAsync(client)).IsBetween(34.99,35.01);

        metrics.Beat();
        await Assert.That(await ReadHeartbeatAgeAsync(client)).IsBetween(0,0.01);

        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(await ReadHeartbeatAgeAsync(client)).IsBetween(4.99,5.01);
    }

    private static async Task<double> ReadHeartbeatAgeAsync(HttpClient client)
    {
        var body = await client.GetStringAsync("/metrics", TestContext.Current!.Execution.CancellationToken);
        var line = body.Split('\n')
            .Single(candidate => candidate.StartsWith("atoll_process_heartbeat_age_seconds{", StringComparison.Ordinal));
        var value = line[(line.LastIndexOf(' ', StringComparison.Ordinal) + 1)..];
        return double.Parse(value, CultureInfo.InvariantCulture);
    }

    private sealed class TelemetryProbeFactory(ManualTime time) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<PackageIndexStore>();
                services.UseInMemoryRepositories();
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
                services.Configure<PrometheusAspNetCoreOptions>(
                    options => options.ScrapeResponseCacheDurationMilliseconds = 0);

                var store = new PackageIndexStore();
                store.Replace(TestData.LoadSampleIndexes());
                services.AddSingleton(store);
            });
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _timestamp, by.Ticks);
    }
}
