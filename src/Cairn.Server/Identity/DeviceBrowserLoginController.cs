using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

[ApiController, PublicSurface, EnableRateLimiting("auth")]
public sealed class DeviceBrowserLoginController : ControllerBase
{
    private const string StaticErrorCsp = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ExchangeCodeLifetime = TimeSpan.FromSeconds(60);

    private CairnDbContext Db => HttpContext.RequestServices.GetRequiredService<CairnDbContext>();
    private ExternalAuthConfigurationResolver Resolver => HttpContext.RequestServices.GetRequiredService<ExternalAuthConfigurationResolver>();
    private OidcTransactionCookie TxCookie => HttpContext.RequestServices.GetRequiredService<OidcTransactionCookie>();
    private OidcExternalAuthAdapter OidcAdapter => HttpContext.RequestServices.GetRequiredService<OidcExternalAuthAdapter>();
    private GitHubExternalAuthAdapter GitHubAdapter => HttpContext.RequestServices.GetRequiredService<GitHubExternalAuthAdapter>();
    private CanonicalUrlBuilder Urls => HttpContext.RequestServices.GetRequiredService<CanonicalUrlBuilder>();
    private CanonicalOriginResolver Origins => HttpContext.RequestServices.GetRequiredService<CanonicalOriginResolver>();
    private BrowserCsrf Csrf => HttpContext.RequestServices.GetRequiredService<BrowserCsrf>();
    private WriteFreeze Freeze => HttpContext.RequestServices.GetRequiredService<WriteFreeze>();
    private TimeProvider Clock => HttpContext.RequestServices.GetRequiredService<TimeProvider>();

    public sealed record StartDeviceLoginRequest(
        string ClientId,
        string? DeviceName,
        string? ProviderSlug,
        string CodeChallenge,
        string ClientState,
        string RedirectMode,
        int? LoopbackPort);

    public sealed record SelectProviderRequest(
        Guid RequestId,
        string PageToken,
        int RequestVersion,
        string ProviderSlug);

    public sealed record DecisionRequest(
        Guid RequestId,
        string PageToken,
        int RequestVersion);

    [HttpPost("/v1/auth/device-login/start"), BrowserCsrfExempt, RequestSizeLimit(4096)]
    public async Task<IActionResult> Start(StartDeviceLoginRequest request, CancellationToken ct)
    {
        SetNoStore();
        // Defense-in-depth non-browser header guard (also enforced in Program.cs).
        if (Request.Headers.ContainsKey("Origin") || Request.Headers.ContainsKey("Sec-Fetch-Site")
            || Request.Headers.ContainsKey("Cookie") || Request.Headers.ContainsKey("Authorization"))
            return StatusCode(StatusCodes.Status403Forbidden);

        if (request.ClientId is not (DeviceClientRegistration.ClientId or DeviceClientRegistration.DesktopClientId))
            return BadRequest(new { error = "invalid_client", message = "无效的客户端标识。" });

        var deviceName = request.DeviceName?.Trim() ?? string.Empty;
        if (deviceName.Length > 80 || deviceName.Any(char.IsControl))
            return BadRequest(new { error = "invalid_device_name", message = "设备名称不合法。" });

        if (!ExternalAuthConstants.IsValidCodeChallenge(request.CodeChallenge))
            return BadRequest(new { error = "invalid_code_challenge", message = "PKCE codeChallenge 格式无效。" });

        if (!ExternalAuthConstants.IsValidClientState(request.ClientState))
            return BadRequest(new { error = "invalid_client_state", message = "clientState 格式无效。" });

        if (request.RedirectMode == ExternalAuthConstants.RedirectModeLoopback)
        {
            if (request.LoopbackPort is not (>= 1024 and <= 65535))
                return BadRequest(new { error = "invalid_loopback_port", message = "回环端口须在 1024–65535 之间。" });
        }
        else if (request.RedirectMode == ExternalAuthConstants.RedirectModeManualCode)
        {
            if (request.LoopbackPort is not null)
                return BadRequest(new { error = "invalid_loopback_port", message = "manual_code 模式不得指定回环端口。" });
        }
        else
        {
            return BadRequest(new { error = "invalid_redirect_mode", message = "redirectMode 必须为 loopback 或 manual_code。" });
        }

        var origin = Urls.Origin;
        if (string.IsNullOrEmpty(origin))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "canonical_origin_required" });

        var resolved = await Resolver.ResolveAsync(ct);
        if (resolved.PublicProviders.Count == 0)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "external_auth_unavailable" });

        string? providerSlug = null;
        if (!string.IsNullOrWhiteSpace(request.ProviderSlug))
        {
            var candidate = request.ProviderSlug.Trim();
            if (!resolved.PublicProviders.Any(p => string.Equals(p.Slug, candidate, StringComparison.Ordinal)))
                return BadRequest(new { error = "provider_unavailable", message = "指定的登录提供商不可用。" });
            providerSlug = candidate;
        }

        await TryCleanupExpiredTicketsAsync(ct);

        var now = Clock.GetUtcNow();
        var rawHandle = PairingCodes.NewSecret();
        var entity = new DeviceLoginRequest
        {
            Id = Guid.NewGuid(),
            HandleHash = PairingCodes.Hash(rawHandle),
            ClientId = request.ClientId,
            DeviceName = deviceName,
            ProviderSlug = providerSlug,
            CodeChallenge = request.CodeChallenge,
            ClientState = request.ClientState,
            RedirectMode = request.RedirectMode,
            LoopbackPort = request.LoopbackPort,
            Status = ExternalAuthConstants.DeviceStatusPending,
            Version = 1,
            CreatedAt = now,
            ExpiresAt = now + RequestLifetime
        };
        Db.DeviceLoginRequests.Add(entity);
        await Db.SaveChangesAsync(ct);

        var authorizeUrl = $"{origin}{OidcRequest.DeviceAuthorizePath}?h={Uri.EscapeDataString(rawHandle)}";
        return StatusCode(StatusCodes.Status201Created, new
        {
            requestId = entity.Id,
            authorizeUrl,
            expiresAt = entity.ExpiresAt
        });
    }

    [HttpGet("/v1/auth/oidc/device-authorize")]
    public async Task<IActionResult> Authorize(CancellationToken ct)
    {
        SetNoStore();
        var origin = Urls.Origin;
        if (string.IsNullOrEmpty(origin) || !string.Equals(Origins.ForRequest(Request), origin, StringComparison.Ordinal))
            return StaticError(403, "请在规范管理域名下打开此授权链接。");

        var handle = HttpContext.Features.Get<OidcRequest>()?.DeviceHandle;
        if (!PairingCodes.IsSecret(handle))
            return StaticError(403, "授权链接无效或已过期。");

        var now = Clock.GetUtcNow();
        var handleHash = PairingCodes.Hash(handle!);
        var resolved = await Resolver.ResolveAsync(ct);
        if (resolved.PublicProviders.Count == 0)
            return StaticError(503, "当前没有可用的第三方登录提供商。");

        var browserToken = PairingCodes.NewSecret();
        var pageToken = PairingCodes.NewSecret();
        DeviceLoginRequest row;
        await using (var tx = await Db.Database.BeginTransactionAsync(ct))
        {
            var locked = await Db.DeviceLoginRequests.FromSqlInterpolated(
                $"""SELECT * FROM device_login_requests WHERE "HandleHash" = {handleHash} FOR UPDATE""").SingleOrDefaultAsync(ct);
            if (locked is null || locked.Status != ExternalAuthConstants.DeviceStatusPending || locked.ExpiresAt <= now)
                return StaticError(403, "授权链接无效或已过期。");
            locked.PageTokenHash = PairingCodes.Hash(pageToken);
            locked.Version += 1;
            await Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            row = locked;
        }

        var remaining = row.ExpiresAt - now;
        TxCookie.WriteDeviceAuthCookie(HttpContext, row.Id, browserToken, remaining);

        if (row.ProviderSlug is { } slug
            && resolved.PublicProviders.FirstOrDefault(p => p.Slug == slug) is { } preselected)
        {
            try
            {
                var redirectUrl = await StartProviderFlowAsync(preselected, row.Id, browserToken, origin, ct);
                Response.Headers.Location = redirectUrl;
                return StatusCode(StatusCodes.Status302Found);
            }
            catch (OidcProviderUnavailable)
            {
                return StaticError(503, "暂时无法连接身份提供方，请稍后重试。");
            }
        }

        var nonce = NewNonce();
        var csrfToken = Csrf.Issue(HttpContext);
        Response.Headers.ContentSecurityPolicy = InteractiveCsp(nonce);
        var providerItemsJson = JsonSerializer.Serialize(
            resolved.PublicProviders.Select(p => new { slug = p.Slug, kind = p.Kind, displayName = p.DisplayName }));
        var encodedClient = WebUtility.HtmlEncode(row.ClientId == DeviceClientRegistration.DesktopClientId ? "Cairn 桌面客户端" : "Cairn CLI");
        var encodedDevice = WebUtility.HtmlEncode(string.IsNullOrEmpty(row.DeviceName) ? "未命名设备" : row.DeviceName);
        var modeLabel = row.RedirectMode == ExternalAuthConstants.RedirectModeLoopback
            ? $"本机回环（端口 {row.LoopbackPort}）"
            : "手动一次性授权码（manual_code）";
        return Content($$"""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>选择登录方式 · Cairn</title>
            <style nonce="{{nonce}}">{{SharedStyles}}</style></head>
            <body><main>
            <h1>授权客户端登录</h1>
            <p class="meta"><strong>客户端：</strong>{{encodedClient}}<br><strong>设备名称：</strong>{{encodedDevice}}<br><strong>回调模式：</strong>{{WebUtility.HtmlEncode(modeLabel)}}</p>
            <div id="providers" class="actions"></div>
            <p id="error" class="error" role="alert" hidden></p>
            <script nonce="{{nonce}}">
            const state = {
                requestId: {{JsonSerializer.Serialize(row.Id)}},
                pageToken: {{JsonSerializer.Serialize(pageToken)}},
                requestVersion: {{row.Version}},
                csrf: {{JsonSerializer.Serialize(csrfToken)}}
            };
            const list = document.querySelector('#providers');
            const err = document.querySelector('#error');
            for (const p of {{providerItemsJson}}) {
                const btn = document.createElement('button');
                btn.type = 'button';
                btn.className = 'primary';
                btn.textContent = p.kind === 'google' ? '使用 Google 登录' : p.kind === 'github' ? '使用 GitHub 登录' : ('使用 ' + p.displayName + ' 登录');
                btn.addEventListener('click', async () => {
                    btn.disabled = true;
                    err.hidden = true;
                    try {
                        const r = await fetch('/v1/auth/oidc/device-authorize/select', {
                            method: 'POST',
                            headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': state.csrf },
                            body: JSON.stringify({
                                requestId: state.requestId,
                                pageToken: state.pageToken,
                                requestVersion: state.requestVersion,
                                providerSlug: p.slug
                            })
                        });
                        if (!r.ok) throw new Error();
                        const data = await r.json();
                        location.assign(data.authorizeUrl);
                    } catch {
                        err.textContent = '无法发起登录，请刷新或重新发起授权。';
                        err.hidden = false;
                        btn.disabled = false;
                    }
                });
                list.append(btn);
            }
            </script></main></body></html>
            """, "text/html; charset=utf-8");
    }

    [HttpPost("/v1/auth/oidc/device-authorize/select")]
    public async Task<IActionResult> SelectProvider(SelectProviderRequest request, CancellationToken ct)
    {
        SetNoStore();
        var origin = Urls.Origin;
        if (string.IsNullOrEmpty(origin) || !string.Equals(Origins.ForRequest(Request), origin, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden);

        var cookie = TxCookie.ReadDeviceAuthCookie(Request);
        if (cookie is null || cookie.RequestId != request.RequestId)
            return StatusCode(StatusCodes.Status403Forbidden);

        var resolved = await Resolver.ResolveAsync(ct);
        var provider = resolved.PublicProviders.FirstOrDefault(p => string.Equals(p.Slug, request.ProviderSlug, StringComparison.Ordinal));
        if (provider is null)
            return BadRequest(new { error = "provider_unavailable" });

        // Atomically consume pageToken and pin the selected provider before redirecting to the IdP.
        var now = Clock.GetUtcNow();
        await using (var tx = await Db.Database.BeginTransactionAsync(ct))
        {
            var row = await Db.DeviceLoginRequests.FromSqlInterpolated(
                $"""SELECT * FROM device_login_requests WHERE "Id" = {request.RequestId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            if (row is null || row.Status != ExternalAuthConstants.DeviceStatusPending || row.ExpiresAt <= now
                || row.Version != request.RequestVersion
                || string.IsNullOrEmpty(row.PageTokenHash)
                || !PairingCodes.IsSecret(request.PageToken)
                || !OidcTransactionCookie.MatchesSecret(row.PageTokenHash, PairingCodes.Hash(request.PageToken)))
                return StatusCode(StatusCodes.Status403Forbidden);

            row.PageTokenHash = null;
            row.ProviderSlug = provider.Slug;
            row.Version += 1;
            await Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        try
        {
            var authorizeUrl = await StartProviderFlowAsync(provider, request.RequestId, cookie.BrowserToken, origin, ct);
            return Ok(new { authorizeUrl });
        }
        catch (OidcProviderUnavailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "provider_unavailable" });
        }
    }

    [HttpGet("/v1/auth/oidc/device-authorize/confirm")]
    public async Task<IActionResult> Confirm(CancellationToken ct)
    {
        SetNoStore();
        var origin = Urls.Origin;
        if (string.IsNullOrEmpty(origin) || !string.Equals(Origins.ForRequest(Request), origin, StringComparison.Ordinal))
            return StaticError(403, "请在规范管理域名下打开此确认页面。");

        var cookie = TxCookie.ReadDeviceAuthCookie(Request);
        if (cookie is null)
            return StaticError(403, "授权会话无效或已过期，请从客户端重新发起登录。");

        var now = Clock.GetUtcNow();
        var pageToken = PairingCodes.NewSecret();
        DeviceLoginRequest row;
        await using (var tx = await Db.Database.BeginTransactionAsync(ct))
        {
            var locked = await Db.DeviceLoginRequests.FromSqlInterpolated(
                $"""SELECT * FROM device_login_requests WHERE "Id" = {cookie.RequestId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            if (locked is null || locked.Status != ExternalAuthConstants.DeviceStatusVerified || locked.ExpiresAt <= now
                || string.IsNullOrEmpty(locked.VerifiedBrowserTokenHash)
                || !OidcTransactionCookie.MatchesSecret(locked.VerifiedBrowserTokenHash, PairingCodes.Hash(cookie.BrowserToken)))
                return StaticError(403, "授权会话无效或已过期，请从客户端重新发起登录。");

            locked.PageTokenHash = PairingCodes.Hash(pageToken);
            locked.Version += 1;
            await Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            row = locked;
        }

        var nonce = NewNonce();
        var csrfToken = Csrf.Issue(HttpContext);
        Response.Headers.ContentSecurityPolicy = InteractiveCsp(nonce);
        var encodedClient = WebUtility.HtmlEncode(row.ClientId == DeviceClientRegistration.DesktopClientId ? "Cairn 桌面客户端" : "Cairn CLI");
        var encodedDevice = WebUtility.HtmlEncode(string.IsNullOrEmpty(row.DeviceName) ? "未命名设备" : row.DeviceName);
        var encodedIdentity = WebUtility.HtmlEncode(row.VerifiedIdentitySummary ?? "");
        var modeDesc = row.RedirectMode == ExternalAuthConstants.RedirectModeLoopback
            ? $"本机回环 http://127.0.0.1:{row.LoopbackPort}/callback"
            : "手动一次性授权码（manual_code）";
        return Content($$"""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>确认设备授权 · Cairn</title>
            <style nonce="{{nonce}}">{{SharedStyles}}</style></head>
            <body><main>
            <h1>确认授权此设备？</h1>
            <p class="warn">仅当你本人刚刚在以下设备发起登录时，才可点击「批准授权」。</p>
            <p class="meta"><strong>客户端：</strong>{{encodedClient}}<br><strong>设备名称：</strong>{{encodedDevice}}<br><strong>接收方式：</strong>{{WebUtility.HtmlEncode(modeDesc)}}<br><strong>已验证身份：</strong>{{encodedIdentity}}</p>
            <div id="controls" class="actions">
                <button id="approve" type="button" class="primary">批准授权</button>
                <button id="deny" type="button" class="secondary">拒绝</button>
            </div>
            <div id="result" hidden></div>
            <p id="error" class="error" role="alert" hidden></p>
            <script nonce="{{nonce}}">
            const state = {
                requestId: {{JsonSerializer.Serialize(row.Id)}},
                pageToken: {{JsonSerializer.Serialize(pageToken)}},
                requestVersion: {{row.Version}},
                csrf: {{JsonSerializer.Serialize(csrfToken)}}
            };
            const controls = document.querySelector('#controls');
            const result = document.querySelector('#result');
            const err = document.querySelector('#error');
            const approveBtn = document.querySelector('#approve');
            const denyBtn = document.querySelector('#deny');
            async function submit(action) {
                approveBtn.disabled = denyBtn.disabled = true;
                err.hidden = true;
                try {
                    const r = await fetch('/v1/auth/oidc/device-authorize/' + action, {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': state.csrf },
                        body: JSON.stringify({
                            requestId: state.requestId,
                            pageToken: state.pageToken,
                            requestVersion: state.requestVersion
                        })
                    });
                    if (!r.ok) throw new Error();
                    const data = await r.json();
                    if (data.mode === 'loopback' && data.redirectUrl) {
                        location.replace(data.redirectUrl);
                        return;
                    }
                    controls.hidden = true;
                    result.hidden = false;
                    if (data.denied) {
                        const p = document.createElement('p');
                        p.textContent = '已拒绝本次设备授权请求。你可以关闭此页面。';
                        result.replaceChildren(p);
                        return;
                    }
                    const warn = document.createElement('p');
                    warn.className = 'warn';
                    warn.textContent = '仅在你本人发起的终端中粘贴此码，切勿转发给他人。';
                    const codeBox = document.createElement('input');
                    codeBox.type = 'text';
                    codeBox.readOnly = true;
                    codeBox.value = data.code;
                    const copyBtn = document.createElement('button');
                    copyBtn.type = 'button';
                    copyBtn.className = 'secondary';
                    copyBtn.textContent = '复制授权码';
                    copyBtn.addEventListener('click', () => navigator.clipboard?.writeText(data.code));
                    result.replaceChildren(warn, codeBox, copyBtn);
                } catch {
                    err.textContent = '操作失败或授权已过期，请从客户端重新发起。';
                    err.hidden = false;
                    approveBtn.disabled = denyBtn.disabled = false;
                }
            }
            approveBtn.addEventListener('click', () => submit('approve'));
            denyBtn.addEventListener('click', () => submit('deny'));
            </script></main></body></html>
            """, "text/html; charset=utf-8");
    }

    [HttpPost("/v1/auth/oidc/device-authorize/approve")]
    public async Task<IActionResult> Approve(DecisionRequest request, CancellationToken ct)
    {
        SetNoStore();
        var origin = Urls.Origin;
        if (string.IsNullOrEmpty(origin) || !string.Equals(Origins.ForRequest(Request), origin, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden);

        var cookie = TxCookie.ReadDeviceAuthCookie(Request);
        if (cookie is null || cookie.RequestId != request.RequestId)
            return StatusCode(StatusCodes.Status403Forbidden);

        var now = Clock.GetUtcNow();
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var owner = await Db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);
        var row = await Db.DeviceLoginRequests.FromSqlInterpolated(
            $"""SELECT * FROM device_login_requests WHERE "Id" = {request.RequestId} FOR UPDATE""").SingleOrDefaultAsync(ct);

        if (row is null || row.Status != ExternalAuthConstants.DeviceStatusVerified || row.ExpiresAt <= now
            || row.Version != request.RequestVersion
            || string.IsNullOrEmpty(row.VerifiedBrowserTokenHash)
            || !OidcTransactionCookie.MatchesSecret(row.VerifiedBrowserTokenHash, PairingCodes.Hash(cookie.BrowserToken))
            || string.IsNullOrEmpty(row.PageTokenHash)
            || !PairingCodes.IsSecret(request.PageToken)
            || !OidcTransactionCookie.MatchesSecret(row.PageTokenHash, PairingCodes.Hash(request.PageToken)))
            return StatusCode(StatusCodes.Status403Forbidden);

        // Re-verify binding and provider state inside the approve transaction.
        if (!await Resolver.IsDeviceLoginEligibleAsync(owner, row, ct))
            return StatusCode(StatusCodes.Status403Forbidden);

        var exchangeCode = PairingCodes.NewSecret();
        var codeExpiresAt = row.ExpiresAt < now + ExchangeCodeLifetime ? row.ExpiresAt : now + ExchangeCodeLifetime;
        row.Status = ExternalAuthConstants.DeviceStatusApproved;
        row.ApprovedAuthVersion = owner.AuthVersion;
        row.ExchangeCodeHash = PairingCodes.Hash(exchangeCode);
        row.CodeExpiresAt = codeExpiresAt;
        row.PageTokenHash = null;
        row.Version += 1;
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        TxCookie.DeleteDeviceAuthCookie(HttpContext);

        if (row.RedirectMode == ExternalAuthConstants.RedirectModeLoopback)
        {
            var redirectUrl = $"http://127.0.0.1:{row.LoopbackPort}/callback?code={Uri.EscapeDataString(exchangeCode)}&state={Uri.EscapeDataString(row.ClientState)}";
            return Ok(new { mode = ExternalAuthConstants.RedirectModeLoopback, redirectUrl });
        }
        return Ok(new { mode = ExternalAuthConstants.RedirectModeManualCode, code = exchangeCode, expiresAt = codeExpiresAt });
    }

    [HttpPost("/v1/auth/oidc/device-authorize/deny")]
    public async Task<IActionResult> Deny(DecisionRequest request, CancellationToken ct)
    {
        SetNoStore();
        var origin = Urls.Origin;
        if (string.IsNullOrEmpty(origin) || !string.Equals(Origins.ForRequest(Request), origin, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden);

        var cookie = TxCookie.ReadDeviceAuthCookie(Request);
        if (cookie is null || cookie.RequestId != request.RequestId)
            return StatusCode(StatusCodes.Status403Forbidden);

        var now = Clock.GetUtcNow();
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var row = await Db.DeviceLoginRequests.FromSqlInterpolated(
            $"""SELECT * FROM device_login_requests WHERE "Id" = {request.RequestId} FOR UPDATE""").SingleOrDefaultAsync(ct);

        if (row is null
            || row.Status is not (ExternalAuthConstants.DeviceStatusPending or ExternalAuthConstants.DeviceStatusVerified)
            || row.ExpiresAt <= now
            || row.Version != request.RequestVersion
            || string.IsNullOrEmpty(row.PageTokenHash)
            || !PairingCodes.IsSecret(request.PageToken)
            || !OidcTransactionCookie.MatchesSecret(row.PageTokenHash, PairingCodes.Hash(request.PageToken)))
            return StatusCode(StatusCodes.Status403Forbidden);

        if (row.Status == ExternalAuthConstants.DeviceStatusVerified
            && (string.IsNullOrEmpty(row.VerifiedBrowserTokenHash)
                || !OidcTransactionCookie.MatchesSecret(row.VerifiedBrowserTokenHash, PairingCodes.Hash(cookie.BrowserToken))))
            return StatusCode(StatusCodes.Status403Forbidden);

        row.Status = ExternalAuthConstants.DeviceStatusDenied;
        row.DeniedAt = now;
        row.ExchangeCodeHash = null;
        row.CodeExpiresAt = null;
        row.PageTokenHash = null;
        row.Version += 1;
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        TxCookie.DeleteDeviceAuthCookie(HttpContext);

        if (row.RedirectMode == ExternalAuthConstants.RedirectModeLoopback)
        {
            var redirectUrl = $"http://127.0.0.1:{row.LoopbackPort}/callback?error=access_denied&state={Uri.EscapeDataString(row.ClientState)}";
            return Ok(new { mode = ExternalAuthConstants.RedirectModeLoopback, redirectUrl });
        }
        return Ok(new { mode = ExternalAuthConstants.RedirectModeManualCode, denied = true });
    }

    private async Task<string> StartProviderFlowAsync(
        ResolvedExternalProvider provider,
        Guid requestId,
        string browserToken,
        string origin,
        CancellationToken ct)
    {
        var callbackPath = provider.HostManaged
            ? OidcRequest.CallbackPath
            : OidcRequest.ProviderCallbackPath(provider.Slug);
        var redirectUri = origin + callbackPath;
        var tx = TxCookie.Create(
            provider,
            redirectUri,
            "/",
            OidcTransaction.PurposeDeviceLogin,
            legacyCookie: false,
            deviceRequestIdHash: OidcTransactionCookie.DeviceBindingHash(requestId, browserToken));
        var adapter = provider.Kind == ExternalAuthConstants.KindGitHub
            ? (IExternalAuthAdapter)GitHubAdapter
            : OidcAdapter;
        var authorizeUrl = await adapter.BuildAuthorizeUrlAsync(
            provider, redirectUri, tx.State, tx.Nonce, tx.CodeVerifier, ct);
        TxCookie.Write(HttpContext, provider, tx);
        return authorizeUrl;
    }

    internal async Task TryCleanupExpiredTicketsAsync(CancellationToken ct)
    {
        var lease = WriteFreezeMiddleware.HasWriteLease(HttpContext) ? null : Freeze.TryEnter();
        if (!WriteFreezeMiddleware.HasWriteLease(HttpContext) && lease is null)
            return;
        using (lease)
        {
            var now = Clock.GetUtcNow();
            await Db.DeviceLoginRequests
                .Where(r => r.ExpiresAt <= now && r.Status != ExternalAuthConstants.DeviceStatusConsumed)
                .ExecuteDeleteAsync(ct);
            await Db.PendingExternalBinds
                .Where(b => b.ExpiresAt <= now)
                .ExecuteDeleteAsync(ct);
        }
    }

    private IActionResult StaticError(int statusCode, string message)
    {
        Response.Headers.ContentSecurityPolicy = StaticErrorCsp;
        return new ContentResult
        {
            StatusCode = statusCode,
            ContentType = "text/html; charset=utf-8",
            Content = $"""
                <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
                <title>设备授权 · Cairn</title><main><h1>{WebUtility.HtmlEncode(message)}</h1></main></html>
                """
        };
    }

    private void SetNoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.XContentTypeOptions = "nosniff";
    }

    private static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    private static string InteractiveCsp(string nonce) =>
        $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";

    private const string SharedStyles = """
        :root{--accent:#0b6b5f;--accent-hover:#07554b;--ink:#16181d;--ink-2:#353b44;--surface:#fff;--canvas:#f7f8f8;--line:#e7e9ec;--warn:#5a420d;--warn-bg:#fff9e8;--err:#8c2424;--err-bg:#fbeceb}
        *{box-sizing:border-box}
        body{margin:0;min-height:100dvh;display:flex;align-items:center;justify-content:center;padding:24px 16px;background:var(--canvas);color:var(--ink-2);font:15px/1.6 -apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Noto Sans SC",sans-serif}
        main{width:100%;max-width:440px;background:var(--surface);border:1px solid var(--line);border-radius:10px;padding:24px;display:grid;gap:14px}
        h1{margin:0;color:var(--ink);font-size:21px}
        p{margin:0}
        .meta{padding:12px;border:1px solid var(--line);border-radius:8px;font-size:14px;overflow-wrap:anywhere}
        .warn{padding:10px 12px;border-radius:6px;background:var(--warn-bg);color:var(--warn);font-size:13px}
        .error{padding:10px 12px;border-radius:6px;background:var(--err-bg);color:var(--err);font-size:13px}
        .actions{display:grid;gap:10px}
        button{min-height:44px;border-radius:6px;font:inherit;font-weight:600;cursor:pointer;padding:8px 14px}
        button.primary{border:0;background:var(--accent);color:#fff}
        button.primary:hover:not(:disabled){background:var(--accent-hover)}
        button.secondary{border:1px solid var(--line);background:var(--surface);color:var(--ink-2)}
        input{width:100%;min-height:44px;padding:8px 10px;border:1px solid #758781;border-radius:6px;font:14px monospace}
        [hidden]{display:none !important}
        """;
}
