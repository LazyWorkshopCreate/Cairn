using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Releases;

public static class ReleaseFacts
{
    // Apply the viewer's project scope when composing this query. Each non-voided attempt contributes one fact.
    public static IQueryable<SoftwareReleaseEntry> EffectiveResults(CairnDbContext db) =>
        db.SoftwareReleaseEntries.AsNoTracking().Where(e => e.Kind == "result"
            && db.SoftwareReleases.Any(r => r.Id == e.ReleaseId && r.VoidedAt == null)
            && !db.SoftwareReleaseEntries.Any(next => next.ReleaseId == e.ReleaseId && next.SupersedesId == e.Id));

    public static string WebUrl(Guid projectId, Guid releaseId, Guid? resultId = null)
    {
        var path = $"/tasks/{projectId:D}/releases/{releaseId:D}";
        return resultId is Guid id ? $"{path}?result={id:D}" : path;
    }
}
