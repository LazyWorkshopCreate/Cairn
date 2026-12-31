using System.Text.Json;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Cairn.Server.Identity;

public sealed record DeviceAuthorization(string Id, string ClientId, string Name, DateTimeOffset? AuthorizedAt,
    DateTimeOffset? ExpiresAt, bool Revoked, string[] Scopes,
    string? AuthSource = null, string? ProviderSlug = null, string? ProviderDisplayName = null);

public sealed record BrowserSessionEntry(Guid Id, string LoginMethod, string? UserAgent, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, DateTimeOffset RefreshExpiresAt, DateTimeOffset? RevokedAt,
    string? AuthSource = null, string? ProviderSlug = null, string? ProviderDisplayName = null,
    Guid? ExternalIdentityId = null);

public sealed class AuthorizationCatalog(CairnDbContext db, IOpenIddictAuthorizationManager authorizations,
    IOpenIddictApplicationManager applications, TimeProvider clock, Vault.VaultRuntime runtime)
{
    internal async Task<IReadOnlyList<DeviceAuthorization>> ListAsync(bool mcp, CancellationToken ct)
    {
        var ownerId = await db.Owners.Select(owner => owner.Id).SingleAsync(ct);
        var result = new List<DeviceAuthorization>();
        await foreach (var row in authorizations.FindBySubjectAsync(ownerId.ToString(), ct))
        {
            var client = await GetClientAsync(row, ct);
            if (!Matches(client, mcp)) continue;
            var properties = await authorizations.GetPropertiesAsync(row, ct);
            var expires = properties.TryGetValue("expires_at", out var stamp) && stamp.TryGetDateTimeOffset(out var date)
                ? date : (DateTimeOffset?)null;
            result.Add(new DeviceAuthorization((await authorizations.GetIdAsync(row, ct))!, client!,
                properties.TryGetValue("device_name", out var name) ? name.GetString() ?? "" : "",
                await authorizations.GetCreationDateAsync(row, ct), expires,
                await authorizations.GetStatusAsync(row, ct) != Statuses.Valid,
                properties.TryGetValue("scopes", out var scopes) ? scopes.Deserialize<string[]>() ?? []
                    : (await authorizations.GetScopesAsync(row, ct)).ToArray(),
                properties.TryGetValue("auth_source", out var authSource) ? authSource.GetString() : null,
                properties.TryGetValue("provider_slug", out var providerSlug) ? providerSlug.GetString() : null,
                properties.TryGetValue("provider_display_name", out var providerName) ? providerName.GetString() : null));
        }
        return result.OrderByDescending(item => item.AuthorizedAt).ToList();
    }

    internal Task<List<BrowserSessionEntry>> WebSessionsAsync(CancellationToken ct) =>
        db.WebSessions.AsNoTracking().OrderByDescending(row => row.CreatedAt)
            .Select(row => new BrowserSessionEntry(row.Id, row.LoginMethod, row.UserAgent,
                row.CreatedAt, row.ExpiresAt, row.RefreshExpiresAt, row.RevokedAt,
                row.LoginMethod, row.AuthProviderSlug, row.AuthProviderDisplayName, row.ExternalIdentityId)).ToListAsync(ct);

    internal async Task<bool> RevokeAsync(string id, bool mcp, CancellationToken ct, bool requireActive = false)
    {
        var row = await authorizations.FindByIdAsync(id, ct);
        if (row is null || !Matches(await GetClientAsync(row, ct), mcp)) return false;
        await db.Set<Vault.VaultCliGrant>().Where(g => g.AuthorizationId == id && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, clock.GetUtcNow()), ct);
        if (await authorizations.GetStatusAsync(row, ct) == Statuses.Revoked) return !requireActive;
        return await authorizations.TryRevokeAsync(row, ct);
    }

    // Client ID of a still-valid authorization, or null.
    internal async Task<string?> ActiveClientAsync(Guid id, CancellationToken ct)
    {
        var row = await authorizations.FindByIdAsync(id.ToString(), ct);
        return row is null || await authorizations.GetStatusAsync(row, ct) != Statuses.Valid
            ? null : await GetClientAsync(row, ct);
    }

    internal async Task<bool> RevokeWebAsync(Guid id, CancellationToken ct)
    {
        using var gate = await runtime.EnterAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        var changed = await db.WebSessions.Where(row => row.Id == id && row.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, now), ct);
        await db.Set<Vault.ConsumerGrant>().Where(x => x.SessionId == id && !x.Revoked)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), ct);
        await tx.CommitAsync(ct);
        runtime.Cancel(session: id);
        return changed == 1;
    }

    private async ValueTask<string?> GetClientAsync(object row, CancellationToken ct)
    {
        var id = await authorizations.GetApplicationIdAsync(row, ct);
        return id is not null && await applications.FindByIdAsync(id, ct) is { } app
            ? await applications.GetClientIdAsync(app, ct) : null;
    }

    private static bool Matches(string? client, bool mcp) => mcp
        ? client == McpAuthConstants.PersonalMcpTokenClientId
        : client is DeviceClientRegistration.ClientId or DeviceClientRegistration.DesktopClientId;
}
