using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Audit;

internal sealed class AuditJournal(
    IConfiguration configuration,
    IServiceScopeFactory scopes,
    ILogger<AuditJournal> logger)
{
    private const int MaximumSpoolEntries = 8192;
    private static readonly Regex ParameterPosition = new(@"\{([0-9]+)\}", RegexOptions.CultureInvariant);
    private static readonly Lazy<string> SecondStatement = new(() =>
    {
        var template = WriteCommand(new AuditEvent());
        return OffsetParameters(template.Format, template.ArgumentCount);
    });
    private enum WriteResult { Stored, Unavailable, Invalid }
    private readonly SemaphoreSlim spoolWriter = new(1);
    private readonly string spoolDirectory = configuration["Audit:SpoolDirectory"]
        ?? Path.Combine(configuration["Blob:RootPath"] ?? "data", "audit-spool");

    public async Task<bool> WriteAsync(AuditEvent entry)
    {
        var database = await TryWriteDatabaseAsync(entry, CancellationToken.None);
        if (database != WriteResult.Unavailable) return database == WriteResult.Stored;

        await spoolWriter.WaitAsync();
        try
        {
            var directoryExists = Directory.Exists(spoolDirectory);
            Cairn.Server.Hosting.DataDirectory.CreatePrivate(spoolDirectory);
            if (!directoryExists)
                FlushDirectory(Path.GetDirectoryName(Path.GetFullPath(spoolDirectory))!);
            var phase = entry.CompletedAt is null ? "start" : "finish";
            var path = Path.Combine(spoolDirectory, $"{entry.Id:N}.{phase}.json");
            if (File.Exists(path))
            {
                FlushDirectory(spoolDirectory);
                return true;
            }
            if (Directory.EnumerateFiles(spoolDirectory).Take(MaximumSpoolEntries).Count() >= MaximumSpoolEntries)
            {
                logger.LogError("Business audit spool reached its capacity.");
                return false;
            }
            // Readers only see the final name after the event data has been flushed.
            var temporary = path + ".tmp";
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 4096, Options = FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows()) streamOptions.UnixCreateMode = Cairn.Server.Hosting.DataDirectory.FileMode;
            using (var file = new FileStream(temporary, streamOptions))
            {
                await JsonSerializer.SerializeAsync(file, entry);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
            FlushDirectory(spoolDirectory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Business audit operation {OperationId} could not be durably recorded.", entry.Id);
            return false;
        }
        finally
        {
            spoolWriter.Release();
        }
    }

    public async Task<bool> WriteCompletionsAsync(AuditEvent transport, IReadOnlyList<AuditEvent> logical)
    {
        if (logical.Count == 0) return await WriteAsync(transport);

        var commands = logical.Prepend(transport).Select(WriteCommand).ToArray();
        var arguments = new List<object?>();
        var statements = new List<string>();
        foreach (var command in commands)
        {
            var offset = arguments.Count;
            statements.Add(statements.Count switch
            {
                0 => command.Format,
                1 => SecondStatement.Value,
                _ => OffsetParameters(command.Format, offset)
            });
            arguments.AddRange(command.GetArguments());
        }
        var batch = FormattableStringFactory.Create(string.Join(";\n", statements), arguments.ToArray());
        if (await TryWriteDatabaseAsync(batch, transport.Id, CancellationToken.None) == WriteResult.Stored) return true;

        var stored = await WriteAsync(transport);
        foreach (var entry in logical)
        {
            if (await WriteAsync(entry)) continue;
            stored = false;
            logger.LogError("Could not store logical audit completion {OperationId}.", entry.Id);
        }
        return stored;
    }

    private static string OffsetParameters(string format, int offset) => ParameterPosition.Replace(format, match =>
        "{" + (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) + offset).ToString(CultureInfo.InvariantCulture) + "}");

    public async Task ReplayAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(spoolDirectory)) return;
        var abandonedBefore = DateTime.UtcNow.AddMinutes(-10);
        foreach (var path in Directory.EnumerateFiles(spoolDirectory, "*.json.tmp").Take(256))
            if (File.GetLastWriteTimeUtc(path) < abandonedBefore) File.Delete(path);

        foreach (var path in Directory.EnumerateFiles(spoolDirectory, "*.json").Take(256))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                AuditEvent? entry;
                await using (var input = File.OpenRead(path))
                    entry = input.Length <= 16 * 1024
                        ? await JsonSerializer.DeserializeAsync<AuditEvent>(input, cancellationToken: cancellationToken)
                        : null;
                if (entry is null || !Path.GetFileName(path).StartsWith($"{entry.Id:N}.", StringComparison.Ordinal))
                {
                    Quarantine(path);
                    continue;
                }
                var database = await TryWriteDatabaseAsync(entry, cancellationToken);
                if (database == WriteResult.Unavailable) return;
                if (database == WriteResult.Invalid) Quarantine(path);
                else File.Delete(path);
            }
            catch (JsonException)
            {
                Quarantine(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError("A buffered business audit event could not be replayed.");
            }
        }
    }

    private void Quarantine(string path)
    {
        var unique = Path.ChangeExtension(path, $".invalid.{Guid.NewGuid():N}");
        File.Move(path, unique, overwrite: false);
        logger.LogError("A malformed business audit event was quarantined for inspection.");
    }

    public async Task MarkMissingOutcomesAsync(DateTimeOffset cutoff, CancellationToken stoppingToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
            await db.AuditEvents
                .Where(entry => entry.OccurredAt < cutoff && entry.Outcome == "pending" && entry.CompletedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(entry => entry.Outcome, "unknown")
                    .SetProperty(entry => entry.ReasonCode, "completion_not_recorded"), deadline.Token);
        }
        catch (Exception exception) when (exception is DbException or TimeoutException
                or InvalidOperationException { InnerException: DbException or TimeoutException }
            || exception is OperationCanceledException && deadline.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("The business audit journal could not check for missing outcomes.");
        }
    }

    private Task<WriteResult> TryWriteDatabaseAsync(AuditEvent entry, CancellationToken cancellationToken) =>
        TryWriteDatabaseAsync(WriteCommand(entry), entry.Id, cancellationToken);

    private static FormattableString WriteCommand(AuditEvent entry) => $"""
        INSERT INTO audit_events (
            "Id", "OccurredAt", "ActorUserId", "AuthMethod", "ClientId", "Method", "Path", "StatusCode",
            "TraceId", "Channel", "Action", "ResourceType", "ResourceId", "WorkspaceId", "AccessLinkId",
            "Outcome", "ReasonCode", "CompletedAt", "DeliveredBytes", "ResultCount", "ChangeDetailsJson")
        VALUES (
            {entry.Id}, {entry.OccurredAt}, {entry.ActorUserId}, {entry.AuthMethod}, {entry.ClientId},
            {entry.Method}, {entry.Path}, {entry.StatusCode}, {entry.TraceId}, {entry.Channel},
            {entry.Action}, {entry.ResourceType}, {entry.ResourceId}, {entry.WorkspaceId}, {entry.AccessLinkId},
            {entry.Outcome}, {entry.ReasonCode}, {entry.CompletedAt}, {entry.DeliveredBytes},
            {entry.ResultCount}, {entry.ChangeDetailsJson}::jsonb)
        ON CONFLICT ("Id") DO UPDATE SET "StatusCode" = EXCLUDED."StatusCode",
            "CompletedAt" = EXCLUDED."CompletedAt", "ResultCount" = EXCLUDED."ResultCount"
        WHERE audit_events."CompletedAt" IS NULL AND EXCLUDED."CompletedAt" IS NOT NULL
        """;

    private async Task<WriteResult> TryWriteDatabaseAsync(FormattableString command, Guid operationId, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(command, deadline.Token);
            return WriteResult.Stored;
        }
        catch (PostgresException exception) when (exception.SqlState.StartsWith("22", StringComparison.Ordinal)
            || exception.SqlState.StartsWith("23", StringComparison.Ordinal))
        {
            logger.LogError("Business audit operation {OperationId} failed database validation.", operationId);
            return WriteResult.Invalid;
        }
        catch (Exception exception) when (exception is DbException or TimeoutException
                or InvalidOperationException { InnerException: DbException or TimeoutException }
            || exception is OperationCanceledException && deadline.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Business audit database is unavailable for operation {OperationId}.", operationId);
            return WriteResult.Unavailable;
        }
    }

    internal static void FlushDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        // fsync on the file alone does not persist a new directory entry or its rename.
        var descriptor = OpenDirectory(path, 0);
        if (descriptor < 0) throw new IOException("Could not open the audit spool directory.", new Win32Exception());
        try
        {
            if (SyncFile(descriptor) != 0)
                throw new IOException("Could not flush the audit spool directory.", new Win32Exception());
        }
        finally
        {
            _ = CloseFile(descriptor);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int SyncFile(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseFile(int descriptor);
}

internal sealed class AuditReplayWorker(AuditJournal journal, ILogger<AuditReplayWorker> logger,
    TimeProvider clock, Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var nextOutcomeCheck = clock.GetUtcNow();
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var writer = freeze.TryEnter();
            if (writer is null) continue;
            try
            {
                await journal.ReplayAsync(stoppingToken);
                var now = clock.GetUtcNow();
                if (now >= nextOutcomeCheck)
                {
                    await journal.MarkMissingOutcomesAsync(now.AddHours(-2), stoppingToken);
                    nextOutcomeCheck = now.AddMinutes(1);
                }
            }
            catch (Exception exception) when (!(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
            {
                logger.LogError("The business audit replay directory is unavailable.");
            }
        }
    }
}
