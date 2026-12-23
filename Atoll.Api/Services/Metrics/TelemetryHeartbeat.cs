using Microsoft.Extensions.Hosting;

namespace Atoll.Api.Services.Metrics;

/// <summary>
/// Beats <see cref="AtollMetrics"/> every ten seconds so a live but starved process
/// shows a growing heartbeat age and a stopped process stops exporting the gauge.
/// </summary>
public sealed class TelemetryHeartbeat(AtollMetrics metrics) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        metrics.Beat();
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            metrics.Beat();
    }
}
