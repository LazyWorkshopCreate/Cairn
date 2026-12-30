using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

// This row exists even when no vault has ever been enabled.
internal sealed class ConsumerBinding
{
    public int Id { get; set; } = 1;
    public string Source { get; set; } = "Legacy";
    public long Generation { get; set; }
    public bool RecoveryIsolated { get; set; }
    public bool RequirePairing { get; set; }

    internal void Disable()
    {
        Source = "Disabled";
        Generation++;
    }
}

internal sealed class VaultPolicy
{
    private volatile ConsumerBinding? current;
    internal ConsumerBinding Current => current ?? throw new InvalidOperationException("Vault policy not initialized.");
    internal void Publish(ConsumerBinding binding) => current = binding;

    internal async Task InitializeAsync(CairnDbContext db, CancellationToken ct) =>
        Publish(await db.Set<ConsumerBinding>().AsNoTracking().SingleAsync(ct));
}
