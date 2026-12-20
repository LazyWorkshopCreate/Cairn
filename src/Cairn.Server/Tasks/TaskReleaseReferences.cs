using Cairn.Server.Data;
using Cairn.Server.Projects;
using Cairn.Server.Releases;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

internal static class TaskReleaseReferences
{
    internal static async Task ValidateAsync(CairnDbContext db, ProjectAccessService access, Guid projectId,
        Guid actor, TaskReferenceInput[] requested, CancellationToken ct)
    {
        if (requested.Length == 0) return;
        var visible = access.ProjectsFor(actor);
        var releaseIds = requested.Select(r => r.ReleaseId!.Value).Distinct().ToArray();
        var related = db.SoftwareReleases.AsNoTracking().Where(r => releaseIds.Contains(r.Id) && r.VoidedAt == null
            && visible.Any(p => p.Id == r.ProjectId) && (r.ProjectId == projectId
                || db.ProjectClosures.Any(c => c.AncestorId == projectId && c.DescendantId == r.ProjectId
                    || c.DescendantId == projectId && c.AncestorId == r.ProjectId)));
        if (await related.CountAsync(ct) != releaseIds.Length) throw new TrackingException(404, "not_found", "releaseId");
        var resultIds = requested.Where(r => r.ResultId != null).Select(r => r.ResultId!.Value).Distinct().ToArray();
        if (resultIds.Length == 0) return;
        var results = await db.SoftwareReleaseEntries.AsNoTracking().Where(e => e.Kind == "result"
            && resultIds.Contains(e.Id) && releaseIds.Contains(e.ReleaseId)).Select(e => new { e.Id, e.ReleaseId })
            .ToDictionaryAsync(e => e.Id, e => e.ReleaseId, ct);
        if (requested.Any(r => r.ResultId is Guid id && (!results.TryGetValue(id, out var owner) || r.ReleaseId != owner)))
            throw new TrackingException(404, "not_found", "resultId");
    }

    internal static async Task<Dictionary<Guid, object>> ProjectAsync(CairnDbContext db, ProjectAccessService access,
        Guid viewer, Guid[] referenceIds, string origin, CancellationToken ct)
    {
        if (referenceIds.Length == 0) return [];
        var rows = await (from reference in db.TaskReferences.AsNoTracking()
            join release in db.SoftwareReleases on reference.ReleaseId equals release.Id
            join project in access.ProjectsFor(viewer) on release.ProjectId equals project.Id
            join entry in db.SoftwareReleaseEntries on reference.ResultId equals entry.Id into results
            from entry in results.DefaultIfEmpty()
            where referenceIds.Contains(reference.Id) && reference.Kind == "release"
            select new { reference.Id, reference.Kind, reference.ReleaseId, reference.ResultId, release.Component,
                release.VersionLabel, release.ProjectId, Environment = entry.Environment, Action = entry.Action,
                Outcome = entry.Outcome, OccurredAt = entry.OccurredAt, CiUrl = entry.CiUrl,
                IsVoided = release.VoidedAt != null || reference.ResultId != null && db.SoftwareReleaseEntries.Any(v =>
                    v.ReleaseId == release.Id && v.Kind == "void" && v.RootSeq == entry.RootSeq) }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => (object)new { referenceId = r.Id, kind = r.Kind, accessible = true,
            projectId = r.ProjectId, releaseId = r.ReleaseId, resultId = r.ResultId, component = r.Component,
            version = r.VersionLabel, environment = r.Environment, action = r.Action, outcome = r.Outcome,
            occurredAt = r.OccurredAt, ciUrl = r.CiUrl, isVoided = r.IsVoided,
            webUrl = origin + ReleaseFacts.WebUrl(r.ProjectId, r.ReleaseId!.Value, r.ResultId) });
    }
}
