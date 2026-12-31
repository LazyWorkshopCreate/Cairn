using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Cairn.Server.Vault;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record VaultEntry(string? Type = null, string? Title = null, string? Folder = null,
    string[]? Tags = null, Dictionary<string, string>? Fields = null);

// Owner-granted CLI management. A granted cairn-cli device may organize, write, import and compare
// items, but never receives a value, length or digest, and cannot purge, promote, link or grant.
internal sealed partial class VaultApi
{
    private const int MaxGrantMinutes = 30 * 24 * 60;
    private const int MaxEntries = 100;
    private VaultCliGrant cliGrant = null!;

    private static void MapCli(WebApplication app)
    {
        var group = app.MapGroup("/v1/vault/cli").RequireRateLimiting("vault-cli");
        void Route(string method, string path, string action, bool body = false) =>
            group.MapMethods(path, [method], (HttpContext context, VaultApi api) => api.Run(context, action, body, true));
        Route("GET", "/status", "cli_status");
        Route("POST", "/items/search", "search", true);
        Route("GET", "/items/{id:guid}", "item");
        Route("GET", "/items/{id:guid}/versions", "versions");
        Route("GET", "/items/{id:guid}/versions/{n:int}/diff", "diff");
        Route("POST", "/items", "create", true);
        Route("PATCH", "/items/{id:guid}", "edit", true);
        Route("POST", "/items/{id:guid}/disable", "disable_item");
        Route("POST", "/items/{id:guid}/enable", "enable_item");
        Route("DELETE", "/items/{id:guid}", "trash");
        Route("POST", "/items/{id:guid}/restore", "restore");
        Route("POST", "/import", "import", true);
        Route("POST", "/compare", "compare", true);
        Route("GET", "/receipts/{key:guid}", "receipt");
    }

    private async Task AuthenticateCli()
    {
        var transport = http.Features.Get<RequestTransport>();
        var local = transport is { IsDirectLoopback: true } && transport.PortMatches(Request)
            && RequestTransport.IsLoopbackHost(Request.Host.Host);
        if (!local && !Request.IsHttps) throw new VaultError(403, "https_required");
        if (!McpAuthConstants.HasDeviceAuthMethod(http.User) || http.User.HasClaim(c => c.Type == "cairn_session_id")
            || Request.Headers.ContainsKey("Cookie") || !Guid.TryParse(http.User.GetAuthorizationId(), out var device)
            || await catalog.ActiveClientAsync(device, Ct) != DeviceClientRegistration.ClientId)
            throw new VaultError(403, "forbidden");
        now = clock.GetUtcNow();
        var owner = await db.Owners.AsNoTracking().SingleAsync(Ct);
        state = (await db.Set<VaultState>().SingleOrDefaultAsync(Ct))!;
        if (state != null && state.InstanceId != instance.InstanceId) throw new CryptographicException();
        var key = device.ToString();
        cliGrant = (state?.Verifier == null || policy.Current.RecoveryIsolated ? null
            : await db.Set<VaultCliGrant>().Where(g => g.AuthorizationId == key && g.RevokedAt == null && g.ExpiresAt > now
                && g.AuthVersion == owner.AuthVersion && g.SessionEpoch == state.SessionEpoch)
                .OrderByDescending(g => g.CreatedAt).FirstOrDefaultAsync(Ct))
            ?? throw new VaultError(403, "vault_cli_grant_required");
        cliGrant.LastUsedAt = now;
        identity = new VaultIdentity(cliGrant.Id, owner.AuthVersion, "cli", state!.SessionEpoch);
    }

    private async Task<IResult> DispatchCli(string action)
    {
        slot = keys.Open(state);
        return action switch
        {
            "cli_status" => Results.Ok(new
            {
                state = state.State, grant = new { cliGrant.Id, cliGrant.ExpiresAt },
                items = await Visible.CountAsync(i => i.State == "active", Ct)
            }),
            "import" => await Import(),
            "compare" => await Compare(),
            _ => await Items(action)
        };
    }

    private async Task<IResult> CliGrants(string action)
    {
        var owner = await db.Owners.AsNoTracking().SingleAsync(Ct);
        var active = db.Set<VaultCliGrant>().Where(g => g.RevokedAt == null && g.ExpiresAt > now
            && g.AuthVersion == owner.AuthVersion && g.SessionEpoch == state.SessionEpoch);
        if (action == "cli_devices")
        {
            var grants = await active.AsNoTracking().ToListAsync(Ct);
            var devices = (await catalog.ListAsync(mcp: false, Ct)).Where(d => d.ClientId == DeviceClientRegistration.ClientId
                && !d.Revoked && (d.ExpiresAt == null || d.ExpiresAt > now));
            return Results.Ok(devices.Select(d => new
            {
                authorizationId = d.Id, d.Name, d.AuthorizedAt,
                grant = grants.Where(g => g.AuthorizationId == d.Id).OrderByDescending(g => g.CreatedAt)
                    .Select(g => new { g.Id, g.CreatedAt, g.ExpiresAt, g.LastUsedAt }).FirstOrDefault()
            }));
        }
        if (action == "cli_revoke")
        {
            var id = RouteId("id");
            var grant = await db.Set<VaultCliGrant>().SingleOrDefaultAsync(g => g.Id == id && g.RevokedAt == null, Ct)
                ?? throw VaultError.Missing();
            grant.RevokedAt = now;
            Audit(action);
            return Results.NoContent();
        }
        var minutes = input.DurationMinutes ?? 0;
        if (minutes is < 1 or > MaxGrantMinutes || input.Device is not Guid device) throw VaultError.Invalid();
        if (policy.Current.RecoveryIsolated) throw VaultError.Conflict();
        if (await catalog.ActiveClientAsync(device, Ct) != DeviceClientRegistration.ClientId) throw VaultError.Missing();
        if (tab.Challenge?.Device != device) throw new VaultError(428, "confirmation_required");
        ConfirmAction(action, null, minutes);
        var key = device.ToString();
        await active.Where(g => g.AuthorizationId == key)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, now), Ct);
        db.Add(new VaultCliGrant
        {
            AuthorizationId = key, GrantedBy = identity.SessionId, AuthVersion = owner.AuthVersion,
            SessionEpoch = state.SessionEpoch, CreatedAt = now, ExpiresAt = now.AddMinutes(minutes)
        });
        Audit(action);
        return Results.NoContent();
    }

    private VaultEntry[] Entries()
    {
        var entries = input.Entries;
        if (entries is not { Length: > 0 and <= MaxEntries } || entries.Any(e => e.Fields is not { Count: > 0 }))
            throw VaultError.Invalid();
        return entries;
    }

    private async Task<List<(VaultItem Item, VaultPayload Payload)>> ActiveIndex(bool tracking)
    {
        var items = tracking ? db.Set<VaultItem>() : db.Set<VaultItem>().AsNoTracking();
        // AsNoTracking anywhere in a query disables tracking for the whole query, including the items.
        var versions = tracking ? db.Set<ItemVersion>() : db.Set<ItemVersion>().AsNoTracking();
        var rows = from item in items
                   where item.State == "active"
                   join row in versions on new { ItemId = item.Id, item.Version }
                       equals new { row.ItemId, row.Version }
                   select new { item, row };
        var result = new List<(VaultItem, VaultPayload)>();
        await foreach (var pair in rows.AsAsyncEnumerable().WithCancellation(Ct)) result.Add((pair.item, Read(pair.row)));
        return result;
    }

    private static List<(VaultItem Item, VaultPayload Payload)> Matching(
        List<(VaultItem Item, VaultPayload Payload)> index, VaultEntry entry)
    {
        var folder = string.IsNullOrEmpty(entry.Folder) ? null : entry.Folder;
        return index.Where(x => x.Payload.Type == entry.Type && x.Payload.Title == entry.Title
            && x.Payload.Folder == folder).ToList();
    }

    // Upsert by (type, title, folder). Unchanged content writes nothing; changed content appends a version.
    private async Task<IResult> Import()
    {
        var entries = Entries();
        var index = await ActiveIndex(tracking: true);
        var total = await Visible.CountAsync(Ct);
        var results = new List<object>();
        foreach (var entry in entries)
        {
            var request = new VaultInput(Type: entry.Type, Title: entry.Title, Folder: entry.Folder, Tags: entry.Tags,
                Fields: entry.Fields);
            var matches = Matching(index, entry);
            if (matches.Count > 1)
            {
                results.Add(new { title = entry.Title, status = "ambiguous", ids = matches.Select(m => m.Item.Id) });
                continue;
            }
            if (matches.Count == 0)
            {
                if (total >= 2000) throw VaultError.Conflict();
                var created = new VaultItem { CreatedAt = now };
                var payload = VaultPayload.Apply(request, null);
                db.Add(created);
                await Append(created, payload);
                created.Revision++;
                total++;
                index.Add((created, payload));
                Audit("create", created);
                results.Add(new { title = entry.Title, id = created.Id, status = "created", created.Version });
                continue;
            }
            var (item, previous) = matches[0];
            var next = VaultPayload.Apply(request, previous);
            if (VaultPayload.Diff(previous, next).All(d => d.Status == "unchanged"))
            {
                results.Add(new { title = entry.Title, id = item.Id, status = "unchanged", item.Version });
                continue;
            }
            await Append(item, next);
            item.Revision++;
            index[index.FindIndex(x => x.Item.Id == item.Id)] = (item, next);
            if (await db.Set<ConsumerGrant>().Where(g => g.ItemId == item.Id && !g.Revoked)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.Revoked, true), Ct) != 0)
                revokedItems.Add(item.Id);
            Audit("edit", item);
            results.Add(new { title = entry.Title, id = item.Id, status = "updated", item.Version });
        }
        return Results.Ok(new { results });
    }

    // Constant-time comparison of submitted values with the current version. Returns only match/drift states.
    private async Task<IResult> Compare()
    {
        var entries = Entries();
        var index = await ActiveIndex(tracking: false);
        var results = new List<object>();
        foreach (var entry in entries)
        {
            var matches = Matching(index, entry);
            if (matches.Count != 1)
            {
                results.Add(new { title = entry.Title, status = matches.Count == 0 ? "missing" : "ambiguous" });
                continue;
            }
            var (item, payload) = matches[0];
            if (runtime.CoolingDown(item.Id, now))
            {
                results.Add(new { title = entry.Title, id = item.Id, status = "cooldown" });
                continue;
            }
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in entry.Fields!)
            {
                if (!payload.Fields.TryGetValue(name, out var current))
                {
                    fields[name] = value.Length == 0 ? "match" : "missing";
                    continue;
                }
                var a = Encoding.UTF8.GetBytes(current);
                var b = Encoding.UTF8.GetBytes(value);
                try { fields[name] = CryptographicOperations.FixedTimeEquals(a, b) ? "match" : "drift"; }
                finally
                {
                    CryptographicOperations.ZeroMemory(a);
                    CryptographicOperations.ZeroMemory(b);
                }
            }
            var drift = fields.Values.Any(s => s != "match");
            runtime.Compared(item.Id, drift, now);
            results.Add(new { title = entry.Title, id = item.Id, status = drift ? "drift" : "match", fields });
        }
        db.Add(new VaultAudit { Action = "compare", Actor = "cli", CreatedAt = now, Count = entries.Length });
        return Results.Ok(new { results });
    }
}
