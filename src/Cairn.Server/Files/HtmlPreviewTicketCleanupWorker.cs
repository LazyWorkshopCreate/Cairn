using System.Diagnostics;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

internal sealed class HtmlPreviewTicketCleanupWorker(
    IServiceScopeFactory scopes,
    ILogger<HtmlPreviewTicketCleanupWorker> logger,
    Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{
    private const int BatchSize = 10_000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var writer = freeze.TryEnter();
            if (writer is null) continue;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var start = Stopwatch.GetTimestamp();
                bool backlog;
                do
                {
                    var deleted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        WITH stale AS (
                          SELECT "Id" FROM html_preview_tickets
                          WHERE "ExpiresAt" < now() - interval '10 minutes'
                             OR ("ConsumedAt" IS NOT NULL AND "ConsumedAt" < now() - interval '10 minutes')
                          ORDER BY "ExpiresAt"
                          LIMIT {BatchSize}
                          FOR UPDATE SKIP LOCKED
                        )
                        DELETE FROM html_preview_tickets AS t
                        USING stale
                        WHERE t."Id" = stale."Id"
                        """, stoppingToken);
                    backlog = deleted == BatchSize;
                } while (backlog && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(3));

                if (backlog)
                    logger.LogWarning("Stale HTML preview tickets remain after the cleanup time budget.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && stoppingToken.IsCancellationRequested))
            {
                logger.LogWarning("Stale HTML preview tickets could not be cleared.");
            }
        }
    }
}
