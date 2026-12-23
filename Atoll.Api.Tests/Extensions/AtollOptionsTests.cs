using Atoll.Api.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Atoll.Api.Tests.Extensions;

public class AtollOptionsTests
{
    private static AtollOptions Resolve(IDictionary<string, string?> configuration)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();

        services.AddAtollOptions(config);
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AtollOptions>>().Value;
    }

    [Test]
    public async Task AddAtollOptions_Unconfigured_UsesValidDefaults()
    {
        var options = Resolve(new Dictionary<string, string?>(StringComparer.Ordinal));

        using (Assert.Multiple())
        {
            await Assert.That(options.Caching.RankTtlSeconds).IsEqualTo(30);
            await Assert.That(options.Seed.Bulk.Parallelism).IsEqualTo(4);
            await Assert.That(options.Mongo.Collections.Packages).IsEqualTo("packages");
            await Assert.That(options.Search.MaxRankedResults).IsEqualTo(50);
        }
    }

    [Test]
    [Arguments("Atoll:DataSource:DataFileUrl", "not-a-url")]
    [Arguments("Atoll:DataSource:RefreshIntervalMinutes", "0")]
    [Arguments("Atoll:Mongo:ConnectionString", "")]
    [Arguments("Atoll:Mongo:MaxRevisions", "999")]
    [Arguments("Atoll:Mongo:Collections:AurMetadata", "")]
    [Arguments("Atoll:Seed:Direct:SeedDelayMs", "99")]
    [Arguments("Atoll:Seed:Bulk:MirrorUrl", "not-a-url")]
    [Arguments("Atoll:Seed:Bulk:BatchSize", "0")]
    [Arguments("Atoll:Refresh:MaxStalenessHours", "0")]
    [Arguments("Atoll:Security:ScannerConcurrency", "0")]
    [Arguments("Atoll:Ui:ExternalBaseUrl", "not-a-url")]
    [Arguments("Atoll:Caching:DashboardTtlSeconds", "0")]
    [Arguments("Atoll:Search:MaxRankedResults", "0")]
    [Arguments("Atoll:Search:MaxRankedResults", "1001")]
    public void AddAtollOptions_InvalidNestedValue_IsRejected(string key, string value)
    {
        Assert.ThrowsExactly<OptionsValidationException>(() => Resolve(new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value }));
    }

    [Test]
    [Arguments("Atoll:Caching:RankTtlSeconds", "0", "AtollOptions.Caching", "RankTtlSeconds")]
    [Arguments("Atoll:Mongo:Collections:SeedExclusions", "", "AtollOptions.Mongo.Collections", "SeedExclusions")]
    [Arguments("Atoll:Seed:Bulk:Parallelism", "0", "AtollOptions.Seed.Bulk", "Parallelism")]
    [Arguments("Atoll:Search:MaxRankedResults", "0", "AtollOptions.Search", "MaxRankedResults")]
    public async Task AddAtollOptions_InvalidNestedValue_NamesQualifyingPath(string key, string value, string sectionPath, string memberName)
    {
        var exception = Assert.ThrowsExactly<OptionsValidationException>(
            () => Resolve(new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value }));

        using (Assert.Multiple())
        {
            await Assert.That(exception.Message).Contains(sectionPath);
            await Assert.That(exception.Message).Contains(memberName);
        }
    }
}
