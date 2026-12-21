using System.Globalization;
using System.Data;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Cairn.Server.Archiving;

public sealed record UpdateRetentionPolicyRequest(
    string Stream,
    bool Enabled,
    int HotRetentionDays,
    int ArchiveRetentionDays,
    int ScheduleHourShanghai,
    int MaxActiveLogFileMb);

public sealed record ArchiveRunRequest(
    string? Stream = "all",
    bool DryRun = false,
    int? HotRetentionDaysOverride = null);

public sealed record StreamRunOutcome(
    string Stream,
    string Label,
    bool DryRun,
    bool SkippedLocked,
    bool SkippedDisabled,
    DateTimeOffset CutoffAt,
    long EligibleDbRows,
    long ArchivedDbRows,
    int BatchesCreated,
    long CompressedBytes,
    int ExpiredBatches,
    int LocalFilesCompressed,
    int LocalFilesExpired,
    string? Error,
    bool SkippedAlreadyCompleted = false,
    bool Partial = false);

public sealed partial class LogArchiveService(
    CairnDbContext db,
    NpgsqlDataSource dataSource,
    DiagnosticFileWriter diagnosticFiles,
    IStagingDiskSpaceProbe diskProbe,
    ShanghaiBusinessClock businessClock,
    TimeProvider clock,
    IConfiguration configuration,
    IOptions<ArchiveOptions> options,
    IServiceScopeFactory scopes,
    ILogger<LogArchiveService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^diagnostics-(\d{4}-\d{2}-\d{2})(\.\d{3})?\.jsonl(\.gz)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticFileRegex();

    public string ArchiveRoot => ArchiveOptions.ResolveArchiveRoot(configuration, options.Value);

    public async Task<Dictionary<string, LogRetentionPolicy>> GetPoliciesAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var stored = await db.LogRetentionPolicies.AsNoTracking().ToDictionaryAsync(p => p.Stream, ct);
        var result = new Dictionary<string, LogRetentionPolicy>(StringComparer.Ordinal);
        foreach (var stream in LogStreamNames.All)
        {
            result[stream] = stored.TryGetValue(stream, out var existing)
                ? existing
                : LogStreamNames.DefaultPolicy(stream, now);
        }
        diagnosticFiles.UpdateMaxActiveFileMb(result[LogStreamNames.DiagnosticLogs].MaxActiveLogFileMb);
        return result;
    }

    public async Task<LogRetentionPolicy> UpdatePolicyAsync(
        UpdateRetentionPolicyRequest req, Guid actorUserId, CancellationToken ct)
    {
        var stream = req.Stream?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!LogStreamNames.IsValid(stream))
            throw new TrackingException(422, "validation_error", "stream");
        if (req.HotRetentionDays is < 1 or > 3650)
            throw new TrackingException(422, "validation_error", "hotRetentionDays");
        if (req.ArchiveRetentionDays is < 7 or > 3650)
            throw new TrackingException(422, "validation_error", "archiveRetentionDays");
        if (req.ScheduleHourShanghai is < 0 or > 23)
            throw new TrackingException(422, "validation_error", "scheduleHourShanghai");
        if (req.MaxActiveLogFileMb is < 1 or > 512)
            throw new TrackingException(422, "validation_error", "maxActiveLogFileMb");

        var now = clock.GetUtcNow();
        var entity = await db.LogRetentionPolicies.SingleOrDefaultAsync(p => p.Stream == stream, ct);
        if (entity is null)
        {
            entity = new LogRetentionPolicy { Stream = stream };
            db.LogRetentionPolicies.Add(entity);
        }
        entity.Enabled = req.Enabled;
        entity.HotRetentionDays = req.HotRetentionDays;
        entity.ArchiveRetentionDays = req.ArchiveRetentionDays;
        entity.ScheduleHourShanghai = req.ScheduleHourShanghai;
        entity.MaxActiveLogFileMb = req.MaxActiveLogFileMb;
        entity.UpdatedAt = now;
        entity.UpdatedBy = actorUserId;
        await db.SaveChangesAsync(ct);

        if (stream == LogStreamNames.DiagnosticLogs)
            diagnosticFiles.UpdateMaxActiveFileMb(entity.MaxActiveLogFileMb);
        return entity;
    }

    public async Task<object> GetStatusAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var policies = await GetPoliciesAsync(ct);
        var batches = await db.LogArchiveBatches.AsNoTracking()
            .OrderByDescending(b => b.StartedAt)
            .ToListAsync(ct);

        var streams = new List<object>(LogStreamNames.All.Length);
        foreach (var stream in LogStreamNames.All)
        {
            var policy = policies[stream];
            var cutoff = now.AddDays(-policy.HotRetentionDays);
            long hotRows;
            DateTimeOffset? oldest;
            long eligible;
            long runningProtected = 0;

            if (stream == LogStreamNames.AuditEvents)
            {
                hotRows = await db.AuditEvents.LongCountAsync(ct);
                oldest = await db.AuditEvents.OrderBy(x => x.OccurredAt).Select(x => (DateTimeOffset?)x.OccurredAt).FirstOrDefaultAsync(ct);
                eligible = await db.AuditEvents.LongCountAsync(x => x.OccurredAt < cutoff, ct);
            }
            else if (stream == LogStreamNames.IndexRuns)
            {
                hotRows = await db.IndexRuns.LongCountAsync(ct);
                oldest = await db.IndexRuns.OrderBy(x => x.StartedAt).Select(x => (DateTimeOffset?)x.StartedAt).FirstOrDefaultAsync(ct);
                eligible = await db.IndexRuns.LongCountAsync(x => x.StartedAt < cutoff && x.Outcome != IndexRunOutcome.Running, ct);
                runningProtected = await db.IndexRuns.LongCountAsync(x => x.Outcome == IndexRunOutcome.Running, ct);
            }
            else if (stream == LogStreamNames.ModelCallAttempts)
            {
                hotRows = await db.ModelCallAttempts.LongCountAsync(ct);
                oldest = await db.ModelCallAttempts.OrderBy(x => x.StartedAt).Select(x => (DateTimeOffset?)x.StartedAt).FirstOrDefaultAsync(ct);
                eligible = await CountEligibleAsync(stream, cutoff, ct);
                runningProtected = await db.ModelCallAttempts.LongCountAsync(x => x.Outcome == "running", ct);
            }
            else
            {
                hotRows = await db.DiagnosticLogs.LongCountAsync(ct);
                oldest = await db.DiagnosticLogs.OrderBy(x => x.OccurredAt).Select(x => (DateTimeOffset?)x.OccurredAt).FirstOrDefaultAsync(ct);
                eligible = await db.DiagnosticLogs.LongCountAsync(x => x.OccurredAt < cutoff, ct);
            }

            var streamBatches = batches.Where(b => b.Stream == stream).ToList();
            var activeArchived = streamBatches.Where(b => b.Status == "archived").ToList();
            var lastBatch = streamBatches.FirstOrDefault();

            streams.Add(new
            {
                stream,
                label = LogStreamNames.Label(stream),
                policy = new
                {
                    policy.Enabled,
                    policy.HotRetentionDays,
                    policy.ArchiveRetentionDays,
                    policy.ScheduleHourShanghai,
                    policy.MaxActiveLogFileMb,
                    policy.UpdatedAt
                },
                hotRowCount = hotRows,
                oldestHotTimestamp = oldest,
                eligibleForArchiveCount = eligible,
                runningProtectedCount = runningProtected,
                activeArchiveBatches = activeArchived.Count,
                archiveTotalBytes = activeArchived.Sum(b => b.CompressedBytes),
                lastBatch = lastBatch is null ? null : new
                {
                    lastBatch.Id,
                    lastBatch.Status,
                    lastBatch.TriggerKind,
                    lastBatch.StartedAt,
                    lastBatch.CompletedAt,
                    lastBatch.RecordCount,
                    lastBatch.CompressedBytes,
                    lastBatch.ErrorMessage
                }
            });
        }

        var localDiag = diagnosticFiles.InspectStorage();
        Directory.CreateDirectory(ArchiveRoot);
        var freeDiskBytes = diskProbe.GetAvailableFreeSpace(ArchiveRoot);

        return new
        {
            asOf = now,
            archiveRootPath = ArchiveRoot,
            freeDiskBytes,
            minFreeDiskBytes = options.Value.MinFreeDiskBytes,
            localDiagnosticFiles = new
            {
                directory = diagnosticFiles.LogDirectory,
                activeFiles = localDiag.ActiveFiles,
                compressedFiles = localDiag.CompressedFiles,
                totalBytes = localDiag.TotalBytes
            },
            streams
        };
    }

    public Task<IReadOnlyList<StreamRunOutcome>> RunAsync(ArchiveRunRequest req, string triggerKind,
        Guid? triggeredByUserId, CancellationToken ct) => RunAsync(req, triggerKind, triggeredByUserId, ct, null);

    internal async Task<IReadOnlyList<StreamRunOutcome>> RunAsync(ArchiveRunRequest req, string triggerKind,
        Guid? triggeredByUserId, CancellationToken ct, Action<string>? afterPublish,
        DateOnly? plannedDate = null)
    {
        var requested = string.IsNullOrWhiteSpace(req.Stream) ? "all" : req.Stream.Trim().ToLowerInvariant();
        if (requested != "all" && !LogStreamNames.IsValid(requested))
            throw new TrackingException(422, "validation_error", "stream");
        if (req.HotRetentionDaysOverride is < 0 or > 3650)
            throw new TrackingException(422, "validation_error", "hotRetentionDaysOverride");

        var targets = requested == "all" ? LogStreamNames.All : [requested];
        var policies = await GetPoliciesAsync(ct);
        var results = new List<StreamRunOutcome>(targets.Length);
        var deferIndexRuns = false;

        foreach (var stream in targets)
        {
            var policy = policies[stream];
            if (triggerKind == "scheduled" && !policy.Enabled)
            {
                results.Add(new StreamRunOutcome(
                    stream, LogStreamNames.Label(stream), req.DryRun, false, true,
                    clock.GetUtcNow().AddDays(-policy.HotRetentionDays), 0, 0, 0, 0, 0, 0, 0, null));
                continue;
            }
            var effectiveHotDays = req.HotRetentionDaysOverride ?? policy.HotRetentionDays;
            if (requested == "all" && !req.DryRun && deferIndexRuns && stream == LogStreamNames.IndexRuns)
            {
                // Keep unarchived model_call_attempts.IndexRunId intact instead of triggering ON DELETE SET NULL.
                results.Add(new StreamRunOutcome(
                    stream, LogStreamNames.Label(stream), false, false, false,
                    clock.GetUtcNow().AddDays(-effectiveHotDays), 0, 0, 0, 0, 0, 0, 0,
                    "deferred_model_call_attempts_partial", Partial: true));
                continue;
            }
            var outcome = await RunStreamAsync(stream, policy, effectiveHotDays, req.DryRun, triggerKind,
                triggeredByUserId, ct, afterPublish, plannedDate);
            if (requested == "all" && !req.DryRun && stream == LogStreamNames.ModelCallAttempts && outcome.Partial)
                deferIndexRuns = true;
            results.Add(outcome);
        }
        return results;
    }

    /// <summary>
    /// True when a scheduled run for an earlier Shanghai business date never completed. The worker
    /// uses this to keep a stream eligible before today's archive hour so a failure that crossed
    /// midnight resumes (SOL-R2-11).
    /// </summary>
    internal async Task<bool> HasOutstandingScheduledRunAsync(string stream, DateOnly plannedDate, CancellationToken ct)
    {
        try
        {
            return await db.LogArchiveRunStates.AsNoTracking()
                .AnyAsync(x => x.Stream == stream && x.ScheduledDate < plannedDate && x.State != "completed", ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error,
                "Outstanding scheduled archive dates could not be read for stream {Stream}.", stream);
            return false;
        }
    }

    /// <summary>
    /// Returns the newest scheduled date before <paramref name="today"/> that never completed. The
    /// scheduler recovers that date before today's hour so the run does not claim or complete today
    /// (SOL-R3-07).
    /// </summary>
    internal async Task<DateOnly?> LatestOutstandingEarlierDateAsync(string stream, DateOnly today, CancellationToken ct)
    {
        try
        {
            return await db.LogArchiveRunStates.AsNoTracking()
                .Where(x => x.Stream == stream && x.ScheduledDate < today && x.State != "completed")
                .OrderByDescending(x => x.ScheduledDate)
                .Select(x => (DateOnly?)x.ScheduledDate)
                .FirstOrDefaultAsync(ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error,
                "Outstanding scheduled archive dates could not be read for stream {Stream}.", stream);
            return null;
        }
    }

    public async Task<object> VerifyBatchAsync(Guid batchId, CancellationToken ct)
    {
        var batch = await db.LogArchiveBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == batchId, ct)
            ?? throw new TrackingException(404, "not_found");

        if (batch.Status != "archived" || string.IsNullOrWhiteSpace(batch.RelativePath))
        {
            return new
            {
                batchId = batch.Id,
                batch.Stream,
                batch.Status,
                exists = false,
                sha256Match = false,
                gzipValid = false,
                verifiedLines = 0L,
                expectedRecords = batch.RecordCount,
                actualBytes = 0L,
                expectedBytes = batch.CompressedBytes
            };
        }

        var fullPath = ResolveSafeArchivePath(batch.RelativePath);
        if (!File.Exists(fullPath))
        {
            return new
            {
                batchId = batch.Id,
                batch.Stream,
                batch.Status,
                exists = false,
                sha256Match = false,
                gzipValid = false,
                verifiedLines = 0L,
                expectedRecords = batch.RecordCount,
                actualBytes = 0L,
                expectedBytes = batch.CompressedBytes
            };
        }

        var actualBytes = new FileInfo(fullPath).Length;
        string actualHash;
        await using (var fs = File.OpenRead(fullPath))
        {
            var hashBytes = await SHA256.HashDataAsync(fs, ct);
            actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
        var shaMatch = string.Equals(actualHash, batch.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase);

        var gzipValid = false;
        long verifiedLines = 0;
        try
        {
            await using var fs = File.OpenRead(fullPath);
            await using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var reader = new StreamReader(gz, Encoding.UTF8);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    verifiedLines++;
            }
            gzipValid = true;
        }
        catch
        {
            gzipValid = false;
        }

        return new
        {
            batchId = batch.Id,
            batch.Stream,
            batch.Status,
            exists = true,
            sha256Match = shaMatch,
            actualSha256 = actualHash,
            expectedSha256 = batch.Sha256?.Trim(),
            gzipValid,
            verifiedLines,
            expectedRecords = batch.RecordCount,
            actualBytes,
            expectedBytes = batch.CompressedBytes
        };
    }

    public async Task<(string FullPath, string FileName)> ResolveDownloadAsync(Guid batchId, CancellationToken ct)
    {
        var batch = await db.LogArchiveBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == batchId, ct)
            ?? throw new TrackingException(404, "not_found");
        if (batch.Status != "archived" || string.IsNullOrWhiteSpace(batch.RelativePath))
            throw new TrackingException(404, "archive_not_available");
        var fullPath = ResolveSafeArchivePath(batch.RelativePath);
        if (!File.Exists(fullPath))
            throw new TrackingException(404, "archive_file_missing");
        return (fullPath, Path.GetFileName(fullPath));
    }

    private async Task<StreamRunOutcome> RunStreamAsync(
        string stream,
        LogRetentionPolicy policy,
        int effectiveHotDays,
        bool dryRun,
        string triggerKind,
        Guid? triggeredByUserId,
        CancellationToken ct,
        Action<string>? afterPublish,
        DateOnly? plannedDate = null)
    {
        var now = clock.GetUtcNow();
        var cutoff = now.AddDays(-effectiveHotDays);
        var expireCutoff = now.AddDays(-policy.ArchiveRetentionDays);

        if (dryRun)
        {
            var eligible = await CountEligibleAsync(stream, cutoff, ct);
            var expirableBatches = await db.LogArchiveBatches.AsNoTracking()
                .CountAsync(b => b.Stream == stream && b.Status == "archived"
                    && (b.CompletedAt ?? b.StartedAt) < expireCutoff, ct);
            var (localToCompress, localToExpire) = stream == LogStreamNames.DiagnosticLogs
                ? InspectLocalDiagnosticRotation(policy.ArchiveRetentionDays)
                : (0, 0);
            return new StreamRunOutcome(
                stream, LogStreamNames.Label(stream), true, false, false, cutoff,
                eligible, 0, 0, 0, expirableBatches, localToCompress, localToExpire, null);
        }

        // Acquire PostgreSQL session advisory lock to prevent concurrent archive runs on the same stream.
        await using var lockConn = await dataSource.OpenConnectionAsync(ct);
        var lockKey = $"cairn_log_archive:{stream}";
        bool locked;
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtext(@k))", lockConn))
        {
            lockCmd.Parameters.AddWithValue("k", lockKey);
            locked = (bool)(await lockCmd.ExecuteScalarAsync(ct) ?? false);
        }
        if (!locked)
        {
            return new StreamRunOutcome(
                stream, LogStreamNames.Label(stream), false, true, false, cutoff,
                0, 0, 0, 0, 0, 0, 0, null);
        }

        // Pending commit markers left by an ambiguous COMMIT are reconciled before any new batch is
        // archived, while the stream advisory lock makes the decision single-writer (SOL-R2-02).
        try
        {
            await ReconcilePendingCommitsAsync(stream, lockConn, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error,
                "Pending log archive commits could not be reconciled for stream {Stream}; retaining them.", stream);
        }

        // Scheduled runs are claimed per (stream, scheduled Shanghai business date) inside the
        // stream advisory lock. The durable row is what makes "today already done" independent of
        // batch timestamps, of zero-row runs and of the local clock crossing midnight (SOL-R1-18).
        // The planned date is captured by the scheduler so a tick that spans midnight still claims
        // the date it evaluated (SOL-R2-11).
        var runAttemptId = Guid.NewGuid();
        DateOnly? scheduledDate = triggerKind == "scheduled" ? plannedDate ?? businessClock.Today : null;
        DateOnly? claimedDate = null;
        var recoveringEarlierDates = false;
        if (scheduledDate is DateOnly claimDate)
        {
            var existing = await db.LogArchiveRunStates.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Stream == stream && x.ScheduledDate == claimDate, ct);
            var hasEarlierUnfinished = await HasOutstandingScheduledRunAsync(stream, claimDate, ct);
            var shanghaiNow = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
            var today = businessClock.Today;
            if (existing?.State == "completed")
            {
                if (!hasEarlierUnfinished)
                {
                    return new StreamRunOutcome(
                        stream, LogStreamNames.Label(stream), false, false, false, cutoff,
                        0, 0, 0, 0, 0, 0, 0, null, SkippedAlreadyCompleted: true);
                }
                // Today's date is already closed but an earlier unfinished date remains (for example
                // its completion update failed). Retry only the earlier dates without touching
                // today's completed row (SOL-R3-07).
                recoveringEarlierDates = true;
            }
            else if (claimDate >= today && shanghaiNow.Hour < policy.ScheduleHourShanghai)
            {
                // Before the configured hour a scheduled call may only recover an outstanding prior
                // date. It must never create or complete today's row early (SOL-R3-07).
                if (!hasEarlierUnfinished)
                {
                    return new StreamRunOutcome(
                        stream, LogStreamNames.Label(stream), false, false, false, cutoff,
                        0, 0, 0, 0, 0, 0, 0, null, SkippedAlreadyCompleted: true);
                }
                recoveringEarlierDates = true;
            }
            else
            {
                // A stale "running" row means a previous attempt crashed mid-run; claiming it again
                // is the recovery path, and a "failed" row resumes on the next tick.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO log_archive_run_states
                        ("Stream", "ScheduledDate", "State", "AttemptId", "StartedAt", "CompletedAt", "LastError")
                    VALUES ({stream}, {claimDate}, 'running', {runAttemptId}, {now}, NULL, NULL)
                    ON CONFLICT ("Stream", "ScheduledDate") DO UPDATE SET
                        "State" = 'running', "AttemptId" = EXCLUDED."AttemptId",
                        "StartedAt" = EXCLUDED."StartedAt", "CompletedAt" = NULL, "LastError" = NULL
                    """, ct);
                claimedDate = claimDate;
            }
        }

        string? uncommittedArchivePath = null;
        string? uncommittedArchiveRelativePath = null;
        Guid? uncommittedBatchId = null;
        // Distinguishes "never reached COMMIT" (rollback is authoritative) from "COMMIT outcome
        // unknown" (the server may still make the batch visible later) — SOL-R2-02.
        var commitAttempted = false;
        IDbContextTransaction? currentTransaction = null;
        try
        {
            Directory.CreateDirectory(ArchiveRoot);
            var freeBytes = diskProbe.GetAvailableFreeSpace(ArchiveRoot);
            if (freeBytes is long available && available < options.Value.MinFreeDiskBytes)
            {
                var errMsg = $"Insufficient disk space for archiving: available={available} B, required>={options.Value.MinFreeDiskBytes} B.";
                db.LogArchiveBatches.Add(new LogArchiveBatch
                {
                    Stream = stream,
                    TriggerKind = triggerKind,
                    TriggeredByUserId = triggeredByUserId,
                    Status = "failed",
                    StartedAt = now,
                    CompletedAt = clock.GetUtcNow(),
                    CutoffAt = cutoff,
                    ErrorMessage = errMsg
                });
                await db.SaveChangesAsync(ct);
                if (scheduledDate is DateOnly diskDate)
                    await MarkRunStateAsync(stream, diskDate, runAttemptId, "failed", errMsg, ct);
                return new StreamRunOutcome(
                    stream, LogStreamNames.Label(stream), false, false, false, cutoff,
                    0, 0, 0, 0, 0, 0, 0, errMsg);
            }

            var initialEligible = await CountEligibleAsync(stream, cutoff, ct);
            var batchSize = Math.Clamp(options.Value.BatchSize, 100, 10_000);
            var maxBatches = Math.Clamp(options.Value.MaxBatchesPerRun, 1, 200);
            long totalArchived = 0;
            long totalCompressed = 0;
            var batchesCreated = 0;

            for (var b = 0; b < maxBatches; b++)
            {
                commitAttempted = false;
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
                currentTransaction = transaction;
                var (ids, lines, minTs, maxTs) = await ExtractBatchAsync(stream, cutoff, batchSize, ct);
                if (ids.Count == 0) break;

                var batchId = Guid.NewGuid();
                var batchStart = clock.GetUtcNow();
                var minDateTag = minTs.ToUniversalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var maxDateTag = maxTs.ToUniversalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var relDir = Path.Combine(stream, minTs.ToUniversalTime().ToString("yyyy", CultureInfo.InvariantCulture),
                    minTs.ToUniversalTime().ToString("MM", CultureInfo.InvariantCulture));
                var fileName = $"{stream}-{minDateTag}-{maxDateTag}-{batchId.ToString("N")[..8]}.jsonl.gz";
                var relPath = Path.Combine(relDir, fileName).Replace('\\', '/');
                var fullPath = ResolveSafeArchivePath(relPath);
                var archiveDirectory = Path.GetDirectoryName(fullPath)!;
                Directory.CreateDirectory(archiveDirectory);

                var tempPath = fullPath + ".tmp";
                long rawBytes = 0;
                long compressedBytes = 0;
                string sha256;
                try
                {
                    await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
                    {
                        await using (var gz = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true))
                        {
                            foreach (var line in lines)
                            {
                                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                                rawBytes += bytes.Length;
                                await gz.WriteAsync(bytes, ct);
                            }
                        }
                        fs.Flush(flushToDisk: true);
                    }
                    compressedBytes = new FileInfo(tempPath).Length;
                    await using (var verifyRead = File.OpenRead(tempPath))
                    {
                        sha256 = Convert.ToHexString(await SHA256.HashDataAsync(verifyRead, ct)).ToLowerInvariant();
                    }

                    // Insert the ledger row and publish the durable pending-reconciliation marker
                    // BEFORE the final package becomes visible. A process exit between the batch
                    // save and COMMIT then leaves a marker that can resolve the package instead of
                    // an untracked .jsonl.gz with no ledger or marker (SOL-R3-06).
                    db.LogArchiveBatches.Add(new LogArchiveBatch
                    {
                        Id = batchId,
                        Stream = stream,
                        TriggerKind = triggerKind,
                        TriggeredByUserId = triggeredByUserId,
                        Status = "archived",
                        StartedAt = batchStart,
                        CompletedAt = clock.GetUtcNow(),
                        CutoffAt = cutoff,
                        MinTimestamp = minTs,
                        MaxTimestamp = maxTs,
                        RecordCount = ids.Count,
                        RawBytes = rawBytes,
                        CompressedBytes = compressedBytes,
                        Sha256 = sha256,
                        RelativePath = relPath
                    });
                    await db.SaveChangesAsync(ct);
                    uncommittedArchivePath = fullPath;
                    uncommittedArchiveRelativePath = relPath;
                    uncommittedBatchId = batchId;
                    var xid = await QueryCurrentTransactionIdAsync(ct);
                    await WritePendingCommitMarkerAsync(batchId, xid, relPath, stream, ct);

                    File.Move(tempPath, fullPath, overwrite: false);
                    var archiveRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ArchiveRoot));
                    for (string? directory = archiveDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
                    {
                        AuditJournal.FlushDirectory(directory);
                        if (directory == archiveRoot) break;
                    }
                    if (Path.GetDirectoryName(archiveRoot) is { } parent) AuditJournal.FlushDirectory(parent);
                    if (stream == LogStreamNames.ModelCallAttempts)
                    {
                        afterPublish?.Invoke(fullPath);
                        await VerifySealedArchiveAsync(fullPath, sha256, ids.Count, ct);
                    }
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(cleanupError,
                            "Temporary log archive file could not be removed for stream {Stream}.", stream);
                    }
                    throw;
                }

                await DeleteIdsInChunksAsync(stream, ids, ct);
                commitAttempted = true;
                await transaction.CommitAsync(ct);
                RemovePendingCommitMarker(batchId);
                currentTransaction = null;
                uncommittedArchivePath = null;
                uncommittedArchiveRelativePath = null;
                uncommittedBatchId = null;

                totalArchived += ids.Count;
                totalCompressed += compressedBytes;
                batchesCreated++;
                if (ids.Count < batchSize) break;
            }

            // Expire old archive batches past ArchiveRetentionDays
            var expiredCount = await ExpireArchiveBatchesAsync(stream, expireCutoff, ct);

            // Rotate/compress/expire local diagnostic log files
            var localCompressed = 0;
            var localExpired = 0;
            if (stream == LogStreamNames.DiagnosticLogs)
            {
                (localCompressed, localExpired) = await RotateLocalDiagnosticFilesAsync(policy.ArchiveRetentionDays, ct);
            }

            // Only a fully drained, successful round (archive + expiry + rotation) closes the business day.
            // If MaxBatchesPerRun was hit while eligible rows remain, mark the day as "partial" so
            // the next tick resumes draining the backlog instead of silently skipping the rest of the day.
            var partial = batchesCreated >= maxBatches && await HasEligibleAsync(stream, cutoff, ct);
            if (claimedDate is DateOnly completedDate)
            {
                if (partial)
                {
                    await MarkRunStateAsync(stream, completedDate, runAttemptId, "partial", null, ct);
                }
                else
                {
                    await MarkRunStateAsync(stream, completedDate, runAttemptId, "completed", null, ct);
                    await CompleteEarlierRunStatesAsync(stream, completedDate, runAttemptId, ct);
                }
            }
            else if (recoveringEarlierDates && scheduledDate is DateOnly todayDate && !partial)
            {
                // Close only the still-unfinished earlier dates once backlog is drained.
                await CompleteEarlierRunStatesAsync(stream, todayDate, runAttemptId, ct);
            }

            return new StreamRunOutcome(
                stream, LogStreamNames.Label(stream), false, false, false, cutoff,
                initialEligible, totalArchived, batchesCreated, totalCompressed,
                expiredCount, localCompressed, localExpired, null, Partial: partial);
        }
        catch (Exception ex)
        {
            // A failed batch must not be re-saved as archived by the completion ledger insert.
            db.ChangeTracker.Clear();
            if (uncommittedArchivePath is not null)
            {
                if (!commitAttempted)
                {
                    // The batch never reached COMMIT. Roll the still-open transaction back and
                    // delete the orphan package only when the ledger independently confirms the
                    // batch is not archived.
                    if (currentTransaction is not null)
                    {
                        try { await currentTransaction.RollbackAsync(CancellationToken.None); }
                        catch { /* disposal also rolls an uncommitted transaction back */ }
                    }
                    var committed = uncommittedBatchId is Guid pendingId
                        ? await TryVerifyBatchCommittedAsync(pendingId)
                        : null;
                    if (committed == false)
                    {
                        // Never drop the reconciliation marker when the package itself could not be
                        // deleted: a later run must still see the marker and retry (SOL-R3-06).
                        if (DeleteUncommittedPackage(uncommittedArchivePath, stream)
                            && uncommittedBatchId is Guid failedBatchId)
                        {
                            RemovePendingCommitMarker(failedBatchId);
                        }
                    }
                    else
                    {
                        // The rollback happened, but the ledger check could not confirm it. Keep the
                        // package and record a pending marker so the next run resolves it instead of
                        // leaving an untracked file behind.
                        if (uncommittedBatchId is Guid pendingBatch && uncommittedArchiveRelativePath is not null)
                        {
                            try
                            {
                                await WritePendingCommitMarkerAsync(pendingBatch, null, uncommittedArchiveRelativePath,
                                    stream, CancellationToken.None);
                            }
                            catch (Exception markerError) when (markerError is IOException or UnauthorizedAccessException)
                            {
                                logger.LogWarning(markerError,
                                    "Pending reconciliation marker could not be recorded for stream {Stream}.", stream);
                            }
                        }
                        logger.LogWarning(
                            "Keeping log archive package {Path} for stream {Stream}: the rollback or ledger check was inconclusive.",
                            uncommittedArchivePath, stream);
                    }
                }
                else
                {
                    // COMMIT was attempted and its outcome is unknown (timeout, dropped connection).
                    // An ordinary read-back can legitimately miss a commit the original backend is
                    // still finishing, so the package and its pending marker are always retained and
                    // a later run reconciles them (SOL-R2-02).
                    logger.LogWarning(
                        "Keeping log archive package {Path} for stream {Stream}: the commit outcome is unknown and the next run will reconcile it.",
                        uncommittedArchivePath, stream);
                }
            }
            logger.LogError(ex, "Log archive run failed for stream {Stream}", stream);
            if (claimedDate is DateOnly failedDate)
                await MarkRunStateAsync(stream, failedDate, runAttemptId, "failed",
                    DiagnosticSanitizer.TruncateChars(ex.Message, 1000), CancellationToken.None);
            try
            {
                db.LogArchiveBatches.Add(new LogArchiveBatch
                {
                    Stream = stream,
                    TriggerKind = triggerKind,
                    TriggeredByUserId = triggeredByUserId,
                    Status = "failed",
                    StartedAt = now,
                    CompletedAt = clock.GetUtcNow(),
                    CutoffAt = cutoff,
                    ErrorMessage = DiagnosticSanitizer.TruncateChars(ex.Message, 1000)
                });
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch { /* ignore secondary failure */ }

            return new StreamRunOutcome(
                stream, LogStreamNames.Label(stream), false, false, false, cutoff,
                0, 0, 0, 0, 0, 0, 0, ex.Message);
        }
        finally
        {
            try
            {
                await using var unlockCmd = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@k))", lockConn);
                unlockCmd.Parameters.AddWithValue("k", lockKey);
                await unlockCmd.ExecuteScalarAsync(CancellationToken.None);
            }
            catch { /* connection close also releases session advisory lock */ }
        }
    }

    private async Task MarkRunStateAsync(string stream, DateOnly date, Guid attemptId, string state,
        string? error, CancellationToken ct)
    {
        try
        {
            await db.LogArchiveRunStates
                .Where(x => x.Stream == stream && x.ScheduledDate == date && x.AttemptId == attemptId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, state)
                    .SetProperty(x => x.CompletedAt, state == "completed" ? clock.GetUtcNow() : (DateTimeOffset?)null)
                    .SetProperty(x => x.LastError, error), CancellationToken.None);
        }
        catch (Exception markError)
        {
            logger.LogWarning(markError,
                "Scheduled archive run state could not be marked {State} for stream {Stream} on {Date}.",
                state, stream, date);
        }
    }

    /// <summary>
    /// Marks every earlier business date that never completed as completed. The successful round
    /// archives everything older than its cutoff regardless of which business day started it, so a
    /// failed run that crossed midnight is resolved by the current date's success (SOL-R2-11).
    /// </summary>
    private async Task CompleteEarlierRunStatesAsync(string stream, DateOnly completedDate, Guid attemptId,
        CancellationToken ct)
    {
        try
        {
            await db.LogArchiveRunStates
                .Where(x => x.Stream == stream && x.ScheduledDate < completedDate
                    && x.State != "completed" && x.AttemptId != attemptId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, "completed")
                    .SetProperty(x => x.CompletedAt, clock.GetUtcNow())
                    .SetProperty(x => x.LastError, (string?)null), ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error,
                "Earlier scheduled archive dates could not be closed for stream {Stream}.", stream);
        }
    }

    /// <summary>
    /// Captures the current PostgreSQL transaction id so a later reconciliation can ask the server
    /// whether the batch transaction committed, aborted or is still running (SOL-R2-02).
    /// </summary>
    private async Task<string?> QueryCurrentTransactionIdAsync(CancellationToken ct)
    {
        try
        {
            var connection = db.Database.GetDbConnection();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_current_xact_id()::text";
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            return await command.ExecuteScalarAsync(ct) as string;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or NotSupportedException)
        {
            logger.LogWarning(error,
                "Log archive transaction id could not be captured; the pending marker will rely on the batch ledger.");
            return null;
        }
    }

    private string PendingCommitDirectory =>
        Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ArchiveRoot)), ".pending");

    private sealed record PendingArchiveCommit(Guid BatchId, string? Xid, string RelativePath, string Stream);

    /// <summary>
    /// Persists the durable "this package may or may not be committed" marker next to the archive
    /// packages. It is written before COMMIT and removed once the commit returns cleanly, so a
    /// process that dies or loses its acknowledgement leaves a reconcilable record (SOL-R2-02).
    /// </summary>
    private async Task WritePendingCommitMarkerAsync(Guid batchId, string? xid, string relativePath,
        string stream, CancellationToken ct)
    {
        var directory = PendingCommitDirectory;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{batchId:N}.json");
        var temporary = path + ".tmp";
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new PendingArchiveCommit(batchId, xid, relativePath, stream), JsonOptions);
        try
        {
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await file.WriteAsync(payload, ct);
                await file.FlushAsync(ct);
            }
            File.Move(temporary, path, overwrite: true);
            AuditJournal.FlushDirectory(directory);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void RemovePendingCommitMarker(Guid batchId)
    {
        try
        {
            var path = Path.Combine(PendingCommitDirectory, $"{batchId:N}.json");
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error,
                "Pending archive reconciliation marker for batch {BatchId} could not be removed.", batchId);
        }
    }

    private bool DeleteUncommittedPackage(string fullPath, string stream)
    {
        try
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
            return true;
        }
        catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(cleanupError,
                "Uncommitted log archive file could not be removed for stream {Stream}.", stream);
            return false;
        }
    }

    /// <summary>
    /// Resolves the packages recorded by pending markers for one stream. Both the PostgreSQL
    /// transaction status and the batch ledger are consulted; a still-running transaction, an
    /// unreadable check or a missing read-back keeps both the package and the marker so a later run
    /// can decide once the outcome is definitive (SOL-R2-02).
    /// </summary>
    private async Task ReconcilePendingCommitsAsync(string stream, NpgsqlConnection connection, CancellationToken ct)
    {
        var directory = PendingCommitDirectory;
        if (!Directory.Exists(directory)) return;

        foreach (var path in Directory.EnumerateFiles(directory, "*.json").ToArray())
        {
            PendingArchiveCommit? pending;
            try
            {
                pending = JsonSerializer.Deserialize<PendingArchiveCommit>(await File.ReadAllBytesAsync(path, ct), JsonOptions);
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                logger.LogWarning(error,
                    "Pending archive reconciliation marker {Path} is unreadable and was kept.", path);
                continue;
            }
            if (pending is null || pending.Stream != stream) continue;

            // A marker written without a transaction id carries no proof that the transaction
            // rolled back, so a missing ledger row alone must never authorize deleting the package.
            if (string.IsNullOrWhiteSpace(pending.Xid))
            {
                logger.LogInformation(
                    "Log archive package {Path} for stream {Stream} stays pending: the marker has no recorded transaction id.",
                    pending.RelativePath, stream);
                continue;
            }

            var (xactStatus, xactReadable) = await QueryTransactionStatusAsync(connection, pending.Xid, ct);
            var ledgerArchived = await TryVerifyBatchCommittedAsync(pending.BatchId);

            if (ledgerArchived == true || xactStatus == "committed")
            {
                // The batch is visible: keep the intact package and drop only the marker.
                RemovePendingCommitMarker(pending.BatchId);
                continue;
            }
            if (xactStatus == "aborted")
            {
                // Only a definitively aborted transaction plus a readable, absent ledger row permits
                // deleting the package; the marker is cleared only once that delete succeeds.
                if (ledgerArchived == false && TryDeletePendingPackage(pending, stream))
                    RemovePendingCommitMarker(pending.BatchId);
                continue;
            }
            if (xactReadable && xactStatus is null && ledgerArchived == false)
            {
                // A valid but truncated/ancient xid8 has no status. The same-database ledger is then
                // the only evidence, and it must be readable and absent before cleanup.
                if (TryDeletePendingPackage(pending, stream))
                    RemovePendingCommitMarker(pending.BatchId);
                continue;
            }
            logger.LogInformation(
                "Log archive package {Path} for stream {Stream} stays pending reconciliation (xact={Status}, ledger={Ledger}).",
                pending.RelativePath, stream, xactStatus ?? "unknown",
                ledgerArchived is null ? "unreadable" : ledgerArchived.Value ? "archived" : "absent");
        }
    }

    private bool TryDeletePendingPackage(PendingArchiveCommit pending, string stream)
    {
        try
        {
            var fullPath = ResolveSafeArchivePath(pending.RelativePath);
            if (File.Exists(fullPath)) File.Delete(fullPath);
            logger.LogWarning(
                "Removed uncommitted log archive package {Path} for stream {Stream} during reconciliation.",
                fullPath, stream);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning(error,
                "Uncommitted log archive package {Path} could not be removed during reconciliation.", pending.RelativePath);
            return false;
        }
    }

    /// <summary>
    /// Returns the PostgreSQL outcome for a recorded transaction id. A null status with a readable
    /// result means the xid was truncated or unknown; the caller then relies on the ledger alone.
    /// </summary>
    private async Task<(string? Status, bool Readable)> QueryTransactionStatusAsync(
        NpgsqlConnection connection, string? xid, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(xid)) return (null, true);
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_xact_status(CAST(@xid AS xid8))::text", connection);
            command.Parameters.AddWithValue("xid", xid);
            return (await command.ExecuteScalarAsync(ct) as string, true);
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException)
        {
            logger.LogWarning(error, "Archive transaction status for {Xid} could not be read.", xid);
            return (null, false);
        }
    }

    /// <summary>
    /// Verifies the ledger with a fresh <see cref="CairnDbContext"/> so a stale change tracker
    /// or a connection that lost its commit acknowledgement cannot fake the result. Returns null
    /// when the check itself failed (unknown outcome), which callers must treat as "keep the file".
    /// </summary>
    private async Task<bool?> TryVerifyBatchCommittedAsync(Guid batchId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var scope = scopes.CreateAsyncScope();
            var check = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
            return await check.LogArchiveBatches.AsNoTracking()
                .AnyAsync(x => x.Id == batchId && x.Status == "archived", timeout.Token);
        }
        catch (Exception verifyError)
        {
            logger.LogWarning(verifyError,
                "Log archive batch {BatchId} commit outcome could not be verified.", batchId);
            return null;
        }
    }

    private Task<long> CountEligibleAsync(string stream, DateTimeOffset cutoff, CancellationToken ct) => stream switch
    {
        LogStreamNames.AuditEvents => db.AuditEvents.LongCountAsync(x => x.OccurredAt < cutoff, ct),
        LogStreamNames.IndexRuns => db.IndexRuns.LongCountAsync(x => x.StartedAt < cutoff && x.Outcome != IndexRunOutcome.Running, ct),
        LogStreamNames.DiagnosticLogs => db.DiagnosticLogs.LongCountAsync(x => x.OccurredAt < cutoff, ct),
        LogStreamNames.ModelCallAttempts => db.ModelCallAttempts.LongCountAsync(x => x.StartedAt < cutoff && x.Outcome != "running", ct),
        _ => Task.FromResult(0L)
    };

    private Task<bool> HasEligibleAsync(string stream, DateTimeOffset cutoff, CancellationToken ct) => stream switch
    {
        LogStreamNames.AuditEvents => db.AuditEvents.AnyAsync(x => x.OccurredAt < cutoff, ct),
        LogStreamNames.IndexRuns => db.IndexRuns.AnyAsync(x => x.StartedAt < cutoff && x.Outcome != IndexRunOutcome.Running, ct),
        LogStreamNames.DiagnosticLogs => db.DiagnosticLogs.AnyAsync(x => x.OccurredAt < cutoff, ct),
        LogStreamNames.ModelCallAttempts => db.ModelCallAttempts.AnyAsync(x => x.StartedAt < cutoff && x.Outcome != "running", ct),
        _ => Task.FromResult(false)
    };

    private async Task<(List<Guid> Ids, List<string> Lines, DateTimeOffset MinTs, DateTimeOffset MaxTs)> ExtractBatchAsync(
        string stream, DateTimeOffset cutoff, int limit, CancellationToken ct)
    {
        var ids = new List<Guid>(limit);
        var lines = new List<string>(limit);
        DateTimeOffset minTs = default;
        DateTimeOffset maxTs = default;

        if (stream == LogStreamNames.AuditEvents)
        {
            var rows = await db.AuditEvents.AsNoTracking()
                .Where(x => x.OccurredAt < cutoff)
                .OrderBy(x => x.OccurredAt).ThenBy(x => x.Id)
                .Take(limit)
                .ToListAsync(ct);
            if (rows.Count == 0) return (ids, lines, minTs, maxTs);
            minTs = rows[0].OccurredAt;
            maxTs = rows[^1].OccurredAt;
            foreach (var r in rows)
            {
                ids.Add(r.Id);
                r.ClientId = AuditMiddleware.SafeClientId(r.ClientId);
                r.Path = AuditMiddleware.SafeHistoricalPath(r.Path);
                lines.Add(JsonSerializer.Serialize(r, JsonOptions));
            }
        }
        else if (stream == LogStreamNames.IndexRuns)
        {
            var rows = await db.IndexRuns.AsNoTracking()
                .Where(x => x.StartedAt < cutoff && x.Outcome != IndexRunOutcome.Running)
                .OrderBy(x => x.StartedAt).ThenBy(x => x.Id)
                .Take(limit)
                .ToListAsync(ct);
            if (rows.Count == 0) return (ids, lines, minTs, maxTs);
            minTs = rows[0].StartedAt;
            maxTs = rows[^1].StartedAt;
            foreach (var r in rows)
            {
                ids.Add(r.Id);
                lines.Add(JsonSerializer.Serialize(r, JsonOptions));
            }
        }
        else if (stream == LogStreamNames.DiagnosticLogs)
        {
            var rows = await db.DiagnosticLogs.AsNoTracking()
                .Where(x => x.OccurredAt < cutoff)
                .OrderBy(x => x.OccurredAt).ThenBy(x => x.Id)
                .Take(limit)
                .ToListAsync(ct);
            if (rows.Count == 0) return (ids, lines, minTs, maxTs);
            minTs = rows[0].OccurredAt;
            maxTs = rows[^1].OccurredAt;
            foreach (var r in rows)
            {
                ids.Add(r.Id);
                lines.Add(JsonSerializer.Serialize(r, JsonOptions));
            }
        }
        else if (stream == LogStreamNames.ModelCallAttempts)
        {
            var rows = await db.ModelCallAttempts.AsNoTracking()
                .Where(x => x.StartedAt < cutoff && x.Outcome != "running")
                .OrderBy(x => x.StartedAt).ThenBy(x => x.Id).Take(limit).ToListAsync(ct);
            if (rows.Count == 0) return (ids, lines, minTs, maxTs);
            minTs = rows[0].StartedAt;
            maxTs = rows[^1].StartedAt;
            foreach (var row in rows)
            {
                ids.Add(row.Id);
                lines.Add(JsonSerializer.Serialize(ModelCallLogView.From(row), JsonOptions));
            }
        }
        return (ids, lines, minTs, maxTs);
    }

    private static async Task VerifySealedArchiveAsync(string fullPath, string expectedHash, int expectedRows, CancellationToken ct)
    {
        await using var file = File.OpenRead(fullPath);
        var actualHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        if (actualHash != expectedHash) throw new InvalidDataException("Final archive SHA-256 does not match the sealed batch.");

        file.Position = 0;
        await using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var count = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) count++;
        if (count != expectedRows) throw new InvalidDataException("Final archive row count does not match the sealed batch.");
    }

    private async Task DeleteIdsInChunksAsync(string stream, List<Guid> ids, CancellationToken ct)
    {
        var chunkSize = Math.Clamp(options.Value.DeleteChunkSize, 100, 5000);
        for (var offset = 0; offset < ids.Count; offset += chunkSize)
        {
            var chunk = ids.GetRange(offset, Math.Min(chunkSize, ids.Count - offset));
            if (stream == LogStreamNames.AuditEvents)
                await db.AuditEvents.Where(x => chunk.Contains(x.Id)).ExecuteDeleteAsync(ct);
            else if (stream == LogStreamNames.IndexRuns)
                await db.IndexRuns.Where(x => chunk.Contains(x.Id) && x.Outcome != IndexRunOutcome.Running).ExecuteDeleteAsync(ct);
            else if (stream == LogStreamNames.DiagnosticLogs)
                await db.DiagnosticLogs.Where(x => chunk.Contains(x.Id)).ExecuteDeleteAsync(ct);
            else if (stream == LogStreamNames.ModelCallAttempts)
                await db.ModelCallAttempts.Where(x => chunk.Contains(x.Id) && x.Outcome != "running").ExecuteDeleteAsync(ct);
        }
    }

    private async Task<int> ExpireArchiveBatchesAsync(string stream, DateTimeOffset expireCutoff, CancellationToken ct)
    {
        var expired = await db.LogArchiveBatches
            .Where(b => b.Stream == stream && b.Status == "archived"
                && (b.CompletedAt ?? b.StartedAt) < expireCutoff)
            .ToListAsync(ct);
        if (expired.Count == 0) return 0;

        var now = clock.GetUtcNow();
        foreach (var batch in expired)
        {
            if (!string.IsNullOrWhiteSpace(batch.RelativePath))
            {
                var fullPath = ResolveSafeArchivePath(batch.RelativePath);
                if (File.Exists(fullPath))
                    File.Delete(fullPath);
            }
            batch.Status = "expired";
            batch.ExpiredAt = now;
        }
        await db.SaveChangesAsync(ct);
        return expired.Count;
    }

    private (int ToCompress, int ToExpire) InspectLocalDiagnosticRotation(int archiveRetentionDays)
    {
        if (!Directory.Exists(diagnosticFiles.LogDirectory)) return (0, 0);
        var today = businessClock.Today;
        var expireDate = today.AddDays(-archiveRetentionDays);
        var toCompress = 0;
        var toExpire = 0;
        foreach (var path in Directory.EnumerateFiles(diagnosticFiles.LogDirectory, "diagnostics-*"))
        {
            var m = DiagnosticFileRegex().Match(Path.GetFileName(path));
            if (!m.Success) continue;
            if (!DateOnly.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                continue;
            var hasSeq = m.Groups[2].Success;
            var isGz = m.Groups[3].Success;
            if (!isGz && (fileDate < today || hasSeq)) toCompress++;
            else if (isGz && fileDate < expireDate) toExpire++;
        }
        return (toCompress, toExpire);
    }

    private Task<(int Compressed, int Expired)> RotateLocalDiagnosticFilesAsync(int archiveRetentionDays, CancellationToken ct) =>
        diagnosticFiles.RunExclusiveAsync(async dir =>
        {
            var today = businessClock.Today;
            var expireDate = today.AddDays(-archiveRetentionDays);
            var compressed = 0;
            var expired = 0;

            foreach (var path in Directory.EnumerateFiles(dir, "diagnostics-*.jsonl").ToArray())
            {
                var m = DiagnosticFileRegex().Match(Path.GetFileName(path));
                if (!m.Success) continue;
                if (!DateOnly.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                    continue;
                var hasSeq = m.Groups[2].Success;
                if (fileDate >= today && !hasSeq) continue;

                var gzPath = path + ".gz";
                var tmpGz = gzPath + ".tmp";
                try
                {
                    await using (var src = File.OpenRead(path))
                    await using (var dst = new FileStream(tmpGz, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
                    await using (var gz = new GZipStream(dst, CompressionLevel.Optimal))
                    {
                        await src.CopyToAsync(gz, ct);
                    }
                    File.Move(tmpGz, gzPath, overwrite: true);
                    File.Delete(path);
                    compressed++;
                }
                catch
                {
                    if (File.Exists(tmpGz)) File.Delete(tmpGz);
                    throw;
                }
            }

            foreach (var path in Directory.EnumerateFiles(dir, "diagnostics-*.jsonl.gz").ToArray())
            {
                var m = DiagnosticFileRegex().Match(Path.GetFileName(path));
                if (!m.Success) continue;
                if (!DateOnly.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                    continue;
                if (fileDate < expireDate)
                {
                    File.Delete(path);
                    expired++;
                }
            }

            return (compressed, expired);
        }, ct);

    private string ResolveSafeArchivePath(string relativePath)
    {
        var rootFull = Path.GetFullPath(ArchiveRoot);
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Archive path escapes configured root directory.");
        return combined;
    }
}
