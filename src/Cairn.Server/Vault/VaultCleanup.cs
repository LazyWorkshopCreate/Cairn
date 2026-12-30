using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed class VaultCleanup(IServiceScopeFactory scopes, TimeProvider clock, WriteFreeze freeze,
    VaultRuntime runtime, ILogger<VaultCleanup> log) : BackgroundService
{
    internal static async Task Purge(CairnDbContext db, VaultItem item, CancellationToken ct)
    {
        await db.Set<NoteLink>().Where(x => x.ItemId == item.Id).ExecuteDeleteAsync(ct);
        await db.Set<ItemVersion>().Where(x => x.ItemId == item.Id).ExecuteDeleteAsync(ct);
        item.State = "purged";
    }

    internal static async Task Sweep(CairnDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        if (!await db.Set<VaultState>().AnyAsync(ct)) return;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Set<VaultReceipt>().Where(x => x.CreatedAt <= now.AddDays(-1)).ExecuteDeleteAsync(ct);
        await db.Set<VaultAudit>().Where(x => x.CreatedAt <= now.AddDays(-180)).ExecuteDeleteAsync(ct);
        await db.Set<SetupIntent>().Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        await db.Set<ItemVersion>().Where(x => x.ReplacedAt <= now.AddDays(-90)).ExecuteDeleteAsync(ct);
        var expired = await db.Set<VaultItem>().Where(x => x.State == "trashed" && x.DeletedAt <= now.AddDays(-30)).ToListAsync(ct);
        foreach (var item in expired)
        {
            await Purge(db, item, ct);
            item.Revision++;
            db.Add(new VaultAudit { CreatedAt = now, Actor = "system", Action = "purge", ItemId = item.Id, Version = item.Version });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), clock);
        do
        {
            using var lease = freeze.TryEnter();
            if (lease == null) continue;
            await runtime.Gate.WaitAsync(stoppingToken);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await Sweep(scope.ServiceProvider.GetRequiredService<CairnDbContext>(), clock.GetUtcNow(), stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("Vault cleanup deferred."); }
            finally { runtime.Gate.Release(); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
