using System.Security.Cryptography;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed class VaultMaintenance(CairnDbContext db, VaultKeys keys, VaultRuntime runtime,
    VaultPolicy policy, ServerInstanceSettings instance, TimeProvider clock)
{
    internal async Task<ControlResponse> ExecuteAsync(ControlRequest command, CancellationToken ct)
    {
        await runtime.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var state = await db.Set<VaultState>().SingleOrDefaultAsync(ct);
            var binding = await db.Set<ConsumerBinding>().SingleAsync(ct);
            if (state != null && state.InstanceId != instance.InstanceId) throw new CryptographicException();
            switch (command.Command)
            {
                case "vault-open-public":
                    if (!binding.RecoveryIsolated || command.Value != "reviewed" || state?.State == "awaiting_setup")
                        return ControlResponse.Failure("Complete vault setup and review all public links before reopening.");
                    if (state != null) using (keys.Open(state)) { }
                    binding.RecoveryIsolated = false;
                    binding.RequirePairing = false;
                    break;
                case "vault-stop":
                    binding.Disable();
                    await db.Set<ConsumerGrant>().Where(x => !x.Revoked).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), ct);
                    await db.Set<VaultCliGrant>().Where(x => x.RevokedAt == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, clock.GetUtcNow()), ct);
                    break;
                case "vault-reset" when state?.Verifier != null:
                    using (keys.Open(state))
                    using (VaultKeys.Recovery(command.Name!, state)) { }
                    await ResetAsync(db, state, binding, false, ct);
                    break;
                case "vault-export" when state?.SlotId != null:
                    keys.Prepare(state, command.Name!);
                    break;
                case "vault-rotate" when state?.Verifier != null:
                    keys.Reconcile(state);
                    using (var old = keys.Open(state))
                        await RewrapAsync(db, keys, state, old, command.Name!, true, ct);
                    break;
                default:
                    return ControlResponse.Failure("No applicable vault operation.");
            }
            db.Add(new VaultAudit { Action = command.Command, Actor = "host", CreatedAt = clock.GetUtcNow() });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            policy.Publish(binding);
            if (command.Command is "vault-stop" or "vault-reset") runtime.Cancel();
            if (command.Command == "vault-rotate") keys.Reconcile(state!);
            return ControlResponse.Success(new { completed = true, binding.RecoveryIsolated, binding.Source, generation = state?.Generation });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ControlResponse.Failure("Vault maintenance failed. Check slot identity, permissions and recovery media.");
        }
        finally { runtime.Gate.Release(); }
    }

    internal static async Task RewrapAsync(CairnDbContext db, VaultKeys keys, VaultState state, VaultSlot old,
        string export, bool rotating, CancellationToken ct)
    {
        var replacement = new VaultState { VaultId = state.VaultId, Generation = state.Generation };
        keys.Prepare(replacement, export);
        if (rotating) keys.BeginRotation(state, replacement);
        using var active = keys.Open(replacement);
        // Bound the working set even with all retained versions at the payload limit.
        while (true)
        {
            var batch = await db.Set<ItemVersion>().Where(v => v.SlotId != replacement.SlotId)
                .OrderBy(v => v.ItemId).ThenBy(v => v.Version).Take(100).ToListAsync(ct);
            if (batch.Count == 0) break;
            foreach (var version in batch) old.Rewrap(version, active);
            await db.SaveChangesAsync(ct);
            foreach (var version in batch) db.Entry(version).State = EntityState.Detached;
        }
        state.SlotId = replacement.SlotId;
        state.KeyCheck = replacement.KeyCheck;
        state.Generation = replacement.Generation;
    }

    internal static async Task ResetAsync(CairnDbContext db, VaultState? state, ConsumerBinding binding,
        bool restore, CancellationToken ct)
    {
        binding.Disable();
        binding.RecoveryIsolated |= restore;
        binding.RequirePairing = true;
        if (state != null)
        {
            state.SessionEpoch++;
            state.ConsumerEpoch++;
            state.Verifier = state.Salt = null;
            state.Iterations = 0;
        }
        await db.Set<ConsumerWork>().ExecuteDeleteAsync(ct);
        await db.Set<ConsumerGrant>().ExecuteDeleteAsync(ct);
        await db.Set<VaultCliGrant>().ExecuteDeleteAsync(ct);
        await db.Set<SetupIntent>().ExecuteDeleteAsync(ct);
        await db.Set<VaultReceipt>().ExecuteDeleteAsync(ct);
        if (!restore)
        {
            await db.Owners.ExecuteUpdateAsync(s => s.SetProperty(x => x.AuthVersion, x => x.AuthVersion + 1), ct);
            await db.WebSessions.Where(x => x.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow), ct);
            await db.DevicePairingCodes.Where(x => x.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow), ct);
            await db.Database.ExecuteSqlRawAsync("""UPDATE "OpenIddictAuthorizations" SET "Status" = 'revoked' WHERE "Status" = 'valid'""", ct);
        }
    }
}
