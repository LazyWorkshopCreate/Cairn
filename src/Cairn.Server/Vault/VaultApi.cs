using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record VaultInput(Guid? IntentId = null, string? Code = null, string? Passphrase = null,
    string? NewPassphrase = null, Guid? ChallengeId = null, string? Action = null, Guid? ItemId = null,
    int? Version = null, int? Revision = null, string? Type = null, string? Title = null, string? Folder = null,
    string[]? Tags = null, Dictionary<string, string>? Fields = null, string? Field = null, string? State = null,
    string? Query = null, string? Tag = null, long? Generation = null, string? Source = null, Guid? WorkspaceId = null,
    Guid? SiteId = null, int? DurationMinutes = null, int? Uses = null, int? Page = null, int? PageSize = null,
    Guid? Device = null, VaultEntry[]? Entries = null);

internal sealed partial class VaultApi(CairnDbContext db, VaultRuntime runtime, VaultKeys keys, TimeProvider clock,
    ServerInstanceSettings instance, CanonicalOriginResolver origins, ExternalAuthConfigurationResolver auth, VaultPolicy policy, IConfiguration configuration,
    AuthorizationCatalog catalog)
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/v1/vault");
        void Route(string method, string path, string action, bool body = false) =>
            group.MapMethods(path, [method], (HttpContext context, VaultApi api) => api.Run(context, action, body));
        Route("GET", "/status", "status");
        Route("POST", "/setup-intents", "intent");
        Route("POST", "/enable", "enable", true);
        Route("POST", "/unlock", "unlock", true);
        Route("POST", "/confirm", "confirm", true);
        Route("POST", "/lock", "lock");
        Route("POST", "/challenges", "challenge", true);
        Route("POST", "/change-passphrase", "change_passphrase", true);
        Route("GET", "/items", "list");
        Route("POST", "/items/search", "search", true);
        Route("GET", "/items/{id:guid}", "item");
        Route("GET", "/items/{id:guid}/versions", "versions");
        Route("POST", "/items", "create", true);
        Route("PATCH", "/items/{id:guid}", "edit", true);
        Route("POST", "/items/{id:guid}/versions", "rotate", true);
        Route("POST", "/items/{id:guid}/field-actions", "field", true);
        Route("DELETE", "/items/{id:guid}", "trash");
        Route("POST", "/items/{id:guid}/restore", "restore");
        Route("POST", "/items/{id:guid}/purge", "purge", true);
        Route("POST", "/items/{id:guid}/versions/{n:int}/promote", "promote", true);
        Route("GET", "/items/{id:guid}/versions/{n:int}/diff", "diff");
        Route("POST", "/items/{id:guid}/disable", "disable_item");
        Route("POST", "/items/{id:guid}/enable", "enable_item");
        Route("GET", "/notes/{note:guid}/links", "links");
        Route("PUT", "/notes/{note:guid}/links/{id:guid}", "link");
        Route("DELETE", "/notes/{note:guid}/links/{id:guid}", "unlink");
        Route("GET", "/receipts/{key:guid}", "receipt");
        Route("GET", "/audit", "audit");
        Route("GET", "/consumers/deepseek", "consumer");
        Route("POST", "/consumers/stop", "stop");
        Route("POST", "/consumers/deepseek/grants", "grant", true);
        Route("POST", "/consumers/deepseek/source", "source", true);
        Route("GET", "/cli-grants", "cli_devices");
        Route("POST", "/cli-grants", "cli_grant", true);
        Route("DELETE", "/cli-grants/{id:guid}", "cli_revoke");
        MapCli(app);
    }

    private ConsumerBinding? changedPolicy;
    private readonly List<Guid> revokedItems = [];
    private bool cli;
    private HttpContext http = null!;
    private VaultInput input = new();
    private VaultState state = null!;
    private VaultTab tab = null!;
    private VaultSlot slot = null!;
    private VaultIdentity identity = null!;
    private DateTimeOffset now;
    private CancellationToken Ct => http.RequestAborted;
    private HttpRequest Request => http.Request;
    private Guid? RouteId(string name) => Guid.TryParse(Request.RouteValues[name]?.ToString(), out var id) ? id : null;
    private void Budget() => runtime.Budget(http.Connection.RemoteIpAddress?.ToString() ?? "local", now);
    private void Recent()
    {
        if (cli) return;
        if (tab.ConfirmedUntil <= now) throw new VaultError(428, "confirmation_required");
    }

    private async Task<IResult> Run(HttpContext context, string action, bool body, bool fromCli = false)
    {
        http = context;
        cli = fromCli;
        try
        {
            if (body)
            {
                var size = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (size is { IsReadOnly: false }) size.MaxRequestBodySize = 512 * 1024;
                if (!Request.HasJsonContentType()) throw VaultError.Invalid();
                try { input = await Request.ReadFromJsonAsync<VaultInput>(Ct) ?? throw VaultError.Invalid(); }
                catch (JsonException) { throw VaultError.Invalid(); }
            }
            if (!await runtime.Gate.WaitAsync(TimeSpan.FromSeconds(3), Ct)) throw new VaultError(429, "rate_limited");
            try
            {
                now = clock.GetUtcNow();
                try
                {
                    await using var tx = await db.Database.BeginTransactionAsync(Ct);
                    if (cli) await AuthenticateCli(); else await Authenticate();
                    var result = cli ? await DispatchCli(action) : await Dispatch(action);
                    await db.SaveChangesAsync(Ct);
                    await tx.CommitAsync(Ct);
                    if (changedPolicy != null)
                    {
                        policy.Publish(changedPolicy);
                        runtime.Cancel();
                    }
                    foreach (var revoked in revokedItems) runtime.Cancel(item: revoked);
                    return result;
                }
                catch (VaultError error) when (error.Code == "invalid_credentials")
                {
                    db.ChangeTracker.Clear();
                    var from = now.AddMinutes(-1);
                    if (await db.Set<VaultAudit>().Where(x => x.Action == action && x.Result == "denied"
                        && x.CreatedAt > from).ExecuteUpdateAsync(s => s.SetProperty(x => x.Count, x => x.Count + 1), Ct) == 0)
                    {
                        db.Add(new VaultAudit { Action = action, Result = "denied", CreatedAt = now });
                        await db.SaveChangesAsync(Ct);
                    }
                    throw;
                }
            }
            finally
            {
                slot?.Dispose();
                runtime.Gate.Release();
            }
        }
        catch (VaultError error)
        {
            if (error.Status == 429) http.Response.Headers.RetryAfter = "60";
            return Results.Json(new { code = error.Code }, statusCode: error.Status);
        }
        catch (BadHttpRequestException) { return Results.BadRequest(new { code = "invalid_request" }); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Results.Json(new { code = "vault_unavailable" }, statusCode: 503);
        }
    }

    private async Task Authenticate()
    {
        var origin = origins.ForRequest(Request);
        var transport = http.Features.Get<RequestTransport>();
        var local = transport is { IsDirectLoopback: true } && transport.PortMatches(Request)
            && RequestTransport.IsLoopbackHost(Request.Host.Host);
        if (origin == null || !(local || Request.IsHttps && origin == origins.Configured)
            || Request.Headers["Sec-Fetch-Site"] != "same-origin"
            || Request.Headers.ContainsKey("Origin") && Request.Headers.Origin != origin
            || Request.Headers.ContainsKey("Authorization") || Request.Headers.ContainsKey("Sec-Purpose")
            || Request.Headers.ContainsKey("Purpose") || Request.Headers["Sec-Fetch-Dest"].ToString() is not ("" or "empty")
            || !Guid.TryParse(http.User.FindFirst("cairn_session_id")?.Value, out var id))
            throw new VaultError(403, "forbidden");
        var session = await db.WebSessions.FromSqlInterpolated(
            $"""SELECT * FROM web_sessions WHERE "Id" = {id} FOR SHARE""").AsNoTracking().SingleOrDefaultAsync(Ct);
        now = clock.GetUtcNow();
        if (session == null || session.RevokedAt != null || session.ExpiresAt <= now || session.UserId != LocalOwner.OwnerId
            || !await db.Owners.AnyAsync(o => o.AuthVersion == session.AuthVersion, Ct))
            throw new VaultError(401, "unauthorized");
        if (session.LoginMethod == "loopback" ? !await auth.CanUseLoopbackAsync(Request, origins, Ct)
            : session.LoginMethod is not ("pairing" or "oidc" or "oauth")) throw new VaultError(403, "forbidden");
        state = (await db.Set<VaultState>().SingleOrDefaultAsync(Ct))!;
        if (state != null && state.InstanceId != instance.InstanceId) throw new CryptographicException();
        identity = new VaultIdentity(id, session.AuthVersion, origin, state?.SessionEpoch ?? 0);
    }

    private IResult Status(VaultTab? active) => Results.Ok(new
    {
        recoveryIsolated = policy.Current.RecoveryIsolated,
        state = state?.State ?? "uninitialized", unlocked = active != null,
        idleExpiresAt = active?.IdleExpiresAt, expiresAt = active?.ExpiresAt, confirmedUntil = active?.ConfirmedUntil
    });

    private void Audit(string action, VaultItem? item = null, Guid? note = null) =>
        db.Add(new VaultAudit { Action = action, Actor = cli ? "cli" : "web", CreatedAt = now, ItemId = item?.Id,
            Version = item?.Version, NoteId = note });

    private async Task<IResult> Dispatch(string action)
    {
        var handle = Request.Headers["X-Vault-Session"].ToString();
        tab = runtime.Find(handle, identity, now)!;
        if (action == "lock")
        {
            if (tab != null) { runtime.Lock(handle); Audit("lock"); }
            return Results.NoContent();
        }
        if (state?.SlotId != null || state?.Verifier != null) slot = keys.Open(state);
        if (action == "status") return Status(tab);
        if (action == "intent")
        {
            if (state?.Verifier != null) throw VaultError.Conflict();
            if (state == null) db.Add(state = new VaultState { InstanceId = instance.InstanceId });
            await db.Set<SetupIntent>().Where(i => i.SessionId == identity.SessionId || i.ExpiresAt <= now).ExecuteDeleteAsync(Ct);
            var intent = new SetupIntent { SessionId = identity.SessionId, Origin = identity.Origin,
                AuthVersion = identity.AuthVersion, Epoch = identity.Epoch, ExpiresAt = now.AddMinutes(10) };
            db.Add(intent);
            Audit(action);
            return Results.Ok(new { intentId = intent.Id, intent.ExpiresAt });
        }
        if (action == "enable")
        {
            Budget();
            if (state?.Verifier != null) throw VaultError.Conflict();
            var intent = await db.Set<SetupIntent>().SingleOrDefaultAsync(i => i.Id == input.IntentId
                && i.SessionId == identity.SessionId && i.AuthVersion == identity.AuthVersion && i.Origin == identity.Origin
                && i.Epoch == identity.Epoch && i.ExpiresAt > now, Ct);
            if (state?.SlotId == null || intent?.CodeHash == null || input.Code?.Length != 32
                || !CryptographicOperations.FixedTimeEquals(intent.CodeHash, VaultRuntime.Hash(input.Code)))
                throw VaultError.Denied();
            VaultRuntime.SetPassword(state, input.Passphrase);
            if (policy.Current.RequirePairing)
            {
                var session = await db.WebSessions.AsNoTracking().SingleAsync(s => s.Id == identity.SessionId, Ct);
                if (session.LoginMethod != "pairing") throw new VaultError(403, "pairing_required");
                changedPolicy = await db.Set<ConsumerBinding>().SingleAsync(Ct);
                changedPolicy.RequirePairing = changedPolicy.RecoveryIsolated;
            }
            await db.Set<SetupIntent>().ExecuteDeleteAsync(Ct);
            Audit(action);
            return Results.Ok(runtime.Issue(identity with { Epoch = state.SessionEpoch }, now));
        }
        if (action == "unlock" && state?.Verifier != null)
        {
            Budget();
            VaultRuntime.Verify(state, input.Passphrase);
            Audit(action);
            return Results.Ok(runtime.Issue(identity, now));
        }
        if (state?.Verifier == null || tab == null) throw new VaultError(423, "vault_locked");
        tab.Touch(now);
        switch (action)
        {
            case "consumer" or "grant" or "source" or "stop":
                return await Consumers(action);
            case "cli_devices" or "cli_grant" or "cli_revoke":
                return await CliGrants(action);
            case "confirm":
                Budget();
                VaultRuntime.Verify(state, input.Passphrase);
                tab.ConfirmedUntil = now.AddMinutes(2);
                Audit(action);
                return Status(tab);
            case "challenge":
                if (input.Action is not ("purge" or "promote" or "change_passphrase" or "grant" or "source" or "cli_grant")) throw VaultError.Invalid();
                var forCli = input.Action == "cli_grant";
                tab.Challenge = new Challenge(Guid.NewGuid(), input.Action, input.ItemId, input.Revision,
                    forCli ? input.DurationMinutes : input.Version, now.AddSeconds(60),
                    input.Action is "grant" or "source" ? Intent() : null, forCli ? input.Device : null);
                return Results.Ok(new { challengeId = tab.Challenge.Id, tab.Challenge.ExpiresAt });
            case "change_passphrase":
                ConfirmAction(action, null, null);
                VaultRuntime.SetPassword(state, input.NewPassphrase);
                Audit(action);
                return Results.NoContent();
            default: return await Items(action);
        }
    }

    private void ConfirmAction(string action, VaultItem? item, int? version)
    {
        var challenge = tab.Challenge;
        if (challenge == null || challenge.Id != input.ChallengeId || challenge.ExpiresAt <= now
            || challenge.Action != action || challenge.ItemId != item?.Id || challenge.Revision != (action == "grant" ? null : item?.Revision)
            || challenge.Version != version) throw new VaultError(428, "confirmation_required");
        tab.Challenge = null;
        Budget();
        VaultRuntime.Verify(state, input.Passphrase);
    }
}
