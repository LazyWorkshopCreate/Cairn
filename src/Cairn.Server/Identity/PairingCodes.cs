using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

public sealed record PairingLink(string Code, DateTimeOffset ExpiresAt, string? Link, string? SetupUrl);

public sealed class PairingCodes(CairnDbContext db, TimeProvider clock)
{
    internal const string GrantType = "urn:cairn:params:oauth:grant-type:pairing_code";

    internal static string? ClientFor(string kind) => kind switch
    {
        "desktop" => DeviceClientRegistration.DesktopClientId,
        "cli" => DeviceClientRegistration.ClientId,
        _ => null
    };

    internal async Task<PairingLink> IssueAsync(string kind, string? name, string origin, CancellationToken ct, TimeSpan? lifetime = null)
    {
        if (kind is not ("desktop" or "cli" or "web")) throw new ArgumentException("Invalid pairing target.");
        name = name?.Trim();
        if (name is { Length: > 80 } || name?.Any(char.IsControl) == true) throw new ArgumentException("Invalid device name.");
        if (string.IsNullOrEmpty(origin)) throw new ArgumentException("Configure CAIRN_PUBLIC_BASE_URL or use a verified local origin.");

        var code = NewSecret();
        var now = clock.GetUtcNow();
        var row = new DevicePairingCode
        {
            CodeHash = Hash(code), TargetKind = kind, ClientId = ClientFor(kind),
            SuggestedDeviceName = name ?? "", AuthVersion = await db.Owners.Select(owner => owner.AuthVersion).SingleAsync(ct),
            CreatedAt = now, ExpiresAt = now + (lifetime ?? TimeSpan.FromMinutes(10))
        };
        db.DevicePairingCodes.Add(row);
        await db.SaveChangesAsync(ct);
        var link = kind switch
        {
            "web" => origin + "/pair-web#k=" + code,
            "desktop" => "cairn://pair?s=" + Uri.EscapeDataString(origin) + "&k=" + code,
            _ => null
        };
        return new PairingLink(code, row.ExpiresAt, link, kind == "cli" ? origin + "/agent-setup.md" : null);
    }

    internal async Task<(LocalOwner Owner, string Name)?> ClaimAsync(string? code, string kind, string? clientId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Pairing requires a transaction.");
        if (!IsSecret(code)) return null;
        var now = clock.GetUtcNow();
        var owner = await db.Owners.AsNoTracking().SingleAsync(ct);
        var hash = Hash(code!);
        var claim = db.DevicePairingCodes.Where(row => row.CodeHash == hash && row.TargetKind == kind
            && row.ClientId == clientId && row.AuthVersion == owner.AuthVersion && row.ConsumedAt == null
            && row.RevokedAt == null && row.ExpiresAt > now
            && db.Owners.Any(current => current.Id == owner.Id && current.AuthVersion == row.AuthVersion));
        if (await claim.ExecuteUpdateAsync(set => set.SetProperty(row => row.ConsumedAt, now), ct) != 1) return null;
        var name = await db.DevicePairingCodes.Where(row => row.CodeHash == hash).Select(row => row.SuggestedDeviceName).SingleAsync(ct);
        return (owner, name);
    }

    internal static string NewSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    internal static bool IsSecret(string? value) => value is { Length: 43 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
}
