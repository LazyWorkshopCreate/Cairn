using System.Net;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Sites;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

[ApiController, Cairn.Server.Hosting.PublicSurface]

[Route("share/{slug}")]

public sealed class PublicFileShareController(CairnDbContext db, FileTreeService tree,
    IImmutableBlobStore blobs, IDataProtectionProvider protection, TimeProvider clock,
    IWebHostEnvironment env) : ControllerBase
{
    private ITimeLimitedDataProtector SessionProtector =>
        protection.CreateProtector("file-share-session-v1").ToTimeLimitedDataProtector();
    private ITimeLimitedDataProtector ImageProtector =>
        protection.CreateProtector("file-share-image-v1").ToTimeLimitedDataProtector();

    [HttpGet]
    public Task<IActionResult> Open(string slug, CancellationToken cancellationToken) =>
        Show(slug, null, cancellationToken);

    [HttpGet("nodes/{nodeId:guid}")]
    public Task<IActionResult> OpenNode(string slug, Guid nodeId, CancellationToken cancellationToken) =>
        Show(slug, nodeId, cancellationToken);

    [HttpPost]
    [EnableRateLimiting("auth"), Cairn.Server.Identity.BrowserCsrfExempt, RequestSizeLimit(4096)]
    public async Task<IActionResult> Unlock(string slug, [FromForm] string? code,
        CancellationToken cancellationToken)
    {
        var link = await ActiveLink(slug, cancellationToken);
        if (link is null) return NotFound();
        SetPrivateHeaders();
        if (link.CodeHash is null) return SeeRoot(slug);
        if (!SitePublicLinkAccess.VerifyCode(code, link.CodeHash))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return CodeForm(slug, true);
        }
        var expires = clock.GetUtcNow().AddHours(8);
        if (link.ExpiresAt is { } limit && limit < expires) expires = limit;
        Response.Cookies.Append("cairn_share", SessionProtector.Protect(CookiePayload(link), expires),
            new CookieOptions { HttpOnly = true, Secure = Cairn.Server.Identity.BrowserCookiePolicy.Secure(Request), SameSite = SameSiteMode.Lax,
                Path = $"/share/{slug}", Expires = expires });
        return SeeRoot(slug);
    }

    [HttpGet("images/{imageId:guid}")]
    [HttpGet("assets/{imageId:guid}")]
    public async Task<IActionResult> Image(string slug, Guid imageId, [FromQuery] string? token,
        CancellationToken cancellationToken)
    {
        var link = await ActiveLink(slug, cancellationToken);
        if (link is null || !HasPasswordAccess(link) || token is null || token.Length > 2048)
            return NotFound();
        string[] parts;
        try { parts = ImageProtector.Unprotect(token).Split(':'); }
        catch (CryptographicException) { return NotFound(); }
        if (parts.Length != 5 || parts[0] != link.Id.ToString("N") || parts[3] != imageId.ToString("N")
            || !Guid.TryParseExact(parts[1], "N", out var pageId)
            || !Guid.TryParseExact(parts[2], "N", out var revisionId)
            || !Guid.TryParseExact(parts[4], "N", out var assetRevisionId)) return NotFound();
        var (page, _) = await InScope(link, pageId, cancellationToken);
        if (page?.CurrentRevisionId != revisionId) return NotFound();
        var image = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == imageId
            && item.WorkspaceId == link.WorkspaceId
            && (item.Kind == FileNodeKind.Image || item.Kind == FileNodeKind.Asset)
            && item.DeletedAt == null && item.CurrentRevisionId != null, cancellationToken);
        if (image is null) return NotFound();
        if (!await ShareAssetScope.IsAssetInScopeAsync(db, link, page, image, cancellationToken))
            return NotFound();
        // 令牌绑定资产版本：引用页不变而资产被替换时，旧令牌不得读取新版本字节（R4）。
        if (image.CurrentRevisionId != assetRevisionId) return NotFound();
        AuditRequestData.RecordResource(HttpContext, "document", image.Id, link.WorkspaceId);
        var revision = await db.FileRevisions.AsNoTracking().SingleAsync(item => item.Id == image.CurrentRevisionId,
            cancellationToken);
        SetPrivateHeaders();
        var tag = $"\"r{assetRevisionId:N}\"";
        Response.Headers.ETag = tag;
        if (Request.Headers.ContainsKey("Range") && !string.IsNullOrEmpty(Request.Headers.IfMatch)
            && Request.Headers.IfMatch.ToString() != tag)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = assetRevisionId });
        if (FileContentValidator.IsAttachmentName(image.Name))
        {
            Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; " +
                "base-uri 'none'; form-action 'none'; object-src 'none'; connect-src 'none'";
            Response.Headers.AcceptRanges = "bytes";
            Stream attachmentStream;
            try { attachmentStream = blobs.OpenRead(revision.BlobKey); }
            catch (FileNotFoundException) { return StatusCode(503); }
            return File(attachmentStream, "application/octet-stream", fileDownloadName: image.Name,
                enableRangeProcessing: true);
        }
        if (image.Kind == FileNodeKind.Asset)
        {
            // 原 PDF 在公开分享链接也必须强制下载：否则直接导航该 URL 会进入
            // 浏览器原生 PDF viewer，绕开 ADR-0001 的独立源受控查看路径（codex review R12）。
            var viewerDocument = Path.GetExtension(image.Name).ToLowerInvariant() == ".pdf";
            if (viewerDocument)
                Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; " +
                    "base-uri 'none'; form-action 'none'; object-src 'none'; connect-src 'none'";
            Response.Headers.AcceptRanges = "bytes";
            Stream assetStream;
            try { assetStream = blobs.OpenRead(revision.BlobKey); }
            catch (FileNotFoundException) { return StatusCode(503); }
            return viewerDocument
                ? File(assetStream, revision.ContentType, fileDownloadName: image.Name, enableRangeProcessing: true)
                : File(assetStream, revision.ContentType, enableRangeProcessing: true);
        }
        Stream imageStream;
        try { imageStream = blobs.OpenRead(revision.BlobKey); }
        catch (FileNotFoundException) { return StatusCode(503); }
        return File(imageStream, revision.ContentType, enableRangeProcessing: true);
    }

    private async Task<IActionResult> Show(string slug, Guid? nodeId, CancellationToken cancellationToken)
    {
        var link = await ActiveLink(slug, cancellationToken);
        if (link is null) return NotFound();
        SetDocumentShareHeaders();
        if (!HasPasswordAccess(link)) return nodeId is null ? CodeForm(slug, false) : SeeRoot(slug);
        var (node, path) = await InScope(link, nodeId ?? link.FileNodeId, cancellationToken);
        if (node is null) return NotFound();
        AuditRequestData.RecordResource(HttpContext, node.Kind == FileNodeKind.Folder ? "folder" : "document",
            node.Id, link.WorkspaceId);
        var rootTitle = await db.Workspaces.Where(workspace => workspace.Id == link.WorkspaceId)
            .Select(workspace => workspace.Name).SingleAsync(cancellationToken);
        var title = node.Name.Length == 0 ? rootTitle : node.Name;
        var navigation = await Navigation(link, node, slug, rootTitle, cancellationToken);
        if (node.Kind == FileNodeKind.Folder)
            return Content(SimplePage(title, navigation, string.Empty), "text/html; charset=utf-8");
        if (node.CurrentRevisionId is null) return NotFound();
        var revision = await db.FileRevisions.AsNoTracking().SingleAsync(item => item.Id == node.CurrentRevisionId,
            cancellationToken);
        if (node.Kind == FileNodeKind.Asset)
        {
            var assetUrl = ImageUrl(slug, link, node.Id, revision.Id, node.Id, revision.Id);
            var label = WebUtility.HtmlEncode(node.Name);
            var notice = FileContentValidator.IsAttachmentName(node.Name)
                ? "仅可下载，不提供在线查看。归档包与设计源文件未做安全扫描，请确认来源。"
                : "可下载查看；在线查看器尚未启用。";
            return Content(SimplePage(title, navigation,
                $"<p>{label}</p><p>{notice}</p><p><a href=\"{WebUtility.HtmlEncode(assetUrl)}\" download>下载文件</a></p>"),
                "text/html; charset=utf-8");
        }
        if (node.Kind == FileNodeKind.Image)
        {
            var url = ImageUrl(slug, link, node.Id, revision.Id, node.Id, revision.Id);
            return Content(SimplePage(title, navigation,
                $"<img alt=\"{WebUtility.HtmlEncode(node.Name)}\" src=\"{WebUtility.HtmlEncode(url)}\">"),
                "text/html; charset=utf-8");
        }
        byte[] bytes;
        try { bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken); }
        catch (FileNotFoundException) { return StatusCode(503); }
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        var previewHtml = await PreviewHtmlBuilder.RenderAsync(Encoding.UTF8.GetString(bytes), node.Kind,
            path, link.WorkspaceId, async imagePath =>
            {
                var image = await tree.ResolveAsync(link.WorkspaceId, imagePath, cancellationToken);
                if (image is not { Kind: FileNodeKind.Image or FileNodeKind.Asset, CurrentRevisionId: not null }
                    || image.DeletedAt is not null) return false;
                if (!await ShareAssetScope.IsAssetInScopeAsync(db, link, node, image, cancellationToken))
                    return false;
                images[string.Join('/', imagePath)] = ImageUrl(slug, link, node.Id, revision.Id,
                    image.Id, image.CurrentRevisionId!.Value);
                return true;
            }, imageUrl: imagePath => images[string.Join('/', imagePath)], headerHtml: string.Empty);
        var assets = ShareViewerAssets.Resolve(HttpContext.RequestServices.GetService<Cairn.Server.Hosting.FrontendAssets>()?.WebRoot ?? env.WebRootPath);
        return Content(ShareDocumentPage(title, node.Kind, navigation, previewHtml, assets),
            "text/html; charset=utf-8");
    }

    private async Task<FileShareLink?> ActiveLink(string slug, CancellationToken cancellationToken)
    {
        if (slug.Length is < 12 or > 32 || !slug.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) return null;
        var now = clock.GetUtcNow();
        var link = await db.FileShareLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Slug == slug
            && item.PausedAt == null && item.DisabledAt == null
            && db.Workspaces.Any(workspace => workspace.Id == item.WorkspaceId && workspace.ArchivedAt == null)
            && (item.ExpiresAt == null || item.ExpiresAt > now), cancellationToken);
        if (link is not null && HttpContext.Features.Get<AuditRequestData>() is { } audit)
        {
            audit.AccessLinkId = link.Id;
            audit.WorkspaceId = link.WorkspaceId;
        }
        return link;
    }

    private bool HasPasswordAccess(FileShareLink link)
    {
        if (link.CodeHash is null) return true;
        if (!Request.Cookies.TryGetValue("cairn_share", out var token)) return false;
        try { return string.Equals(SessionProtector.Unprotect(token), CookiePayload(link), StringComparison.Ordinal); }
        catch (CryptographicException) { return false; }
    }

    private static string CookiePayload(FileShareLink link) => $"{link.Id:N}:{link.CodeVersion}";

    private async Task<(FileNode? Node, string[] Path)> InScope(FileShareLink link, Guid nodeId,
        CancellationToken cancellationToken)
    {
        if (!link.IncludeSubpages && nodeId != link.FileNodeId) return (null, []);
        var names = new List<string>();
        FileNode? requested = null;
        var foundRoot = false;
        var currentId = nodeId;
        for (var depth = 0; depth < FileTreeService.MaximumAncestorNodes; depth++)
        {
            var current = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == currentId
                && item.WorkspaceId == link.WorkspaceId && item.DeletedAt == null, cancellationToken);
            if (current is null) return (null, []);
            requested ??= current;
            if (current.Id == link.FileNodeId) foundRoot = true;
            if (current.ParentId is null) return foundRoot ? (requested, names.ToArray()) : (null, []);
            names.Insert(0, current.Name);
            currentId = current.ParentId.Value;
        }
        return (null, []);
    }

    private async Task<string> Navigation(FileShareLink link, FileNode node, string slug, string rootTitle,
        CancellationToken cancellationToken)
    {
        var root = await db.FileNodes.AsNoTracking().SingleAsync(item => item.Id == link.FileNodeId,
            cancellationToken);
        var children = link.IncludeSubpages && node.Kind != FileNodeKind.Image && node.Kind != FileNodeKind.Asset
            ? await db.FileNodes.AsNoTracking().Where(item => item.ParentId == node.Id && item.DeletedAt == null)
                .OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ToListAsync(cancellationToken)
            : [];
        AuditRequestData.RecordResultCount(HttpContext, children.Count);
        var home = $"/share/{slug}";
        var title = WebUtility.HtmlEncode(root.Name.Length == 0 ? rootTitle : root.Name);
        var ancestors = new List<FileNode>();
        for (var current = node; current.Id != root.Id && current.ParentId is Guid parentId
             && ancestors.Count < FileTreeService.MaximumAncestorNodes;)
        {
            ancestors.Add(current);
            var parent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == parentId
                && item.WorkspaceId == link.WorkspaceId && item.DeletedAt == null, cancellationToken);
            if (parent is null) break;
            current = parent;
        }
        string Current(FileNode item) => item.Id == node.Id ? " aria-current=\"page\"" : "";
        var trail = ancestors.Count == 0 || ancestors[^1].ParentId != root.Id ? string.Empty
            : string.Concat(ancestors.AsEnumerable().Reverse().Select(ancestor =>
                $" <span aria-hidden=\"true\">/</span> <a href=\"{home}/nodes/{ancestor.Id:D}\"{Current(ancestor)}>{WebUtility.HtmlEncode(ancestor.Name)}</a>"));
        var links = link.IncludeSubpages && node.Id == root.Id && root.ParentId is null
            ? await WorkspaceTreeAsync()
            : string.Concat(children.Select(child => Link(child, "")));
        var scope = root.ParentId is null ? "整个知识空间" : link.IncludeSubpages ? "当前页面和子页面" : "仅当前页面";
        var contents = links.Length > 0 ? $"<p>子页面</p><ul>{links}</ul>"
            : node.Kind == FileNodeKind.Folder ? "<p>此处没有可查看的子页面。</p>" : "";
        return $"""
            <header class="share-head">{ShareBrand}<strong>只读</strong><span>{scope}</span></header>
            <nav class="share-navigation{(contents.Length == 0 ? " share-path" : "")}" aria-label="分享内容">
            <a href="{home}"{Current(root)}>{title}</a>{trail}{contents}</nav>
            """;

        string Link(FileNode child, string branch) =>
            $"<li><a href=\"{home}/nodes/{child.Id:D}\">{WebUtility.HtmlEncode(child.Name)}</a>{branch}</li>";

        async Task<string> WorkspaceTreeAsync()
        {
            var nodes = await db.FileNodes.AsNoTracking().Where(item => item.WorkspaceId == link.WorkspaceId
                && item.ParentId != null && item.DeletedAt == null)
                .OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ToListAsync(cancellationToken);
            var byParent = nodes.ToLookup(item => item.ParentId);
            return RenderChildren(root.Id, 1);

            string RenderChildren(Guid parentId, int depth)
            {
                if (depth >= FileTreeService.MaximumAncestorNodes) return "";
                return string.Concat(byParent[parentId].Select(child =>
                {
                    var branch = RenderChildren(child.Id, depth + 1);
                    return Link(child, branch.Length == 0 ? "" : $"<ul>{branch}</ul>");
                }));
            }
        }
    }

    private string ImageUrl(string slug, FileShareLink link, Guid pageId, Guid revisionId,
        Guid imageId, Guid assetRevisionId)
    {
        var payload = $"{link.Id:N}:{pageId:N}:{revisionId:N}:{imageId:N}:{assetRevisionId:N}";
        return $"/share/{slug}/assets/{imageId:D}?token=" +
            Uri.EscapeDataString(ImageProtector.Protect(payload, TimeSpan.FromMinutes(30)));
    }

    // The password gate and simple pages also work without the document viewer bundle.
    private const string ShareBrand = """
        <span class="share-brand"><svg xmlns="http://www.w3.org/2000/svg" width="82" height="24" role="img" aria-label="Cairn" viewBox="0 0 328 96"><path fill="#D8760A" d="M32 19 47 6Q50 3.4 54 4L70 6.5Q73 7 75 9L83 17Q87.5 22 81 24L61 29Q58.5 29.6 55 29L34 26Q26 25 32 19Z"/><path fill="#0B6B5F" d="M7 52 9 46Q10 43 12 41.5L23 33Q25.5 31 29 31.5L54 35Q61 36 58 42L54.5 48Q53 50.5 50 51.25L14 60.25Q4 62.75 7 52Z"/><path fill="#0B6B5F" d="M4 77 11 69Q13 66.5 16 65.75L49 57.5Q54 56.25 58 57.5L79 64.5Q82 65.5 84 68.5L92 80Q98 89 86 89.6L45 92Q41 92.2 38 92L10 90Q-6 89 4 77Z"/><g fill="#102E2A" fill-rule="evenodd"><path transform="translate(2 0)" d="M165 34 155 38C152 30.5 147 26.5 138 26.5 126 26.5 119 35.5 119 48S126 69.5 138 69.5C146.5 69.5 152.5 65.5 155.5 57.5L165.5 61C161.5 73.5 151.5 80 138 80 119.5 80 107.5 66 107.5 48S120 16 138 16C151 16 161 22.5 165 34Z"/><path transform="translate(6 0)" d="M170 47C172 37.5 180.5 32.5 191.5 32.5 204.5 32.5 212 39 212 51V79H201.5V73.5C198 78 193 80 186.5 80 176.5 80 169.5 74.5 169.5 66 169.5 56 177.5 52.5 188 51.5L201 50V49.5C201 44 197.5 41.5 191.5 41.5 186 41.5 182.5 44 181 49ZM201 58 190 59.5Q180.5 60.5 180.5 65.5C180.5 69.5 183.5 71.5 188.5 71.5 196 71.5 201 67 201 60.5Z"/><path transform="translate(6 0)" d="M221 21.5 224.5 17Q225.8 15.5 228 15.5L230.5 16Q232.3 16.4 232.9 18L234 21.5Q235 25 231.5 25.8L224.5 27Q217 28 221 21.5Z M221.5 33.5H232.5V79H221.5Z"/><path transform="translate(6 0)" d="M242.5 33.5H253V41C256 35 261 32.5 267.5 32.5H270V43.5H266.5C258.5 43.5 253.5 48 253.5 57V79H242.5Z"/><path transform="translate(8 0)" d="M276 33.5H286.5V39.5C289.5 35 294.5 32.5 301 32.5 312 32.5 318 39.5 318 51V79H307V53C307 45.5 304 42.5 298 42.5 291.5 42.5 287 47 287 54.5V79H276Z"/></g></svg></span>
        """;
    private const string ShareBaseStyles = """
        body{margin:0;background:#fff;color:#16181d;font:14px/1.5 Inter,"Noto Sans SC","Microsoft YaHei",system-ui,sans-serif}
        .share-brand{display:inline-flex;align-items:center;line-height:0}
        .share-shell a:focus-visible,.share-gate :focus-visible{outline:2px solid #0b6b5f;outline-offset:2px}
        """;
    private const string ShareStyles = ShareBaseStyles + """
        .share-head{grid-column:1/-1;display:flex;align-items:center;flex-wrap:wrap;gap:12px;padding:14px 24px;border-bottom:1px solid #e7e9ec;color:#353b44}
        .share-head strong{color:#0b6b5f;background:#edf4f1;padding:2px 8px;border-radius:5px;font-size:12px}
        .share-shell{display:grid;grid-template-columns:clamp(220px,19vw,292px) minmax(0,1fr);align-content:start;min-height:100vh}
        .share-shell a{color:#0b6b5f;text-underline-offset:3px}
        .share-navigation{position:sticky;top:0;box-sizing:border-box;max-height:100dvh;overflow:auto;padding:20px;border-right:1px solid #e7e9ec;background:#f7f8f8;overflow-wrap:anywhere}
        .share-navigation [aria-current]{font-weight:600;color:#353b44;text-decoration:none}
        .share-navigation:not(.share-path) [aria-current="page"]{display:flex;align-items:center;box-sizing:border-box;min-height:34px;padding:6px 10px;border-radius:6px;background:#edf4f1;color:#0b6b5f;font-weight:650;box-shadow:inset 2px 0 #0b6b5f;text-decoration:none}
        .share-path,.share-path+*{grid-column:1/-1}
        .share-path{position:static;border:0;border-bottom:1px solid #e7e9ec;padding:10px 24px}
        .share-navigation p{margin:24px 0 8px;color:#515b65;font-size:13px}
        .share-navigation ul{margin:0;padding:0;list-style:none}
        .share-navigation ul ul{padding-left:min(4%,14px);border-left:1px solid #d4d8dd}
        .share-navigation li>a{display:flex;align-items:center;box-sizing:border-box;min-height:34px;padding:6px 10px;color:#353b44;text-decoration:none;border-radius:6px}
        .share-navigation li>a:hover,.share-navigation li>a:focus-visible{background:#edf4f1;color:#07554b;text-decoration:underline}
        .share-directory{grid-template-columns:minmax(0,1fr)}
        .share-directory .share-navigation{width:min(100%,840px);margin:12px auto;position:static;max-height:none;background:#fff;border:0;font-size:16px}
        .share-directory .share-navigation>a{font-size:20px}
        .share-frame{display:block;width:100%;min-height:max(420px,calc(100dvh - 60px));border:0;background:transparent}
        @media (max-width:760px),(max-width:1023px) and (max-height:519px) and (pointer:coarse){
          .share-head{padding:12px 16px;gap:8px}
          .share-shell{display:block}
          .share-navigation{position:static;max-height:35dvh;padding:8px 16px;border-right:0;border-bottom:1px solid #e7e9ec}
          .share-navigation>a,.share-navigation li>a{display:inline-flex;align-items:center;min-width:44px;max-width:100%;min-height:44px;font-size:16px}
          .share-navigation li>a{display:flex}
          .share-navigation p{margin:4px 0}
          .share-frame{min-height:320px}
        }
        """;

    private static ContentResult CodeForm(string slug, bool invalid)
    {
        var alert = invalid ? "<p role=\"alert\">密码错误，请重试。</p>" : "";
        return new ContentResult { ContentType = "text/html; charset=utf-8", Content = $$"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <link rel="icon" type="image/svg+xml" href="/favicon.svg">
            <title>页面分享</title><style>
            {{ShareBaseStyles}}
            .share-gate{max-width:432px;margin:clamp(16px,12vh,96px) auto;padding:24px}
            h1{font-size:26px;margin:32px 0 12px}
            form{display:grid;gap:10px;margin-top:24px}
            input,button{min-width:0;min-height:44px;box-sizing:border-box;font:inherit;font-size:16px;padding:8px 12px;border:1px solid #758781;border-radius:6px}
            button{background:#0b6b5f;border-color:#0b6b5f;color:white;cursor:pointer;font-weight:600;min-height:48px;margin-top:8px}
            button:hover{background:#07554b}
            [role=alert]{padding:8px 12px;border-radius:6px;color:#8c2424;background:#fbeceb}
            </style>
            <main class="share-gate">{{ShareBrand}}<h1>输入分享密码</h1><p>请使用分享者提供的密码查看这份只读内容。</p>
            {{alert}}<form method="post" action="/share/{{slug}}"><label for="code">访问密码</label><input id="code" name="code" type="password" autocomplete="off" required maxlength="64" autofocus><button type="submit">打开页面</button></form></main>
            </html>
            """ };
    }

    private static string ShareDocumentPage(string title, FileNodeKind kind, string navigation,
        string previewHtml, ShareViewerAssetsResult assets)
    {
        var encodedTitle = WebUtility.HtmlEncode(title);
        var nodeKind = kind == FileNodeKind.Markdown ? "markdown" : "html";
        var styleTags = string.Join("", assets.Stylesheets.Select(href =>
            $"<link rel=\"stylesheet\" href=\"{WebUtility.HtmlEncode(href)}\">"));
        var scriptTag = assets.ScriptPath is { Length: > 0 } scriptPath
            ? $"<script type=\"module\" src=\"{WebUtility.HtmlEncode(scriptPath)}\"></script>"
            : string.Empty;
        return $$"""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><link rel="icon" type="image/svg+xml" href="/favicon.svg"><title>{{encodedTitle}}</title>
            {{styleTags}}<style>{{ShareStyles}}</style></head>
            <body><main class="share-shell">{{navigation}}<iframe id="knowledge-share-frame" class="share-frame" title="{{encodedTitle}}" data-node-kind="{{nodeKind}}" sandbox="allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads" srcdoc="{{WebUtility.HtmlEncode(previewHtml)}}"></iframe></main><div id="knowledge-share-viewer-host"></div>{{scriptTag}}</body></html>
            """;
    }

    private static string SimplePage(string title, string navigation, string body) => $$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><link rel="icon" type="image/svg+xml" href="/favicon.svg"><title>{{WebUtility.HtmlEncode(title)}}</title>
        <link rel="stylesheet" href="/markdown-theme-light.css"><style>{{ShareStyles}}
        .knowledge-preview{box-sizing:border-box;min-width:0;max-width:900px;width:100%;margin:0 auto;padding:28px clamp(16px,3vw,36px) 72px;overflow-wrap:anywhere}
        .knowledge-preview img{max-width:100%}</style></head>
        <body><main class="share-shell{{(body.Length == 0 ? " share-directory" : "")}}">{{navigation}}
        {{(body.Length == 0 ? "" : $"<article class=\"knowledge-preview markdown-body\"><h1>{WebUtility.HtmlEncode(title)}</h1>{body}</article>")}}
        </main></body></html>
        """;

    private IActionResult SeeRoot(string slug)
    {
        Response.Headers.Location = $"/share/{slug}";
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private void SetPrivateHeaders()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'self' 'unsafe-inline'; font-src 'self'; " +
            "img-src 'self'; media-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    }

    private void SetDocumentShareHeaders()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; " +
            "img-src 'self' data: blob:; media-src 'self'; frame-src 'self'; connect-src 'none'; object-src 'none'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    }
}
