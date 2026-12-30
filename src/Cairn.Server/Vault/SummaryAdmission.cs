using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed class SummaryDenied(bool late = false) : Exception("Summary authorization is unavailable.")
{
    internal bool Late => late;
}

// One instance for one claimed job. The gate covers the send handoff and the worker's
// final database transaction, never the network wait.
internal sealed class SummaryAdmission(IServiceProvider services, bool site, Guid resource, Guid content, Guid lease) : IDisposable
{
    private readonly VaultRuntime runtime = services.GetRequiredService<VaultRuntime>();
    private readonly CairnDbContext db = services.GetRequiredService<CairnDbContext>();
    private readonly TimeProvider clock = services.GetRequiredService<TimeProvider>();
    private readonly ConsumerBinding binding = services.GetRequiredService<VaultPolicy>().Current;
    private readonly CancellationTokenSource cancelled = new();
    private IDisposable? writing;
    private bool sent;
    internal bool Managed => binding.Source == "VaultManaged";
    internal CancellationToken Cancellation => cancelled.Token;

    internal static SummaryAdmission? For(IServiceProvider services, bool site, Guid resource, Guid content, Guid lease) =>
        services.GetService<VaultPolicy>() == null ? null : new(services, site, resource, content, lease);

    internal static async Task<bool> EligibleAsync(IServiceProvider services, Guid resource, Guid content, CancellationToken ct)
    {
        var binding = services.GetService<VaultPolicy>()?.Current;
        if (binding == null || binding.Generation == 0 || binding.Source == "Disabled")
            return IndexWorkerPolicy.HasModelApiKey(services.GetRequiredService<IConfiguration>(), services);
        var db = services.GetRequiredService<CairnDbContext>();
        var jobs = db.Set<ConsumerWork>().Where(w => w.ResourceId == resource && w.ContentId == content
            && w.Generation == binding.Generation);
        if (binding.Source == "Legacy")
            return IndexWorkerPolicy.HasModelApiKey(services.GetRequiredService<IConfiguration>(), services) && await jobs.AnyAsync(ct);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        return await jobs.AnyAsync(w => db.Set<ConsumerGrant>().Any(g => g.Id == w.GrantId && !g.Revoked
            && g.Remaining > 0 && g.ExpiresAt > now && g.Generation == w.Generation), ct);
    }

    private async Task<(ConsumerWork? Work, ConsumerGrant? Grant)> Validate(bool result, CancellationToken ct, bool projectionWritten = false)
    {
        var current = await db.Set<ConsumerBinding>().AsNoTracking().SingleAsync(ct);
        if (current.Generation != binding.Generation || current.Source != binding.Source
            || current.Source == "Disabled" || current.RecoveryIsolated) throw new SummaryDenied(result);
        if (current.Generation == 0) return (null, null);
        var work = await db.Set<ConsumerWork>().AsNoTracking().SingleOrDefaultAsync(w => w.ResourceId == resource
            && w.Generation == binding.Generation && w.ContentId == content, ct);
        if (work == null || result && work.Admission != lease) throw new SummaryDenied(result);
        ConsumerGrant? grant = null;
        if (Managed)
        {
            grant = await db.Set<ConsumerGrant>().AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == work.GrantId && x.Generation == current.Generation && !x.Revoked
                && db.WebSessions.Any(s => s.Id == x.SessionId && s.RevokedAt == null
                    && db.Owners.Any(o => o.Id == s.UserId && o.AuthVersion == s.AuthVersion))
                && db.Set<VaultItem>().Any(i => i.Id == x.ItemId && i.Version == x.Version && i.State == "active"
                    && i.DisabledAt == null), ct);
            if (grant == null || grant.ExpiresAt <= clock.GetUtcNow() || !result && grant.Remaining <= 0)
                throw new SummaryDenied(result);
        }
        var scope = site ? grant?.SiteId : grant?.WorkspaceId;
        if (Managed && scope == null) throw new SummaryDenied(result);
        // The guarded projection update clears its lease. ConsumerWork still holds the
        // original admission until after commit, including when we spent the last use.
        Guid? expectedLease = projectionWritten ? null : lease;
        var valid = site
            ? await db.Sites.AnyAsync(s => s.Id == resource && (scope == null || scope == s.Id)
                && s.OwnerUserId == LocalOwner.OwnerId && s.CurrentReleaseId == content
                && db.SiteSearchProjections.Any(p => p.SiteId == s.Id && p.TargetReleaseId == content
                    && p.EnrichmentLeaseId == expectedLease), ct)
            : await db.FileNodes.AnyAsync(n => n.Id == resource && n.CurrentRevisionId == content && n.DeletedAt == null
                && (scope == null || scope == n.WorkspaceId) && db.Workspaces.Any(w => w.Id == n.WorkspaceId
                    && w.ArchivedAt == null && w.OwnerUserId == LocalOwner.OwnerId)
                && db.FileSearchProjections.Any(p => p.FileNodeId == n.Id && p.TargetRevisionId == content
                    && p.EnrichmentLeaseId == expectedLease), ct);
        if (!valid || grant != null && grant.ExpiresAt <= clock.GetUtcNow()) throw new SummaryDenied(result);
        return (work, grant);
    }

    private async Task<string> ReadToken(ConsumerGrant grant, CancellationToken ct)
    {
        var state = await db.Set<VaultState>().AsNoTracking().SingleAsync(ct);
        if (state.Verifier == null || state.InstanceId != services.GetRequiredService<Hosting.ServerInstanceSettings>().InstanceId)
            throw new SummaryDenied();
        var row = await db.Set<ItemVersion>().AsNoTracking().SingleAsync(x => x.ItemId == grant.ItemId && x.Version == grant.Version, ct);
        using var slot = services.GetRequiredService<VaultKeys>().Open(state);
        var data = slot.Read(row);
        try
        {
            var payload = JsonSerializer.Deserialize<VaultPayload>(data);
            if (payload?.Type != "token" || !payload.Fields.TryGetValue("token", out var token)
                || token.Length is 0 or > 8192 || token.Any(c => c is < '!' or > '~')) throw new SummaryDenied();
            return token;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        Task<HttpResponseMessage> pending;
        using (await runtime.EnterAsync(ct))
        {
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var (work, grant) = await Validate(false, ct);
                if (grant != null)
                {
                    var value = await ReadToken(grant, ct);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
                    var now = clock.GetUtcNow();
                    if (await db.Set<ConsumerGrant>().Where(g => g.Id == grant.Id && !g.Revoked && g.ExpiresAt > now && g.Remaining > 0)
                        .ExecuteUpdateAsync(s => s.SetProperty(g => g.Remaining, g => g.Remaining - 1), ct) != 1)
                        throw new SummaryDenied();
                    db.Add(new VaultAudit { CreatedAt = now, Action = "dispatch", Actor = "deepseek", ItemId = grant.ItemId, Version = grant.Version });
                    await db.SaveChangesAsync(ct);
                }
                if (work != null && await db.Set<ConsumerWork>().Where(w => w.ResourceId == resource && w.ContentId == content
                    && w.Generation == binding.Generation).ExecuteUpdateAsync(s => s.SetProperty(w => w.Admission, lease), ct) != 1)
                    throw new SummaryDenied();
                await tx.CommitAsync(ct);
                if (grant != null && grant.ExpiresAt <= clock.GetUtcNow()) throw new SummaryDenied();
                runtime.Track(lease, grant, cancelled);
                sent = true;
                pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (!sent && ex is not OperationCanceledException)
            {
                throw new SummaryDenied();
            }
        }
        return await pending;
    }

    internal async Task BeforeWriteAsync(CancellationToken ct)
    {
        if (!sent) return;
        writing = await runtime.EnterAsync(ct);
        await CheckResultAsync(ct, projectionWritten: false);
    }

    // The result gate is already held. Never reacquire it under the index locks.
    internal Task BeforeCommitAsync(CancellationToken ct) =>
        Managed ? CheckResultAsync(ct, projectionWritten: true) : Task.CompletedTask;

    private async Task CheckResultAsync(CancellationToken ct, bool projectionWritten)
    {
        try { await Validate(true, ct, projectionWritten); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new SummaryDenied(true); }
    }

    internal Task CompleteAsync(CancellationToken ct) => db.Set<ConsumerWork>()
        .Where(w => w.ResourceId == resource && w.ContentId == content && w.Admission == lease)
        .ExecuteDeleteAsync(ct);

    public void Dispose()
    {
        runtime.Forget(lease);
        writing?.Dispose();
        cancelled.Dispose();
    }
}
