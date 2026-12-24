using Atoll.Api.Extensions;
using Atoll.Api.Services.Metrics;
using Atoll.Api.Services.Sync.Bulk;
using Atoll.Api.Services.Sync.Direct;
using Atoll.Api.Services.Sync.Mirror;
using Atoll.Api.Services.Sync.Refresh;
using Atoll.Api.Services.Catalog.Refresh;
using Atoll.Api.Services.Security;
using Atoll.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Atoll.Api.Tests.Extensions;

public class ServiceCollectionExtensionsTests
{
    private sealed class HostingProbeFactory(IDictionary<string, string?> configurationOverrides)
        : WebApplicationFactory<Program>
    {
        public List<Type> HostedServiceTypes { get; } = [];

        public int MirrorRegistrations { get; private set; }

        public int OtlpExporterRegistrations { get; private set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(configurationOverrides)
                .Build());

            builder.ConfigureServices(services =>
            {
                HostedServiceTypes.AddRange(services
                    .Where(d => d.ServiceType == typeof(IHostedService))
                    .Select(d => d.ImplementationType)
                    .Where(t => t is not null)
                    .Select(t => t!));

                MirrorRegistrations = services.Count(d => d.ServiceType == typeof(IAurMirror));
                OtlpExporterRegistrations = services.Count(d =>
                    string.Equals(d.ServiceType.FullName, "OpenTelemetry.Exporter.UseOtlpExporterRegistration", StringComparison.Ordinal));

                // Stop the workers from running; this probe only observes registrations.
                services.RemoveAll<IHostedService>();
                services.UseInMemoryRepositories();
            });
        }
    }

    [Test]
    [Arguments("Off", false)]
    [Arguments("Direct", false)]
    [Arguments("Bulk", false)]
    [Arguments("Off", true)]
    [Arguments("Direct", true)]
    [Arguments("Bulk", true)]
    public async Task Host_SeedModeAndRefreshEnabled_RegistersExpectedWorkersAndSharedMirror(
        string seedMode,
        bool refreshEnabled)
    {
        await using var factory = new HostingProbeFactory(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Atoll:Seed:Mode"] = seedMode,
            ["Atoll:Refresh:Enabled"] = refreshEnabled ? "true" : "false"
        });

        _ = factory.Services;

        var hosted = factory.HostedServiceTypes;
        using (Assert.Multiple())
        {
            await Assert.That(hosted).Contains(typeof(TelemetryHeartbeat));
            await Assert.That(hosted).Contains(typeof(PackageSecurityWorker));
            await Assert.That(hosted).Contains(typeof(PackageIndexWorker));

            if (string.Equals(seedMode, "Off", StringComparison.Ordinal))
                await Assert.That(hosted).DoesNotContain(typeof(DirectSeedWorker));
            else
                await Assert.That(hosted).Contains(string.Equals(seedMode, "Bulk", StringComparison.Ordinal) ? typeof(PackageBulkSeedWorker) : typeof(DirectSeedWorker));

            if (refreshEnabled)
                await Assert.That(hosted).Contains(typeof(PackageRefreshWorker));
            else
                await Assert.That(hosted).DoesNotContain(typeof(PackageRefreshWorker));
        }

        var expectMirror = string.Equals(seedMode, "Bulk", StringComparison.Ordinal) || refreshEnabled;
        await Assert.That(factory.MirrorRegistrations).IsEqualTo(expectMirror ? 1 : 0);

        var bulkEnabled = factory.Services.GetRequiredService<BulkSeedStatusStore>().GetSnapshot().Enabled;
        var directEnabled = factory.Services.GetRequiredService<DirectSeedStatusStore>().GetSnapshot().Enabled;
        var refreshSnapshotEnabled = factory.Services.GetRequiredService<RefreshStatusStore>().GetSnapshot().Enabled;
        using (Assert.Multiple())
        {
            await Assert.That(bulkEnabled).IsEqualTo(string.Equals(seedMode, "Bulk", StringComparison.Ordinal));
            await Assert.That(directEnabled).IsEqualTo(string.Equals(seedMode, "Direct", StringComparison.Ordinal));
            await Assert.That(refreshSnapshotEnabled).IsEqualTo(refreshEnabled);
        }

        if (expectMirror)
            await Assert.That(factory.Services.GetRequiredService<IAurMirror>()).IsNotNull();
    }

    [Test]
    public async Task Host_TestingEnvironment_DoesNotRegisterOtlpExporter()
    {
        await using var factory = new HostingProbeFactory(new Dictionary<string, string?>(StringComparer.Ordinal));

        _ = factory.Services;

        await Assert.That(factory.OtlpExporterRegistrations).IsEqualTo(0);
    }

    [Test]
    public async Task AddSyncServices_WithoutSeedOrRefreshSections_DefaultsToDirectWithoutMirror()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        services.AddSyncServices(configuration);

        var hosted = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType)
            .ToList();
        using (Assert.Multiple())
        {
            await Assert.That(hosted).Contains(typeof(DirectSeedWorker));
            await Assert.That(hosted).DoesNotContain(typeof(PackageBulkSeedWorker));
            await Assert.That(hosted).DoesNotContain(typeof(PackageRefreshWorker));
            await Assert.That(services.Count(d => d.ServiceType == typeof(IAurMirror))).IsEqualTo(0);
        }

        await using var provider = services.BuildServiceProvider();
        using (Assert.Multiple())
        {
            await Assert.That(provider.GetRequiredService<DirectSeedStatusStore>().GetSnapshot().Enabled).IsTrue();
            await Assert.That(provider.GetRequiredService<BulkSeedStatusStore>().GetSnapshot().Enabled).IsFalse();
            await Assert.That(provider.GetRequiredService<RefreshStatusStore>().GetSnapshot().Enabled).IsFalse();
        }
    }

    [Test]
    public async Task AddSecurityServices_WithoutSecuritySection_DefaultsToEnabled()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        services.AddSecurityServices(configuration);

        await using var provider = services.BuildServiceProvider();
        await Assert.That(provider.GetRequiredService<SecurityScanStatusStore>().GetSnapshot().Enabled).IsTrue();
    }
}
