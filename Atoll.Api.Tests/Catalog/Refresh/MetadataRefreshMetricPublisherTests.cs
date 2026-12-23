using System.Text.Json;
using Atoll.Api.Services.Catalog.Refresh;
using Atoll.Api.Services.Metrics;

namespace Atoll.Api.Tests.Catalog.Refresh;

public class MetadataRefreshMetricPublisherTests
{
    [Test]
    public async Task Publish_WritesOneStandaloneEmfDocument()
    {
        var output = new StringWriter();
        var publisher = new MetadataRefreshMetricPublisher(output);
        var status = new RefreshStatusSnapshot(
            MetadataCollection: "aur-metadata",
            Interval: TimeSpan.FromMinutes(5),
            Attempts: 123,
            Successes: 117,
            Failures: 6,
            ConsecutiveFailures: 4,
            LastStartedUtc: new DateTimeOffset(2026, 11, 10, 13, 5, 0, TimeSpan.Zero),
            LastSucceededUtc: new DateTimeOffset(2026, 11, 10, 8, 18, 0, TimeSpan.Zero),
            LastFailedUtc: new DateTimeOffset(2026, 11, 10, 13, 5, 12, TimeSpan.Zero),
            LastLoadedFromCacheUtc: null);

        publisher.Publish(status, PackageIndexRefreshOutcome.Failed);

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var line = await Assert.That(lines).HasSingleItem();

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var aws = root.GetProperty("_aws");
        var directive = aws.GetProperty("CloudWatchMetrics")[0];

        using (Assert.Multiple())
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Assert.That(aws.GetProperty("Timestamp").GetInt64()).IsBetween(now - 60_000,now + 60_000);
            await Assert.That(directive.GetProperty("Namespace").GetString()).IsEqualTo("Atoll/MetadataRefresh");

            // One empty dimension set: the EMF schema requires at least one set, and an
            // empty set publishes the metric without dimensions.
            var dimensions = directive.GetProperty("Dimensions");
            await Assert.That(dimensions.GetArrayLength()).IsEqualTo(1);
            await Assert.That(dimensions[0].GetArrayLength()).IsEqualTo(0);

            var metric = directive.GetProperty("Metrics")[0];
            await Assert.That(metric.GetProperty("Name").GetString()).IsEqualTo("RefreshConsecutiveFailures");
            await Assert.That(metric.GetProperty("Unit").GetString()).IsEqualTo("Count");

            await Assert.That(root.GetProperty("RefreshConsecutiveFailures").GetInt64()).IsEqualTo(4);
            await Assert.That(root.GetProperty("Outcome").GetString()).IsEqualTo("Failed");
            await Assert.That(root.GetProperty("Attempts").GetInt64()).IsEqualTo(123);
            await Assert.That(root.GetProperty("Successes").GetInt64()).IsEqualTo(117);
            await Assert.That(root.GetProperty("Failures").GetInt64()).IsEqualTo(6);
        }
    }

    [Test]
    public async Task Publish_OnSuccess_WritesZero()
    {
        var output = new StringWriter();
        var publisher = new MetadataRefreshMetricPublisher(output);
        var status = new RefreshStatusSnapshot(
            MetadataCollection: "aur-metadata",
            Interval: TimeSpan.FromMinutes(5),
            Attempts: 124,
            Successes: 118,
            Failures: 6,
            ConsecutiveFailures: 0,
            LastStartedUtc: DateTimeOffset.UtcNow,
            LastSucceededUtc: DateTimeOffset.UtcNow,
            LastFailedUtc: null,
            LastLoadedFromCacheUtc: null);

        publisher.Publish(status, PackageIndexRefreshOutcome.Refreshed);

        using var document = JsonDocument.Parse(output.ToString());
        await Assert.That(document.RootElement.GetProperty("RefreshConsecutiveFailures").GetInt64()).IsEqualTo(0);
    }
}
