using System.Security.Cryptography;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Identity;

public sealed class PairingPagesController(CanonicalOriginResolver origins, CanonicalUrlBuilder urls, BrowserCsrf csrf) : ControllerBase
{
    [AcceptVerbs("GET", "HEAD", Route = "/pair-web"), PublicSurface]
    public IActionResult PairWeb()
    {
        SetPrivateHeaders();
        if (origins.ForRequest(Request) is null) return NotFound();
        if (HttpMethods.IsHead(Request.Method)) return Content("", "text/html; charset=utf-8");

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var token = csrf.Issue(HttpContext);
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'nonce-{nonce}'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        return Content($$"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>配对此浏览器 · Cairn</title><main><h1>配对此浏览器</h1>
            <p>确认要将此浏览器连接到当前 Cairn 服务端。</p>
            <button id="confirm" disabled>确认配对</button><p id="status" role="status"></p></main>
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
            </script></html>
            """, "text/html; charset=utf-8");
    }

    [AcceptVerbs("GET", "HEAD", Route = "/"), PublicSurface]
    public IActionResult Home()
    {
        SetPrivateHeaders();
        var frontend = HttpContext.RequestServices.GetService<FrontendAssets>();
        if (frontend?.WorkbenchIndex is { } index) return PhysicalFile(index, "text/html; charset=utf-8");
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'nonce-{nonce}'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        return Content($$"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Cairn</title><main><h1>Cairn</h1><p id="status" role="status"></p>
            <p id="oidc-error" role="alert" hidden></p>
            <p><a id="oidc-login" hidden>使用 OIDC 登录</a></p>
            <form id="pair" hidden><label for="link">浏览器配对链接</label>
            <input id="link" type="url" autocomplete="off" required><button>继续配对</button></form>
            <button id="recovery" hidden>使用本机恢复登录</button></main>
            <script nonce="{{nonce}}">
            const pair = document.querySelector('#pair');
            const status = document.querySelector('#status');
            const login = document.querySelector('#oidc-login');
            const alert = document.querySelector('#oidc-error');
            const recovery = document.querySelector('#recovery');
            pair.addEventListener('submit', event => {
                event.preventDefault();
                const url = new URL(document.querySelector('#link').value);
                if (url.origin === location.origin && url.pathname === '/pair-web') location.assign('/pair-web' + url.hash);
                else status.textContent = '请输入当前 Cairn 服务端的浏览器配对链接。';
            });
            function connected() {
                status.textContent = '此浏览器已连接。';
                pair.hidden = login.hidden = alert.hidden = recovery.hidden = true;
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
            function showOidc(config) {
                const destination = new URL(location.href);
                const errors = {
                    access_denied: 'OIDC 登录被拒绝。此身份无法登录 Cairn。',
                    provider_error: 'OIDC 登录已取消或被身份提供方拒绝。',
                    provider_unavailable: '暂时无法连接 OIDC 身份提供方，请稍后重试。',
                    invalid_callback: 'OIDC 登录未完成，请重新登录。'
                };
                const error = destination.searchParams.get('oidc_error') ?? destination.searchParams.get('oidcError');
                if (Object.hasOwn(errors, error)) {
                    alert.textContent = errors[error];
                    alert.hidden = false;
                }
                recovery.hidden = !config.loopbackBootstrap;
                const path = '/v1/auth/oidc/login';
                const url = config.oidcLoginUrl;
                if (url !== path) {
                    if (url !== config.canonicalOrigin + path) return;
                    try {
                        const origin = new URL(config.canonicalOrigin);
                        if (!['http:', 'https:'].includes(origin.protocol) || origin.origin !== config.canonicalOrigin) return;
                    } catch { return; }
                }
                destination.searchParams.delete('oidc_error');
                destination.searchParams.delete('oidcError');
                const returnTo = destination.pathname + destination.search + destination.hash;
                login.href = returnTo !== '/' && !returnTo.startsWith('//') && !returnTo.includes('\\')
                    ? url + '?' + new URLSearchParams({returnTo}) : url;
                login.hidden = false;
            }
            (async () => {
                try {
                    const response = await fetch('/v1/auth/config');
                    if (!response.ok) throw new Error();
                    const config = await response.json();
                    if (config.paired) return connected();
                    if (!config.oidcEnabled && config.loopbackBootstrap && await bootstrap()) return;
                    status.textContent = '请使用服务端生成的一次性链接配对此浏览器。';
                    pair.hidden = false;
                    if (config.oidcEnabled) showOidc(config);
                } catch {
                    status.textContent = '无法连接 Cairn 服务端。';
                }
            })();
            </script></html>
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
