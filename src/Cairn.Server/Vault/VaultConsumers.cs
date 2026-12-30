using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed record ConsumerIntent(long Generation, Guid? WorkspaceId, Guid? SiteId, int Minutes, int Uses, string? Source);

internal sealed partial class VaultApi
{
    private ConsumerIntent Intent() => new(input.Generation ?? throw VaultError.Invalid(), input.WorkspaceId,
        input.SiteId, input.DurationMinutes ?? 60, input.Uses ?? 0, input.Source);

    private async Task<IResult> Consumers(string action)
    {
        var binding = await db.Set<ConsumerBinding>().SingleAsync(Ct);
        if (action == "consumer")
        {
            var grant = await db.Set<ConsumerGrant>().SingleOrDefaultAsync(g => g.Generation == binding.Generation, Ct);
            return Results.Ok(new
            {
                binding.Source, binding.Generation,
                legacyConfigured = !string.IsNullOrWhiteSpace(configuration["DeepSeek:ApiKey"]),
                grant = grant == null ? null : new
                {
                    grant.Id, grant.ItemId, grant.Version, grant.WorkspaceId, grant.SiteId,
                    grant.ExpiresAt, grant.Remaining, status = grant.Status(now)
                }
            });
        }

        VaultItem? item = null;
        if (action == "stop") binding.Disable();
        else
        {
            if (action != input.Action || input.Generation != binding.Generation || binding.RecoveryIsolated)
                throw VaultError.Conflict();
            if (tab.Challenge?.Consumer != Intent()) throw new VaultError(428, "confirmation_required");
            if (action == "grant")
            {
                var intent = Intent();
                if (intent.Minutes is < 1 or > 1440 || intent.Uses is < 1 or > 500 || intent.Source != null
                    || (intent.SiteId == null) == (intent.WorkspaceId == null)) throw VaultError.Invalid();
                if (intent.WorkspaceId is Guid workspace
                    ? !await WorkspaceAccessService.ReadableBy(db, LocalOwner.OwnerId).AnyAsync(w => w.Id == workspace, Ct)
                    : !await db.Sites.AnyAsync(s => s.Id == intent.SiteId && s.OwnerUserId == LocalOwner.OwnerId, Ct))
                    throw VaultError.Missing();
                item = await Visible.SingleOrDefaultAsync(i => i.Id == input.ItemId && i.State == "active", Ct)
                    ?? throw VaultError.Missing();
                if (item.DisabledAt != null) throw new VaultError(409, "item_disabled");
                if (item.Version != input.Version || Read(await Current(item)).Type != "token") throw VaultError.Conflict();
                ConfirmAction(action, item, input.Version);
                binding.Source = "VaultManaged";
                db.Add(new ConsumerGrant
                {
                    Generation = ++binding.Generation, ItemId = item.Id, Version = item.Version,
                    WorkspaceId = intent.WorkspaceId, SiteId = intent.SiteId, SessionId = identity.SessionId,
                    Remaining = intent.Uses, ExpiresAt = now.AddMinutes(intent.Minutes)
                });
            }
            else
            {
                if (input.Source != "Legacy") throw VaultError.Invalid();
                ConfirmAction(action, null, null);
                binding.Generation++;
                binding.Source = "Legacy";
            }
        }
        await db.Set<ConsumerGrant>().Where(g => !g.Revoked).ExecuteUpdateAsync(s => s.SetProperty(g => g.Revoked, true), Ct);
        changedPolicy = binding;
        Audit(action, item);
        return Results.NoContent();
    }
}
