using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed class ConsumerGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public Guid ItemId { get; set; }
    public int Version { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? SiteId { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int Remaining { get; set; }
    public bool Revoked { get; set; }
    internal string Status(DateTimeOffset now) => Revoked ? "revoked" : ExpiresAt <= now ? "expired"
        : Remaining == 0 ? "exhausted" : "active";
}

// Only a new revision or publish may stamp an authorization. Reindex and rollback never do.
internal sealed class ConsumerWork
{
    public Guid ResourceId { get; set; }
    public Guid ContentId { get; set; }
    public long Generation { get; set; }
    public Guid? GrantId { get; set; }
    public Guid? Admission { get; set; }

    internal static async Task Stamp(CairnDbContext db, Guid resource, Guid content, Guid? workspace, CancellationToken ct)
    {
        var binding = await db.Set<ConsumerBinding>().AsNoTracking().SingleAsync(ct);
        if (binding.Generation == 0) return;
        var jobs = db.Set<ConsumerWork>();
        await jobs.Where(x => x.ResourceId == resource).ExecuteDeleteAsync(ct);
        if (binding.Source == "Disabled") return;
        var work = new ConsumerWork { ResourceId = resource, ContentId = content, Generation = binding.Generation };
        if (binding.Source == "VaultManaged")
        {
            var now = DateTimeOffset.UtcNow;
            work.GrantId = await db.Set<ConsumerGrant>().Where(x => x.Generation == binding.Generation
                && !x.Revoked && x.ExpiresAt > now && x.Remaining > 0 && (workspace != null
                    ? x.WorkspaceId == workspace : x.SiteId == resource)).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
            if (work.GrantId == null) return;
        }
        db.Add(work);
        await db.SaveChangesAsync(ct);
        db.Entry(work).State = EntityState.Detached;
    }
}
