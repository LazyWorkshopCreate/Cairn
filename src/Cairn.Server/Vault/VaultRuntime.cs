using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed class VaultError(int status, string code) : Exception
{
    public int Status => status;
    public string Code => code;
    internal static VaultError Invalid() => new(400, "invalid_request");
    internal static VaultError Denied() => new(400, "invalid_credentials");
    internal static VaultError Conflict() => new(409, "state_conflict");
    internal static VaultError Missing() => new(404, "not_found");
}

internal record VaultIdentity(Guid SessionId, long AuthVersion, string Origin, long Epoch);
internal record Challenge(Guid Id, string Action, Guid? ItemId, int? Revision, int? Version, DateTimeOffset ExpiresAt, ConsumerIntent? Consumer, Guid? Device = null);
internal sealed class VaultTab(VaultIdentity identity, DateTimeOffset now)
{
    public VaultIdentity Identity => identity;
    public DateTimeOffset ExpiresAt { get; } = now.AddMinutes(15);
    public DateTimeOffset IdleExpiresAt { get; private set; } = now.AddMinutes(5);
    public DateTimeOffset ConfirmedUntil { get; set; } = now.AddMinutes(2);
    public Challenge? Challenge { get; set; }
    public bool Expired(DateTimeOffset time) => time >= ExpiresAt || time >= IdleExpiresAt;
    public void Touch(DateTimeOffset time) => IdleExpiresAt = time.AddMinutes(5) < ExpiresAt ? time.AddMinutes(5) : ExpiresAt;
}

// Single writer per data directory. All tab, challenge, KDF and active-slot operations use this gate.
public sealed class VaultRuntime
{
    internal readonly SemaphoreSlim Gate = new(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Flight> flights = new();
    private sealed record Flight(Guid? Session, Guid? Item, CancellationTokenSource Cancellation);

    internal void Track(Guid id, ConsumerGrant? grant, CancellationTokenSource cancellation) =>
        flights[id] = new Flight(grant?.SessionId, grant?.ItemId, cancellation);
    internal void Forget(Guid id) => flights.TryRemove(id, out _);
    internal void Cancel(Guid? item = null, Guid? session = null)
    {
        foreach (var flight in flights.Values)
            if ((item == null || item == flight.Item) && (session == null || session == flight.Session))
                try { _ = flight.Cancellation.CancelAsync(); }
                catch (ObjectDisposedException) { /* Already completed. */ }
    }

    internal async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        return new Lease(Gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private readonly Dictionary<string, VaultTab> tabs = [];
    private readonly Queue<(string Source, DateTimeOffset At)> attempts = new();
    internal static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    private static string Digest(string handle) => Convert.ToHexString(Hash(handle));

    internal void Budget(string source, DateTimeOffset now)
    {
        while (attempts.TryPeek(out var first) && first.At <= now.AddMinutes(-1)) attempts.Dequeue();
        if (attempts.Count >= 30 || attempts.Count(x => x.Source == source) >= 12)
            throw new VaultError(429, "rate_limited");
        attempts.Enqueue((source, now));
    }

    internal VaultTab? Find(string handle, VaultIdentity identity, DateTimeOffset now)
    {
        foreach (var pair in tabs.Where(p => p.Value.Expired(now)).ToArray()) tabs.Remove(pair.Key);
        return handle.Length == 64 && tabs.TryGetValue(Digest(handle), out var tab) && tab.Identity == identity ? tab : null;
    }

    internal object Issue(VaultIdentity identity, DateTimeOffset now)
    {
        var handle = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tab = new VaultTab(identity, now);
        tabs.Add(Digest(handle), tab);
        return new { handle, tab.IdleExpiresAt, tab.ExpiresAt, tab.ConfirmedUntil };
    }

    internal void Lock(string handle) => tabs.Remove(Digest(handle));

    // Anti-oracle breaker for CLI value comparison: 5 drifts on one item within 15 minutes pause it for 15 minutes.
    private readonly Dictionary<Guid, (int Drifts, DateTimeOffset Since, DateTimeOffset Until)> comparisons = [];

    internal bool CoolingDown(Guid item, DateTimeOffset now) =>
        comparisons.TryGetValue(item, out var entry) && entry.Until > now;

    internal void Compared(Guid item, bool drift, DateTimeOffset now)
    {
        if (!drift)
        {
            comparisons.Remove(item);
            return;
        }
        (int Drifts, DateTimeOffset Since, DateTimeOffset Until) entry = comparisons.TryGetValue(item, out var found)
            && found.Since > now.AddMinutes(-15) ? found : (0, now, DateTimeOffset.MinValue);
        entry.Drifts++;
        if (entry.Drifts >= 5) entry = (0, now, now.AddMinutes(15));
        comparisons[item] = entry;
    }

    private static byte[] Derive(string? passphrase, byte[] salt, int rounds)
    {
        if (passphrase is null || passphrase.Length > 256 || passphrase.EnumerateRunes().Count() is < 15 or > 128)
            throw VaultError.Invalid();
        return Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, rounds, HashAlgorithmName.SHA256, 32);
    }

    internal static void Verify(VaultState state, string? passphrase)
    {
        var derived = Derive(passphrase, state.Salt!, state.Iterations);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(derived, state.Verifier)) throw VaultError.Denied();
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    internal static void SetPassword(VaultState state, string? passphrase)
    {
        state.Iterations = 600000;
        state.Salt = RandomNumberGenerator.GetBytes(16);
        state.Verifier = Derive(passphrase, state.Salt, state.Iterations);
        state.SessionEpoch++;
    }
}

internal sealed class VaultSetup(CairnDbContext db, VaultRuntime runtime, VaultKeys keys,
    TimeProvider clock, ServerInstanceSettings instance)
{
    internal async Task<ControlResponse> RunAsync(ControlRequest command, CancellationToken ct)
    {
        await runtime.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var state = await db.Set<VaultState>().SingleOrDefaultAsync(ct);
            if (state == null || state.InstanceId != instance.InstanceId || state.Verifier != null)
                return ControlResponse.Failure("No pending vault setup.");
            var now = clock.GetUtcNow();
            var intents = db.Set<SetupIntent>();
            await intents.ExecuteUpdateAsync(s => s.SetProperty(x => x.CodeHash, (byte[]?)null), ct);
            var cancel = command.Command == "vault-cancel";
            string? code = null;
            if (!cancel)
            {
                if (!Guid.TryParse(command.Value, out var id) || command.Name == null) throw VaultError.Invalid();
                var intent = await intents.SingleOrDefaultAsync(x => x.Id == id && x.ExpiresAt > now
                    && x.Epoch == state.SessionEpoch && db.WebSessions.Any(s => s.Id == x.SessionId
                    && s.AuthVersion == x.AuthVersion && s.RevokedAt == null && s.ExpiresAt > now)
                    && db.Owners.Any(o => o.AuthVersion == x.AuthVersion), ct) ?? throw VaultError.Missing();
                keys.Prepare(state, command.Name);
                code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                intent.CodeHash = VaultRuntime.Hash(code);
                intent.ExpiresAt = now.AddMinutes(10);
            }
            else await intents.ExecuteDeleteAsync(ct);
            db.Add(new VaultAudit { CreatedAt = now, Actor = "host", Action = command.Command });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return ControlResponse.Success(new { code, cancelled = cancel });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ControlResponse.Failure("Vault setup failed. Check the pending operation, private key directory and new recovery file.");
        }
        finally { runtime.Gate.Release(); }
    }
}
