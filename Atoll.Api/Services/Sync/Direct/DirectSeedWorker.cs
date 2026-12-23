using System.Diagnostics;
using Atoll.Api.Services.Metrics;
using Atoll.Api.Services.Packages;
using Atoll.Api.Services.Catalog.Indexing;
using Microsoft.Extensions.Options;
using Atoll.Api.Services.Packages.Persistence;

namespace Atoll.Api.Services.Sync.Direct;

internal enum DirectSeedCycleOutcome
{
    Completed,
    IndexEmpty,
    NothingMissing
}

internal sealed record DirectSeedCycleResult(DirectSeedCycleOutcome Outcome, int Seeded);

public sealed partial class DirectSeedWorker(
    PackageIndexStore indexStore,
    IPackageRepository repo,
    DirectPackageSeeder seeder,
    DirectSeedStatusStore status,
    IOptions<AtollOptions> options,
    ILogger<DirectSeedWorker> logger) : BackgroundService
{
    private readonly AtollOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seedDelay = TimeSpan.FromMilliseconds(Math.Max(100, _options.Seed.Direct.SeedDelayMs));

        logger.LogInformation("Direct package seeding started with a {SeedDelay} delay between packages.", seedDelay);

        while (!stoppingToken.IsCancellationRequested)
        {
            DirectSeedCycleResult result;

            try
            {
                result = await RunCycleAsync(seedDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Direct seed cycle failed; retrying in five minutes.");
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                continue;
            }

            // Retry failed packages immediately only when the cycle made progress; otherwise back off.
            if (result.Outcome == DirectSeedCycleOutcome.IndexEmpty)
            {
                logger.LogDebug("Package index is empty; waiting 15 seconds before the next seed attempt.");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            else if (result.Outcome == DirectSeedCycleOutcome.NothingMissing)
            {
                logger.LogDebug("All indexed packages are present; checking for newly indexed packages in one minute.");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            else if (result.Seeded == 0)
            {
                logger.LogDebug("No packages were seeded; waiting five minutes before retrying failures.");
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }

        logger.LogInformation("Package seeding stopped.");
    }

    internal async Task<DirectSeedCycleResult> RunCycleAsync(TimeSpan seedDelay, CancellationToken stoppingToken)
    {
        using var activity = AtollMetrics.StartActivity("direct.seed");
        var index = indexStore.Current;

        if (index.ByNames.Count == 0)
        {
            activity?.SetTag("atoll.direct_seed.outcome", "index_empty");
            logger.LogDebug("Package index is empty; skipping direct seed cycle.");
            return new DirectSeedCycleResult(DirectSeedCycleOutcome.IndexEmpty, 0);
        }

        var existing = new HashSet<string>(await repo.ListAsync(stoppingToken), StringComparer.Ordinal);
        var missing = index.ByNames.Keys.Except(existing, StringComparer.Ordinal).ToList();

        if (missing.Count == 0)
        {
            activity?.SetTag("atoll.direct_seed.outcome", "nothing_missing");
            logger.LogDebug("All indexed packages are already seeded; skipping direct seed cycle.");
            return new DirectSeedCycleResult(DirectSeedCycleOutcome.NothingMissing, 0);
        }

        logger.LogDebug("Starting a direct seed cycle for {CandidateCount} missing packages.", missing.Count);

        status.BeginCycle(missing.Count);
        var seeded = 0;
        var failed = 0;
        var alreadyPresent = 0;

        try
        {
            foreach (var packageName in missing)
            {
                if (stoppingToken.IsCancellationRequested) break;

                using var packageActivity = AtollMetrics.StartActivity("direct.seed.package");
                packageActivity?.SetTag("atoll.package.name", packageName);
                try
                {
                    await seeder.SeedAsync(packageName, stoppingToken);
                    packageActivity?.SetTag("atoll.seed.outcome", "seeded");
                    seeded++;
                    status.RecordSeeded();
                    LogSeededPackage(logger, packageName);
                }
                catch (PackageConflictException ex)
                {
                    // Race condition: package was seeded between list and seed.
                    packageActivity?.SetTag("atoll.seed.outcome", "already_present");
                    alreadyPresent++;
                    status.RecordAlreadyPresent();
                    LogAlreadySeeded(logger, ex, packageName);
                }
                catch (Exception ex)
                {
                    packageActivity?.SetTag("atoll.seed.outcome", "failed");
                    packageActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    failed++;
                    status.RecordFailed();
                    logger.LogWarning(ex, "Failed to seed {PackageName}.", packageName);
                }

                await Task.Delay(seedDelay, stoppingToken);
            }
        }
        finally
        {
            activity?.SetTag("atoll.direct_seed.candidates", missing.Count);
            activity?.SetTag("atoll.direct_seed.seeded", seeded);
            activity?.SetTag("atoll.direct_seed.already_present", alreadyPresent);
            activity?.SetTag("atoll.direct_seed.failed", failed);
            status.EndCycle();
        }

        activity?.SetTag("atoll.direct_seed.outcome", "completed");
        logger.LogInformation(
            "Direct seed cycle complete: {Candidates} candidates, {Seeded} seeded, {AlreadyPresent} already seeded, {Failed} failed.",
            missing.Count, seeded, alreadyPresent, failed);

        return new DirectSeedCycleResult(DirectSeedCycleOutcome.Completed, seeded);
    }

    // Per-package calls: these run once for every seeded package, so they use the
    // source-generated LoggerMessage form. The per-cycle calls above stay on LoggerExtensions.
    [LoggerMessage(Level = LogLevel.Trace, Message = "Seeded package {PackageName}.")]
    private static partial void LogSeededPackage(ILogger logger, string packageName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Package {PackageName} was seeded by another operation.")]
    private static partial void LogAlreadySeeded(ILogger logger, Exception exception, string packageName);
}
