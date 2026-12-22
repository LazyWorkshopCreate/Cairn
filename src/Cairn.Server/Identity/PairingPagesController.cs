using System.Security.Cryptography;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Identity;

public sealed class PairingPagesController(CanonicalOriginResolver origins, CanonicalUrlBuilder urls, BrowserCsrf csrf) : ControllerBase
{
    private const string BrandLockup = """
        <div class="brand"><svg xmlns="http://www.w3.org/2000/svg" width="82" height="24" role="img" aria-label="Cairn" viewBox="0 0 328 96"><path fill="#D8760A" d="M32 19 47 6Q50 3.4 54 4L70 6.5Q73 7 75 9L83 17Q87.5 22 81 24L61 29Q58.5 29.6 55 29L34 26Q26 25 32 19Z"/><path fill="#0B6B5F" d="M7 52 9 46Q10 43 12 41.5L23 33Q25.5 31 29 31.5L54 35Q61 36 58 42L54.5 48Q53 50.5 50 51.25L14 60.25Q4 62.75 7 52Z"/><path fill="#0B6B5F" d="M4 77 11 69Q13 66.5 16 65.75L49 57.5Q54 56.25 58 57.5L79 64.5Q82 65.5 84 68.5L92 80Q98 89 86 89.6L45 92Q41 92.2 38 92L10 90Q-6 89 4 77Z"/><g fill="#102E2A" fill-rule="evenodd"><path transform="translate(2 0)" d="M165 34 155 38C152 30.5 147 26.5 138 26.5 126 26.5 119 35.5 119 48S126 69.5 138 69.5C146.5 69.5 152.5 65.5 155.5 57.5L165.5 61C161.5 73.5 151.5 80 138 80 119.5 80 107.5 66 107.5 48S120 16 138 16C151 16 161 22.5 165 34Z"/><path transform="translate(6 0)" d="M170 47C172 37.5 180.5 32.5 191.5 32.5 204.5 32.5 212 39 212 51V79H201.5V73.5C198 78 193 80 186.5 80 176.5 80 169.5 74.5 169.5 66 169.5 56 177.5 52.5 188 51.5L201 50V49.5C201 44 197.5 41.5 191.5 41.5 186 41.5 182.5 44 181 49ZM201 58 190 59.5Q180.5 60.5 180.5 65.5C180.5 69.5 183.5 71.5 188.5 71.5 196 71.5 201 67 201 60.5Z"/><path transform="translate(6 0)" d="M221 21.5 224.5 17Q225.8 15.5 228 15.5L230.5 16Q232.3 16.4 232.9 18L234 21.5Q235 25 231.5 25.8L224.5 27Q217 28 221 21.5Z M221.5 33.5H232.5V79H221.5Z"/><path transform="translate(6 0)" d="M242.5 33.5H253V41C256 35 261 32.5 267.5 32.5H270V43.5H266.5C258.5 43.5 253.5 48 253.5 57V79H242.5Z"/><path transform="translate(8 0)" d="M276 33.5H286.5V39.5C289.5 35 294.5 32.5 301 32.5 312 32.5 318 39.5 318 51V79H307V53C307 45.5 304 42.5 298 42.5 291.5 42.5 287 47 287 54.5V79H276Z"/></g></svg></div>
        """;

    private const string PageStyles = """
        :root{--accent:#0b6b5f;--accent-hover:#07554b;--ink:#16181d;--ink-2:#353b44;--muted:#6b7280;--surface:#ffffff;--canvas:#f7f8f8;--line:#e7e9ec;--control-edge:#758781;--error-ink:#8c2424;--error-surface:#fbeceb}
        *{box-sizing:border-box}
        body{margin:0;min-height:100dvh;display:flex;align-items:center;justify-content:center;padding:max(24px,env(safe-area-inset-top)) max(16px,env(safe-area-inset-right)) max(24px,env(safe-area-inset-bottom)) max(16px,env(safe-area-inset-left));background:var(--canvas);color:var(--ink-2);font:16px/1.65 -apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Noto Sans SC","Microsoft YaHei",sans-serif;overflow-wrap:anywhere}
        main{width:100%;max-width:432px;background:var(--surface);border:1px solid var(--line);border-radius:10px;padding:28px 24px}
        .brand{margin-bottom:24px}
        .brand svg{display:block}
        h1{margin:0 0 12px;color:var(--ink);font-size:24px;line-height:1.3;letter-spacing:-.02em}
        p{margin:0 0 16px;font-size:15px;color:var(--ink-2)}
        form{display:grid;gap:10px;margin:16px 0 0}
        label{font-size:14px;font-weight:600;color:var(--ink-2)}
        input{width:100%;min-height:44px;padding:8px 12px;border:1px solid var(--control-edge);border-radius:6px;background:var(--surface);color:var(--ink);font:inherit;font-size:16px}
        button,.action-link{display:inline-flex;align-items:center;justify-content:center;width:100%;min-height:48px;padding:10px 16px;border:0;border-radius:6px;background:var(--accent);color:#fff;font:inherit;font-size:16px;font-weight:600;text-decoration:none;cursor:pointer;transition:background-color 160ms ease}
        button:hover:not(:disabled),.action-link:hover{background:var(--accent-hover)}
        button:disabled{background:#d8e1df;color:var(--ink-2);cursor:not-allowed}
        button.secondary{margin-top:10px;border:1px solid var(--control-edge);background:var(--surface);color:var(--ink-2)}
        button.secondary:hover:not(:disabled){background:var(--canvas)}
        :focus-visible{outline:2px solid var(--accent);outline-offset:2px}
        #status{margin:14px 0 0;font-size:14px;color:var(--muted)}
        #status:empty{display:none}
        #oidc-error{margin:12px 0;padding:10px 12px;border-radius:6px;background:var(--error-surface);color:var(--error-ink);font-size:14px}
        [hidden]{display:none !important}
        @media (prefers-reduced-motion:reduce){button,.action-link{transition:none}}
        """;

    [AcceptVerbs("GET", "HEAD", Route = "/pair-web"), PublicSurface]
    public IActionResult PairWeb()
    {
        SetPrivateHeaders();
        if (origins.ForRequest(Request) is null) return NotFound();
        if (HttpMethods.IsHead(Request.Method)) return Content("", "text/html; charset=utf-8");

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var token = csrf.Issue(HttpContext);
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        return Content($$"""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <link rel="icon" type="image/svg+xml" href="/favicon.svg">
            <title>配对此浏览器 · Cairn</title><style nonce="{{nonce}}">{{PageStyles}}</style></head>
            <body><main>{{BrandLockup}}<h1>配对此浏览器</h1>
            <p>确认要将此浏览器连接到当前 Cairn 服务端。</p>
            <button id="confirm" type="button" disabled>确认配对</button><p id="status" role="status"></p></main>
            <script nonce="{{nonce}}">
            const code = new URLSearchParams(location.hash.slice(1)).get('k');
            history.replaceState(null, '', '/pair-web');
            const confirmButton = document.querySelector('#confirm');
            const status = document.querySelector('#status');
            if (code) confirmButton.disabled = false;
            else status.textContent = '请打开包含一次性密钥的配对链接。';
            confirmButton.addEventListener('click', async () => {
                confirmButton.disabled = true;
                try {
                    const response = await fetch('/v1/auth/pairing-codes/redeem-web', {
                        method: 'POST',
                        headers: {'Content-Type': 'application/json', 'X-CSRF-TOKEN': '{{token}}'},
                        body: JSON.stringify({code})
                    });
                    if (response.ok) return location.replace('/');
                    status.textContent = '配对失败，请检查密钥或获取新的配对链接。';
                } catch {
                    status.textContent = '无法连接 Cairn 服务端。';
                }
                confirmButton.disabled = false;
            });
            </script></body></html>
            """, "text/html; charset=utf-8");
    }

    [AcceptVerbs("GET", "HEAD", Route = "/"), PublicSurface]
    public IActionResult Home()
    {
        SetPrivateHeaders();
        var frontend = HttpContext.RequestServices.GetService<FrontendAssets>();
        if (frontend?.WorkbenchIndex is { } index) return PhysicalFile(index, "text/html; charset=utf-8");
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        return Content($$"""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <link rel="icon" type="image/svg+xml" href="/favicon.svg">
            <title>Cairn</title><style nonce="{{nonce}}">{{PageStyles}}</style></head>
            <body><main>{{BrandLockup}}<h1>Cairn</h1><p id="status" role="status"></p>
            <p id="oidc-error" role="alert" hidden></p>
            <div id="provider-list"></div>
            <p><a id="oidc-login" class="action-link" hidden>使用 OIDC 登录</a></p>
            <form id="pair" hidden><label for="link">浏览器配对链接</label>
            <input id="link" type="url" autocomplete="off" required><button type="submit">继续配对</button></form>
            <button id="recovery" class="secondary" type="button" hidden>使用本机恢复登录</button></main>
            <script nonce="{{nonce}}">
            const pair = document.querySelector('#pair');
            const status = document.querySelector('#status');
            const login = document.querySelector('#oidc-login');
            const providerList = document.querySelector('#provider-list');
            const alert = document.querySelector('#oidc-error');
            const recovery = document.querySelector('#recovery');
            const providerPattern = /^\/v1\/auth\/oidc\/providers\/[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\/login$/;
            pair.addEventListener('submit', event => {
                event.preventDefault();
                const url = new URL(document.querySelector('#link').value);
                if (url.origin === location.origin && url.pathname === '/pair-web') location.assign('/pair-web' + url.hash);
                else status.textContent = '请输入当前 Cairn 服务端的浏览器配对链接。';
            });
            function connected() {
                status.textContent = '此浏览器已连接。';
                pair.hidden = login.hidden = alert.hidden = recovery.hidden = true;
                providerList.replaceChildren();
            }
            async function bootstrap() {
                if (!(await fetch('/v1/auth/bootstrap')).ok) return false;
                connected();
                return true;
            }
            recovery.addEventListener('click', async () => {
                recovery.disabled = true;
                try {
                    if (!await bootstrap()) status.textContent = '无法使用本机恢复登录。';
                } catch {
                    status.textContent = '无法连接 Cairn 服务端。';
                } finally {
                    recovery.disabled = false;
                }
            });
            function safeLoginUrl(url, canonicalOrigin) {
                const legacy = '/v1/auth/oidc/login';
                if (url === legacy || providerPattern.test(url)) return url;
                if (!canonicalOrigin || typeof url !== 'string' || !url.startsWith(canonicalOrigin)) return null;
                try {
                    const origin = new URL(canonicalOrigin);
                    if (!['http:', 'https:'].includes(origin.protocol) || origin.origin !== canonicalOrigin) return null;
                } catch { return null; }
                const path = url.slice(canonicalOrigin.length);
                return path === legacy || providerPattern.test(path) ? url : null;
            }
            function withReturnTo(baseUrl, destination) {
                const returnTo = destination.pathname + destination.search + destination.hash;
                if (returnTo === '/' || returnTo === '/login' || returnTo === '/welcome' || returnTo.startsWith('//') || returnTo.includes('\\'))
                    return baseUrl;
                return baseUrl + '?' + new URLSearchParams({returnTo});
            }
            function providerLabel(item) {
                if (item.kind === 'google') return '使用 Google 登录';
                if (item.kind === 'github') return '使用 GitHub 登录';
                return !item.displayName || item.displayName === 'OIDC' ? '使用 OIDC 登录' : '使用 ' + item.displayName + ' 登录';
            }
            function showOidc(config) {
                const destination = new URL(location.href);
                const errors = {
                    access_denied: 'OIDC 登录被拒绝。此身份无法登录 Cairn。',
                    provider_error: 'OIDC 登录已取消或被身份提供方拒绝。',
                    provider_unavailable: '暂时无法连接身份提供方，请稍后重试。',
                    invalid_callback: '登录回调无效或已过期，请重新登录。',
                    provider_disabled: '该登录方式当前不可用或密钥需要重新录入。',
                    binding_required: '此账号尚未绑定或未命中预授权规则。',
                    already_bound: '该提供商已绑定外部身份，请先解绑后再试。',
                    bind_session_mismatch: '绑定请求与当前浏览器会话不匹配，请重试。',
                    canonical_origin_required: '请在规范管理域名下执行此操作。'
                };
                const error = destination.searchParams.get('oidc_error') ?? destination.searchParams.get('oidcError');
                if (Object.hasOwn(errors, error)) {
                    alert.textContent = errors[error];
                    alert.hidden = false;
                }
                destination.searchParams.delete('oidc_error');
                destination.searchParams.delete('oidcError');
                recovery.hidden = !config.loopbackBootstrap;
                providerList.replaceChildren();
                const items = Array.isArray(config.providers) ? config.providers : [];
                let shown = 0;
                for (const item of items) {
                    const safeUrl = safeLoginUrl(item?.loginUrl, config.canonicalOrigin);
                    if (!safeUrl) continue;
                    const p = document.createElement('p');
                    const a = document.createElement('a');
                    a.className = 'action-link';
                    a.href = withReturnTo(safeUrl, destination);
                    a.textContent = providerLabel(item);
                    p.append(a);
                    providerList.append(p);
                    shown++;
                }
                if (shown > 0) { login.hidden = true; return; }
                const url = safeLoginUrl(config.oidcLoginUrl, config.canonicalOrigin);
                if (!url) return;
                login.href = withReturnTo(url, destination);
                login.hidden = false;
            }
            (async () => {
                try {
                    const response = await fetch('/v1/auth/config');
                    if (!response.ok) throw new Error();
                    const config = await response.json();
                    if (config.paired) return connected();
                    const autoAllowed = typeof config.autoLoopbackBootstrap === 'boolean'
                        ? config.autoLoopbackBootstrap
                        : (!(config.externalAuthEnabled || config.oidcEnabled) && config.loopbackBootstrap);
                    if (autoAllowed && await bootstrap()) return;
                    status.textContent = '请使用服务端生成的一次性链接配对此浏览器。';
                    pair.hidden = false;
                    if (config.externalAuthEnabled || config.oidcEnabled) showOidc(config);
                } catch {
                    status.textContent = '无法连接 Cairn 服务端。';
                }
            })();
            </script></body></html>
            """, "text/html; charset=utf-8");
    }

    [HttpGet("/agent-setup.md"), PublicSurface]
    public IActionResult AgentSetup()
    {
        SetPrivateHeaders();
        var origin = urls.Origin;
        if (origin.Length == 0)
            return StatusCode(400, "Configure CAIRN_PUBLIC_BASE_URL or use a verified local origin.");
        return Content($"""
            # 安装 Cairn CLI 与 Skill

            从当前 Cairn 服务端下载适合客户端平台的 ZIP：
            - [Windows x64]({origin}/downloads/skill-windows-x64)
            - [macOS ARM64]({origin}/downloads/skill-macos-arm64)
            - [macOS x64]({origin}/downloads/skill-macos-x64)
            - [Linux x64]({origin}/downloads/skill-linux-x64)

            解压后将 cairn 放入 PATH，并按客户端的 Skill 安装方式导入 SKILL.md。
            由服务器所有者生成一次性 CLI 配对密钥，然后通过标准输入传递：
            `cairn auth pair --server {origin} --code-stdin`

            若通过私有局域网的明文 HTTP 配对，请先取得所有者明确同意，再添加 `--allow-private-http`。
            """, "text/plain; charset=utf-8");
    }

    private void SetPrivateHeaders()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.XContentTypeOptions = "nosniff";
    }
}
