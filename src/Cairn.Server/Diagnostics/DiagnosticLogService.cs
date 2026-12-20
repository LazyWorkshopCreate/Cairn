using Cairn.Server.Data;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Diagnostics;

public sealed class DiagnosticLogService(
    IServiceScopeFactory scopes,
    DiagnosticFileWriter fileWriter,
    IOptions<DiagnosticsOptions> options,
    ILogger<DiagnosticLogService> logger)
{
    public async Task RecordAsync(DiagnosticLog entry, CancellationToken ct = default)
    {
        if (!options.Value.Enabled)
            return;

        // Fault-isolated dual write: DB persistence + local rotating JSONL file.
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
            db.DiagnosticLogs.Add(entry);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist diagnostic log {DiagnosticId} to database for {Method} {Path}",
                entry.Id, entry.HttpMethod, entry.Path);
        }

        try
        {
            await fileWriter.AppendAsync(entry, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to append diagnostic log {DiagnosticId} to local file for {Method} {Path}",
                entry.Id, entry.HttpMethod, entry.Path);
        }
    }
}
