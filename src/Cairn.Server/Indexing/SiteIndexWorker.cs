using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

/// <summary>
/// Thin compatibility facade for direct single-step site indexing in tests and maintenance tools.
/// Hosted background execution runs on the decoupled <see cref="SiteLexicalIndexWorker"/> (Fast Lane)
/// and <see cref="SiteEnrichmentWorker"/> (Slow Lane).
/// </summary>
public sealed class SiteIndexWorker(
    IServiceScopeFactory scopes,
    LocalIndexWakeupBus wakeupBus,
    ILogger<SiteIndexWorker> logger,
    TimeProvider clock,
    WriteFreeze freeze) : BackgroundService
{
    private SiteLexicalIndexWorker ResolveLexical(IServiceProvider services)
    {
        _ = logger;
        return new SiteLexicalIndexWorker(
            scopes,
            wakeupBus,
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<ILogger<SiteLexicalIndexWorker>>(),
            clock,
            freeze);
    }

    private SiteEnrichmentWorker ResolveEnrichment(IServiceProvider services) =>
        new(
            scopes,
            wakeupBus,
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<ILogger<SiteEnrichmentWorker>>(),
            clock,
            freeze,
            services.GetService<DeepSeekRateGate>());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var lexical = ResolveLexical(scope.ServiceProvider);
        var enrichment = ResolveEnrichment(scope.ServiceProvider);
        await Task.WhenAll(lexical.StartAsync(stoppingToken), enrichment.StartAsync(stoppingToken));
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(lexical.StopAsync(CancellationToken.None), enrichment.StopAsync(CancellationToken.None));
        }
    }

    public async Task<bool> ProcessOnceAsync(CancellationToken cancellationToken)
    {
        SiteLexicalIndexWorker lexical;
        SiteEnrichmentWorker enrichment;
        using (var gateCheck = freeze.TryEnter())
        {
            if (gateCheck is null)
                return false;

            await using var scope = scopes.CreateAsyncScope();
            await SyncLegacyDueRowsAsync(scope.ServiceProvider, clock.GetUtcNow(), cancellationToken);
            lexical = ResolveLexical(scope.ServiceProvider);
            enrichment = ResolveEnrichment(scope.ServiceProvider);
        }

        var lexicalWorked = await lexical.ProcessOnceAsync(cancellationToken);
        var enrichmentWorked = await enrichment.ProcessOnceAsync(cancellationToken);
        return lexicalWorked || enrichmentWorked;
    }

    private static async Task SyncLegacyDueRowsAsync(IServiceProvider services, DateTimeOffset now, CancellationToken ct)
    {
        var db = services.GetRequiredService<CairnDbContext>();
        var policyVersion = SiteSearchProjection.CurrentPolicyVersion;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE site_search_projections
            SET "LexicalNextAttemptAt" = CASE
                    WHEN "LexicalState" = 0 AND "State" = 0 AND "NextAttemptAt" <= {now} AND "LexicalNextAttemptAt" > "NextAttemptAt"
                    THEN "NextAttemptAt"
                    ELSE "LexicalNextAttemptAt"
                END,
                "EnrichmentNextAttemptAt" = CASE
                    WHEN "EnrichmentState" = 0 AND "State" = 0 AND "NextAttemptAt" <= {now} AND "EnrichmentNextAttemptAt" > "NextAttemptAt"
                    THEN "NextAttemptAt"
                    ELSE "EnrichmentNextAttemptAt"
                END
            WHERE "State" = 0 AND "NextAttemptAt" <= {now}
                AND (("LexicalState" = 0 AND "LexicalNextAttemptAt" > "NextAttemptAt")
                    OR ("EnrichmentState" = 0 AND "EnrichmentNextAttemptAt" > "NextAttemptAt"))
            """, ct);
        _ = policyVersion;
    }
}
