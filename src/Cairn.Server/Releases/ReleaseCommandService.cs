using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Mcp;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Releases;

public sealed class ReleaseCommandService(CairnDbContext db, ProjectAccessService access, SiteAccessService sites,
    TimeProvider clock, CanonicalUrlBuilder urls)
{
    public Task<ReleaseCommandResult> CreateAsync(Guid projectId, RequestSourceAttribution actor, JsonElement body,
        CancellationToken ct) => CreateAsync(projectId, actor, body, ct, null, null);

    internal Task<ReleaseCommandResult> CreateAsync(Guid projectId, RequestSourceAttribution actor, JsonElement body,
        CancellationToken ct, Func<CancellationToken, Task>? guard, Func<ReleaseCommandResult, CancellationToken, Task>? record) =>
        WriteAsync(projectId, actor, body, "create", projectId, null, ReleaseValidation.Name,
        input => new { input.ComponentKey, input.Version, input.SiteId },
        (input, token) => RegisterAsync(projectId, actor, input, token), ct, guard, record);

    private async Task<ReleaseCommandResult> RegisterAsync(Guid projectId, RequestSourceAttribution actor,
        ReleaseName input, CancellationToken token)
    {
        if (input.SiteId is { } siteId)
        {
            var (_, role) = await sites.ResolveAsync(siteId, actor.ActorId, token);
            if (role < WorkspaceRole.ReadOnly) throw NotFound("siteId");
            bool linked = await db.ProjectSites.AnyAsync(s => s.SiteId == siteId && db.ProjectClosures.Any(
                path => path.AncestorId == s.ProjectId && path.DescendantId == projectId), token);
            if (!linked) throw ReleaseValidation.Invalid("siteId");
        }

        var existing = await db.SoftwareReleases.AsNoTracking().SingleOrDefaultAsync(r => r.ProjectId == projectId
            && r.ComponentKey == input.ComponentKey && r.VersionKey == input.Version && r.VoidedAt == null, token);
        if (existing != null) return Result(existing, status: 200);

        var now = clock.GetUtcNow();
        var release = new SoftwareRelease
        {
            ProjectId = projectId, SiteId = input.SiteId, Component = input.Component, ComponentKey = input.ComponentKey,
            VersionLabel = input.Version, VersionKey = input.Version, RegisteredAt = now, RegisteredBy = actor.ActorId,
            ClientId = actor.ClientId, Channel = actor.Channel, LastEntrySeq = 1
        };
        db.SoftwareReleases.Add(release);
        var registered = NewEntry(release, actor, "registered", now, 1);
        db.SoftwareReleaseEntries.Add(registered);
        return Result(release, status: 201);
    }

    public Task<ReleaseCommandResult> VoidReleaseAsync(Guid projectId, Guid releaseId, RequestSourceAttribution actor,
        JsonElement body, CancellationToken ct) =>
        WriteAsync(projectId, actor, body, "void_release", releaseId, releaseId, ReleaseValidation.Reason, reason => reason,
        async (reason, token) =>
        {
            var release = await LockReleaseAsync(projectId, releaseId, token);
            if (await ReleaseFacts.EffectiveResults(db).AnyAsync(e => e.ReleaseId == releaseId || e.RollbackToReleaseId == releaseId, token)
                || await db.TaskReferences.AnyAsync(r => r.ReleaseId == releaseId && r.RemovedVersion == null, token))
                throw new TrackingException(409, "release_not_empty");

            var entry = await AppendAsync(release, actor, "void_release", token);
            entry.Note = reason;
            await db.SoftwareReleases.Where(r => r.Id == releaseId).ExecuteUpdateAsync(set => set
                .SetProperty(r => r.VoidedAt, entry.RecordedAt).SetProperty(r => r.VoidedBy, actor.ActorId)
                .SetProperty(r => r.VoidReason, reason), token);
            return Result(release, status: 201, voidId: entry.Id);
        }, ct);

    public Task<ReleaseCommandResult> RecordResultAsync(Guid projectId, Guid releaseId, RequestSourceAttribution actor,
        JsonElement body, CancellationToken ct) => RecordResultAsync(projectId, releaseId, actor, body, ct, null, null);

    internal Task<ReleaseCommandResult> RecordResultAsync(Guid projectId, Guid releaseId, RequestSourceAttribution actor,
        JsonElement body, CancellationToken ct, Func<CancellationToken, Task>? guard, Func<ReleaseCommandResult, CancellationToken, Task>? record) =>
        WriteAsync(projectId, actor, body, "record_result", releaseId, releaseId, ReleaseValidation.Attempt,
        input => new { input.EnvironmentKey, input.OccurredAt, input.AttemptKey, input.ReplacesVoidId, input.Facts },
        (input, token) => RecordAttemptAsync(projectId, releaseId, actor, input, token), ct, guard, record);

    internal async Task<ReleaseCommandResult> RecordIntegrationResultAsync(Guid projectId, RequestSourceAttribution actor,
        ReleaseName release, NewAttempt attempt, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Integration results require an active receipt transaction.");
        if (actor.Channel != "webhook" || release.SiteId is not null || attempt.AttemptKey is null
            || await access.RoleAsync(projectId, actor.ActorId, ct) < WorkspaceRole.ReadWrite)
            throw new TrackingException(403, "integration_forbidden");

        var registration = await RegisterAsync(projectId, actor, release, ct);
        if (registration.StatusCode == 201)
            await db.SaveChangesAsync(ct);
        return await RecordAttemptAsync(projectId, registration.ReleaseId, actor, attempt, ct);
    }

    private async Task<ReleaseCommandResult> RecordAttemptAsync(Guid projectId, Guid releaseId,
        RequestSourceAttribution actor, NewAttempt input, CancellationToken token)
    {
        var release = await LockReleaseAsync(projectId, releaseId, token, input.Facts.RollbackToReleaseId);
        if (input.OccurredAt > clock.GetUtcNow().AddMinutes(5)) throw ReleaseValidation.BadTimestamp();
        await ValidateRollbackAsync(release, input.Facts, token);

        SoftwareReleaseEntry? latest = null;
        if (input.AttemptKey != null)
        {
            latest = await db.SoftwareReleaseEntries.AsNoTracking().Where(e => e.ReleaseId == releaseId
                    && e.EnvironmentKey == input.EnvironmentKey && e.AttemptKey == input.AttemptKey)
                .OrderByDescending(e => e.RootSeq).ThenByDescending(e => e.Seq).FirstOrDefaultAsync(token);
        }

        if (latest is { Kind: "result" })
        {
            if (!SameFacts(latest, input)) throw AttemptConflict();
            // A correction keeps its original chain root. The root alone owns ReplacesVoidId.
            if (input.ReplacesVoidId is { } expectedVoid && !await db.SoftwareReleaseEntries.AnyAsync(e =>
                e.ReleaseId == releaseId && e.Seq == latest.RootSeq && e.ReplacesVoidId == expectedVoid, token))
                throw AttemptConflict();
            return Result(release, status: 200, resultId: latest.Id);
        }

        Guid? predecessor = latest?.Id;
        if (input.ReplacesVoidId is { } requested && requested != predecessor) throw AttemptConflict();

        var entry = await AppendAsync(release, actor, "result", token);
        entry.RootSeq = entry.Seq;
        entry.ReplacesVoidId = predecessor;
        entry.Environment = input.Environment;
        entry.EnvironmentKey = input.EnvironmentKey;
        entry.OccurredAt = input.OccurredAt;
        entry.AttemptKey = input.AttemptKey;
        SetFacts(entry, input.Facts);
        return Result(release, status: 201, resultId: entry.Id);
    }

    public Task<ReleaseCommandResult> CorrectResultAsync(Guid projectId, Guid releaseId, Guid resultId,
        RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        CorrectResultAsync(projectId, releaseId, resultId, actor, body, ct, null, null);

    internal Task<ReleaseCommandResult> CorrectResultAsync(Guid projectId, Guid releaseId, Guid resultId,
        RequestSourceAttribution actor, JsonElement body, CancellationToken ct, Func<CancellationToken, Task>? guard,
        Func<ReleaseCommandResult, CancellationToken, Task>? record) =>
        WriteAsync(projectId, actor, body, "correct_result", resultId, releaseId, ReleaseValidation.Correction, input => input,
        async (input, token) =>
        {
            var release = await LockReleaseAsync(projectId, releaseId, token, input.Facts.RollbackToReleaseId);
            var previous = await CurrentResultAsync(releaseId, resultId, token);
            await ValidateRollbackAsync(release, input.Facts, token);
            var entry = await AppendAsync(release, actor, "result", token);
            InheritChain(entry, previous);
            entry.OccurredAt = previous.OccurredAt;
            entry.CorrectionReason = input.CorrectionReason;
            SetFacts(entry, input.Facts);
            return Result(release, status: 201, resultId: entry.Id, supersedesId: resultId);
        }, ct, guard, record);

    public Task<ReleaseCommandResult> VoidResultAsync(Guid projectId, Guid releaseId, Guid resultId,
        RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        WriteAsync(projectId, actor, body, "void_result", resultId, releaseId, ReleaseValidation.Reason, reason => reason,
        async (reason, token) =>
        {
            var release = await LockReleaseAsync(projectId, releaseId, token);
            var previous = await CurrentResultAsync(releaseId, resultId, token);
            var entry = await AppendAsync(release, actor, "void", token);
            InheritChain(entry, previous);
            entry.Note = reason;
            return Result(release, status: 201, resultId: resultId, voidId: entry.Id);
        }, ct);

    private Task<ReleaseCommandResult> WriteAsync<T>(Guid projectId, RequestSourceAttribution actor, JsonElement body,
        string operation, Guid targetId, Guid? routeReleaseId, Func<JsonElement, T> parse, Func<T, object> canonical,
        Func<T, CancellationToken, Task<ReleaseCommandResult>> apply, CancellationToken ct,
        Func<CancellationToken, Task>? guard = null, Func<ReleaseCommandResult, CancellationToken, Task>? record = null) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            if (guard is not null) await guard(token);
            var role = await access.RoleAsync(projectId, actor.ActorId, token);
            if (role == WorkspaceRole.None) throw NotFound("projectId");
            if (role < WorkspaceRole.ReadWrite) throw new TrackingException(403, "forbidden");
            var requestId = ReleaseValidation.RequestId(body);
            var input = parse(body);
            var hash = TrackingWrite.IntentHash(operation, targetId, new { routeReleaseId, command = canonical(input) });
            var receipt = await db.SoftwareReleaseCommandReceipts.AsNoTracking().SingleOrDefaultAsync(c =>
                c.ProjectId == projectId && c.ActorId == actor.ActorId && c.ClientRequestId == requestId, token);
            if (receipt != null)
            {
                if (receipt.IntentHash != hash) throw new TrackingException(409, "request_id_reused", "clientRequestId");
                return new(projectId, receipt.ReleaseId, receipt.ResultId, receipt.VoidId,
                    operation == "correct_result" ? targetId : null, 200) { UrlOrigin = urls.Origin };
            }
            var result = await apply(input, token);
            db.SoftwareReleaseCommandReceipts.Add(new SoftwareReleaseCommandReceipt
            {
                ProjectId = projectId, ActorId = actor.ActorId, ClientRequestId = requestId, Operation = operation,
                TargetId = targetId, IntentHash = hash, FirstStatusCode = (short)result.StatusCode, ReleaseId = result.ReleaseId,
                ResultId = result.ResultId, VoidId = result.VoidId
            });
            return result;
        }, ct, record);

    private async Task<SoftwareRelease> LockReleaseAsync(Guid projectId, Guid releaseId, CancellationToken ct,
        Guid? rollbackTo = null)
    {
        // A rollback entry references two releases. Acquire both rows in the same order even
        // for opposite rollback directions, before inserting its foreign keys.
        Guid[] ids = rollbackTo is Guid target ? [releaseId, target] : [releaseId];
        var locked = await db.SoftwareReleases.FromSqlInterpolated($"""
            SELECT * FROM software_releases WHERE "ProjectId" = {projectId} AND "Id" = ANY({ids})
            ORDER BY "Id" FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        var release = locked.SingleOrDefault(r => r.Id == releaseId) ?? throw NotFound("releaseId");
        if (release.VoidedAt != null) throw new TrackingException(409, "release_voided");
        return release;
    }

    private async Task<SoftwareReleaseEntry> AppendAsync(SoftwareRelease release, RequestSourceAttribution actor,
        string kind, CancellationToken ct)
    {
        long seq = release.LastEntrySeq + 1;
        await db.SoftwareReleases.Where(r => r.Id == release.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.LastEntrySeq, seq), ct);
        var entry = NewEntry(release, actor, kind, clock.GetUtcNow(), seq);
        db.SoftwareReleaseEntries.Add(entry);
        return entry;
    }

    private static SoftwareReleaseEntry NewEntry(SoftwareRelease release, RequestSourceAttribution actor, string kind,
        DateTimeOffset recordedAt, long seq) => new()
    {
        ProjectId = release.ProjectId, ReleaseId = release.Id, Seq = seq, Kind = kind, ActorId = actor.ActorId,
        Channel = actor.Channel, ClientId = actor.ClientId, RecordedAt = recordedAt
    };

    private async Task<SoftwareReleaseEntry> CurrentResultAsync(Guid releaseId, Guid resultId, CancellationToken ct)
    {
        var entry = await db.SoftwareReleaseEntries.AsNoTracking().SingleOrDefaultAsync(e =>
            e.ReleaseId == releaseId && e.Id == resultId, ct) ?? throw NotFound("resultId");
        if (entry.Kind != "result" || await db.SoftwareReleaseEntries.AnyAsync(e =>
            e.ReleaseId == releaseId && e.SupersedesId == resultId, ct)) throw AttemptConflict();
        return entry;
    }

    private async Task ValidateRollbackAsync(SoftwareRelease release, AttemptFacts facts, CancellationToken ct)
    {
        if (facts.RollbackToReleaseId is not { } target) return;
        if (target == release.Id) throw ReleaseValidation.Invalid("rollbackToReleaseId");
        if (!await db.SoftwareReleases.AnyAsync(r => r.Id == target && r.ProjectId == release.ProjectId
            && r.ComponentKey == release.ComponentKey && r.VoidedAt == null, ct)) throw NotFound("rollbackToReleaseId");
    }

    private static bool SameFacts(SoftwareReleaseEntry entry, NewAttempt input) =>
        entry.OccurredAt == input.OccurredAt && entry.Action == input.Facts.Action && entry.Outcome == input.Facts.Outcome
        && entry.CiUrl == input.Facts.CiUrl && entry.Note == input.Facts.Note
        && entry.RollbackToReleaseId == input.Facts.RollbackToReleaseId;

    private static void SetFacts(SoftwareReleaseEntry entry, AttemptFacts facts)
    {
        entry.Action = facts.Action;
        entry.Outcome = facts.Outcome;
        entry.CiUrl = facts.CiUrl;
        entry.Note = facts.Note;
        entry.RollbackToReleaseId = facts.RollbackToReleaseId;
    }

    private static void InheritChain(SoftwareReleaseEntry entry, SoftwareReleaseEntry previous)
    {
        entry.RootSeq = previous.RootSeq;
        entry.SupersedesId = previous.Id;
        entry.Environment = previous.Environment;
        entry.EnvironmentKey = previous.EnvironmentKey;
        entry.AttemptKey = previous.AttemptKey;
    }

    private ReleaseCommandResult Result(SoftwareRelease release, int status,
        Guid? resultId = null, Guid? voidId = null, Guid? supersedesId = null) =>
        new(release.ProjectId, release.Id, resultId, voidId, supersedesId, status)
        {
        };

    /// <summary>
    /// The complete change set of one ledger append inside the domain transaction: the release
    /// header advance (LastEntrySeq), the new ledger row and its sequence. No other row is claimed
    /// unless the command actually advanced it.
    /// </summary>
    private static TrackingException NotFound(string field) => new(404, "not_found", field);
    private static TrackingException AttemptConflict() => new(409, "attempt_conflict");
}
