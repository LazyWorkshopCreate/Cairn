using Cairn.Server.Tasks;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Archiving;

public sealed class LogArchiveAndRotationWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    IOptions<ArchiveOptions> options,
    ILogger<LogArchiveAndRotationWorker> logger,
    Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WorkerEnabled)
        {
            logger.LogInformation("LogArchiveAndRotationWorker is disabled by configuration.");
            return;
        }

        // Initial small delay so startup migrations and warm-up complete cleanly.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Clamp(options.Value.PollIntervalMinutes, 1, 720));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckAndRunDueStreamsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error in LogArchiveAndRotationWorker tick.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task CheckAndRunDueStreamsAsync(CancellationToken ct)
    {
        using var writer = freeze.TryEnter();
        if (writer is null) return;
        using var scope = scopes.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<LogArchiveService>();
        var policies = await service.GetPoliciesAsync(ct);

        // Read the clock ONCE for both the Shanghai hour and the planned business date so a tick
        // that crosses midnight cannot close the wrong date (SOL-R3-07).
        var now = clock.GetUtcNow();
        var shanghaiNow = now.ToOffset(TimeSpan.FromHours(8));
        var hour = shanghaiNow.Hour;
        var plannedDate = ShanghaiBusinessClock.ToBusinessDate(now);

        foreach (var (stream, policy) in policies)
        {
            if (!policy.Enabled) continue;
            // Before today's configured hour only an outstanding earlier date may run. That run
            // claims and completes the earlier date itself and must never touch today's row.
            var earlierDate = await service.LatestOutstandingEarlierDateAsync(stream, plannedDate, ct);
            if (hour < policy.ScheduleHourShanghai)
            {
                if (earlierDate is not DateOnly recoveryDate) continue;
                var recoveryOutcomes = await service.RunAsync(
                    new ArchiveRunRequest(Stream: stream, DryRun: false),
                    triggerKind: "scheduled",
                    triggeredByUserId: null,
                    ct,
                    afterPublish: null,
                    plannedDate: recoveryDate);
                LogOutcome(recoveryOutcomes);
                continue;
            }
            // At/after the hour run today's scheduled date. The service also retries any earlier
            // date that is still unfinished even when today's date is already complete.
            var outcomes = await service.RunAsync(
                new ArchiveRunRequest(Stream: stream, DryRun: false),
                triggerKind: "scheduled",
                triggeredByUserId: null,
                ct,
                afterPublish: null,
                plannedDate: plannedDate);
            LogOutcome(outcomes);
        }

        void LogOutcome(IReadOnlyList<StreamRunOutcome> results)
        {
            var outcome = results.FirstOrDefault();
            if (outcome is null || outcome.SkippedAlreadyCompleted) return;
            if (!outcome.SkippedLocked && outcome.Error is null
                && (outcome.ArchivedDbRows > 0 || outcome.ExpiredBatches > 0
                    || outcome.LocalFilesCompressed > 0 || outcome.LocalFilesExpired > 0))
            {
                logger.LogInformation(
                    "Scheduled archive/rotation for {Stream}: archivedRows={Archived}, batches={Batches}, expiredBatches={Expired}, localCompressed={LocalGz}, localExpired={LocalExp}",
                    outcome.Stream, outcome.ArchivedDbRows, outcome.BatchesCreated, outcome.ExpiredBatches,
                    outcome.LocalFilesCompressed, outcome.LocalFilesExpired);
            }
        }
    }
}
