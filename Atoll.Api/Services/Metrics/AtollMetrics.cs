using System.Diagnostics;
using System.Diagnostics.Metrics;
using Atoll.Api.Services.Sync.Bulk;
using Atoll.Api.Services.Sync.Refresh;
using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Atoll.Api.Services.Catalog.Refresh;
using Atoll.Api.Services.Security;

namespace Atoll.Api.Services.Metrics;

public sealed class AtollMetrics : IDisposable
{
    public const string MeterName = "Atoll.Api";
    public const string ActivitySourceName = "Atoll";

    private static readonly ActivitySource Source = new(ActivitySourceName, "1.0.0");

    private readonly Meter _meter;
    private readonly TimeProvider _time;
    private long _heartbeat;

    public string ScopeName { get; }

    public AtollMetrics(
        IHostEnvironment environment,
        IMeterFactory meterFactory,
        TimeProvider time,
        PackageSearchService searchService,
        PackageIndexStore indexStore,
        PackageIndexUpdater indexUpdater,
        BulkSeedStatusStore bulkSeedStatus,
        RefreshStatusStore packageRefreshStatus,
        SecurityScanStatusStore securityScanStatus)
    {
        _time = time;
        _heartbeat = time.GetTimestamp();
        // Metric listeners match meters by name process-wide; parallel test hosts
        // share one process, so each gets a unique meter name. Production keeps
        // the stable "Atoll.Api".
        ScopeName = environment.IsEnvironment("Testing") ? $"{MeterName}.{Guid.NewGuid():N}" : MeterName;

        _meter = meterFactory.Create(ScopeName, "1.0.0");

        var uptime = Stopwatch.StartNew();
        _meter.CreateObservableGauge(
            "atoll.process.uptime",
            () => uptime.Elapsed.TotalSeconds,
            "s",
            "Uptime of the process in seconds.");

        _meter.CreateObservableGauge(
            "atoll.process.heartbeat_age",
            () => _time.GetElapsedTime(Interlocked.Read(ref _heartbeat)).TotalSeconds,
            "s",
            "Seconds since the process last beat its telemetry heartbeat.");

        _meter.CreateObservableCounter(
            "atoll.search.requests.total",
            () => searchService.RequestCount,
            "{request}",
            "Total number of search requests served.");

        _meter.CreateObservableGauge(
            "atoll.index.size",
            () =>
            {
                var snapshot = indexStore.Current;
                return new[]
                {
                    new Measurement<long>(snapshot.ByNames.Count, new KeyValuePair<string, object?>("index", "names")),
                    new Measurement<long>(snapshot.ByProvides.Count, new KeyValuePair<string, object?>("index", "provides")),
                    new Measurement<long>(snapshot.ByWords.Count, new KeyValuePair<string, object?>("index", "words"))
                };
            },
            "{entry}",
            "Number of entries in each search index.");

        RegisterSnapshotCounters(_meter, "atoll.refresh", indexUpdater.GetStatus,
            ("attempts.total", "Total metadata refresh attempts.", s => s.Attempts),
            ("successes.total", "Total successful metadata refreshes.", s => s.Successes),
            ("failures.total", "Total failed metadata refreshes.", s => s.Failures));

        _meter.CreateObservableGauge(
            "atoll.refresh.consecutive_failures",
            () => indexUpdater.GetStatus().ConsecutiveFailures,
            "{cycle}",
            "Consecutive metadata refresh cycles failed since the last one succeeded.");

        RegisterTimestamp(_meter, "atoll.refresh.last_started_timestamp",
            "Unix time of the last started metadata refresh.",
            () => indexUpdater.GetStatus().LastStartedUtc);
        RegisterTimestamp(_meter, "atoll.refresh.last_succeeded_timestamp",
            "Unix time of the last successful metadata refresh.",
            () => indexUpdater.GetStatus().LastSucceededUtc);
        RegisterTimestamp(_meter, "atoll.refresh.last_failed_timestamp",
            "Unix time of the last failed metadata refresh.",
            () => indexUpdater.GetStatus().LastFailedUtc);

        RegisterSnapshotCounters(_meter, "atoll.bulkseed", bulkSeedStatus.GetSnapshot,
            ("batches.attempted.total", "Total bulk seed batches attempted.", s => s.BatchesAttempted),
            ("batches.succeeded.total", "Total bulk seed batches succeeded.", s => s.BatchesSucceeded),
            ("batches.failed.total", "Total bulk seed batches failed.", s => s.BatchesFailed),
            ("refs.skipped.total", "Total mirror refs skipped during bulk seeding.", s => s.RefsSkipped),
            ("refs.failed.total", "Total mirror refs that failed during bulk seeding.", s => s.RefsFailed),
            ("packages.seeded.total", "Total packages seeded.", s => s.PackagesSeeded),
            ("packages.skipped.total", "Total packages skipped during bulk seeding.", s => s.PackagesSkipped),
            ("packages.excluded.total", "Total packages excluded from bulk seeding.", s => s.PackagesExcluded));

        RegisterTimestamp(_meter, "atoll.bulkseed.last_started_timestamp",
            "Unix time of the last started bulk seed cycle.",
            () => bulkSeedStatus.GetSnapshot().LastStartedUtc);
        RegisterTimestamp(_meter, "atoll.bulkseed.last_finished_timestamp",
            "Unix time of the last finished bulk seed cycle.",
            () => bulkSeedStatus.GetSnapshot().LastFinishedUtc);

        RegisterSnapshotCounters(_meter, "atoll.packagerefresh", packageRefreshStatus.GetSnapshot,
            ("cycles.attempted.total", "Total package refresh cycles attempted.", s => s.CyclesAttempted),
            ("cycles.succeeded.total", "Total package refresh cycles succeeded.", s => s.CyclesSucceeded),
            ("cycles.failed.total", "Total package refresh cycles failed.", s => s.CyclesFailed),
            ("packages.updated.total", "Total packages updated by package refresh.", s => s.PackagesUpdated),
            ("packages.unchanged.total", "Total packages found unchanged by package refresh.", s => s.PackagesUnchanged),
            ("packages.skipped.total", "Total packages skipped by package refresh.", s => s.PackagesSkipped),
            ("refs.skipped.total", "Total mirror refs skipped during package refresh.", s => s.RefsSkipped),
            ("refs.failed.total", "Total mirror refs that failed during package refresh.", s => s.RefsFailed));

        _meter.CreateObservableGauge(
            "atoll.packagerefresh.candidate_packages",
            () => packageRefreshStatus.GetSnapshot().CandidatePackages,
            "{package}",
            "Candidate packages discovered by package refresh.");

        _meter.CreateObservableGauge(
            "atoll.packagerefresh.candidate_package_bases",
            () => packageRefreshStatus.GetSnapshot().CandidatePackageBases,
            "{pkgbase}",
            "Candidate package bases discovered by package refresh.");

        RegisterTimestamp(_meter, "atoll.packagerefresh.last_started_timestamp",
            "Unix time of the last started package refresh cycle.",
            () => packageRefreshStatus.GetSnapshot().LastStartedUtc);
        RegisterTimestamp(_meter, "atoll.packagerefresh.last_finished_timestamp",
            "Unix time of the last finished package refresh cycle.",
            () => packageRefreshStatus.GetSnapshot().LastFinishedUtc);

        RegisterSnapshotCounters(_meter, "atoll.securityscan", securityScanStatus.GetSnapshot,
            ("completed.total", "Total security scans completed.", s => s.ScansCompleted),
            ("verified.total", "Total security scans that verified a clean result.", s => s.ScansVerified),
            ("flagged.total", "Total security scans that flagged findings.", s => s.ScansFlagged),
            ("errored.total", "Total security scans that errored.", s => s.ScansErrored),
            ("dropped.total", "Total security scans dropped.", s => s.ScansDropped));

        _meter.CreateObservableGauge(
            "atoll.securityscan.pending",
            () => securityScanStatus.GetSnapshot().PendingScans,
            "{scan}",
            "Security scans currently pending.");

        RegisterTimestamp(_meter, "atoll.securityscan.last_finished_timestamp",
            "Unix time of the last finished security scan.",
            () => securityScanStatus.GetSnapshot().LastScanFinishedUtc);
    }

    /// <summary>The source for background loop spans.</summary>
    public static ActivitySource ActivitySource => Source;

    /// <summary>Starts an Atoll-owned span; returns null when no listener observes the source.</summary>
    public static Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal) =>
        Source.StartActivity(name, kind);

    /// <summary>Resets the heartbeat age; called every ten seconds by <see cref="TelemetryHeartbeat"/>.</summary>
    public void Beat() => Interlocked.Exchange(ref _heartbeat, _time.GetTimestamp());

    private static void RegisterSnapshotCounters<TSnapshot>(
        Meter meter,
        string prefix,
        Func<TSnapshot> getSnapshot,
        params (string Suffix, string Description, Func<TSnapshot, long> Select)[] counters)
    {
        foreach (var (suffix, description, select) in counters)
            meter.CreateObservableCounter(
                $"{prefix}.{suffix}",
                () => select(getSnapshot()),
                description: description);
    }

    private static void RegisterTimestamp(Meter meter, string name, string description, Func<DateTimeOffset?> getValue)
    {
        meter.CreateObservableGauge(
            name,
            () => getValue() is { } timestamp
                ? new[] { new Measurement<long>(timestamp.ToUnixTimeSeconds()) }
                : Array.Empty<Measurement<long>>(),
            description: description);
    }

    public void Dispose() => _meter.Dispose();
}