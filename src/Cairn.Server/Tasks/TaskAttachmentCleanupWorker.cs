using Cairn.Server.Data;
using Cairn.Server.Audit;
using Cairn.Server.Files;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed class TaskAttachmentCleanupWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<TaskAttachmentCleanupWorker> logger,
    Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    private const int BatchSize = 100;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using var writer = freeze.TryEnter();
        if (writer is null) return 0;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
        var now = clock.GetUtcNow();
        var totalCleaned = 0;
        IImmutableBlobStore? blobs = null;

        while (!ct.IsCancellationRequested)
        {
            var batch = await db.TaskAttachments.AsNoTracking()
                .Where(a => a.ScopeKind == "staged" && a.ExpiresAt <= now)
                .OrderBy(a => a.ExpiresAt).ThenBy(a => a.Id)
                .Take(BatchSize)
                .Select(a => new { a.Id, a.BlobKey })
                .ToListAsync(ct);

            if (batch.Count == 0)
                break;

            blobs ??= scope.ServiceProvider.GetRequiredService<IImmutableBlobStore>();
            var deletedInBatch = 0;
            foreach (var item in batch)
            {
                var operationId = Guid.NewGuid();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var claimed = await db.TaskAttachments.FromSqlInterpolated($"""
                    SELECT * FROM task_attachments
                    WHERE "Id" = {item.Id} AND "ScopeKind" = 'staged' AND "ExpiresAt" <= {now}
                    FOR UPDATE SKIP LOCKED
                    """).AsNoTracking().SingleOrDefaultAsync(ct);
                if (claimed is null)
                {
                    await transaction.RollbackAsync(ct);
                    continue;
                }

                // Remove the disk blob first. A failed/incomplete blob delete must keep the DB row
                // so the cleanup responsibility is never lost.
                try
                {
                    await blobs.DeleteAsync(claimed.BlobKey, ct);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await transaction.RollbackAsync(ct);
                    var failed = WorkerAudit.Start(operationId, "task-attachment-expiry", "attachment",
                        claimed.Id, clock.GetUtcNow());
                    failed.CompletedAt = clock.GetUtcNow();
                    failed.Outcome = "failed";
                    failed.StatusCode = 503;
                    failed.ReasonCode = "attachment_blob_delete_failed";
                    db.AuditEvents.Add(failed);
                    await db.SaveChangesAsync(ct);
                    continue;
                }

                var deleted = await db.TaskAttachments
                    .Where(a => a.Id == claimed.Id && a.ScopeKind == "staged" && a.ExpiresAt <= now)
                    .ExecuteDeleteAsync(ct);
                if (deleted == 1)
                {
                    db.AuditEvents.Add(WorkerAudit.Start(operationId, "task-attachment-expiry", "attachment",
                        claimed.Id, clock.GetUtcNow()));
                    await db.SaveChangesAsync(ct);
                }
                await transaction.CommitAsync(ct);
                if (deleted != 1) continue;

                deletedInBatch++;
                totalCleaned++;
                await WorkerAudit.CompleteAsync(db, operationId, 200, "allowed", clock.GetUtcNow(), ct);
            }

            if (batch.Count < BatchSize || deletedInBatch == 0)
                break;
        }

        return totalCleaned;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunOnceAsync(stoppingToken);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
        {
            logger.LogWarning(exception, "Initial staged task attachment cleanup failed; will retry on schedule.");
        }

        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (!(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
            {
                logger.LogWarning(exception, "Scheduled staged task attachment cleanup failed.");
            }
        }
    }
}
