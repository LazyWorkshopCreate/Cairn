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
        Response.Cookies.Append("cairn_share", SessionProtector.Protect(link.Id.ToString("N"), expires),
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
        try { return SessionProtector.Unprotect(token) == link.Id.ToString("N"); }
        catch (CryptographicException) { return false; }
    }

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
        var trail = ancestors.Count == 0 || ancestors[^1].ParentId != root.Id ? string.Empty
            : string.Concat(ancestors.AsEnumerable().Reverse().Select(ancestor =>
                $" <span aria-hidden=\"true\">/</span> <a href=\"{home}/nodes/{ancestor.Id:D}\">{WebUtility.HtmlEncode(ancestor.Name)}</a>"));
        var links = link.IncludeSubpages && node.Id == root.Id && root.ParentId is null
            ? await WorkspaceTreeAsync()
            : string.Concat(children.Select(child => Link(child, "")));
        return $"<nav class=\"share-navigation\" style=\"width:100%;box-sizing:border-box;max-width:900px;margin:0 auto;flex:0 0 auto;padding:18px 36px 0;font:14px system-ui,sans-serif\">" +
            $"<a href=\"{home}\">{title}</a>{trail}" +
            (links.Length == 0 ? "" : $"<p>子页面</p><ul>{links}</ul>") + "</nav>";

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

    private static ContentResult CodeForm(string slug, bool invalid)
    {
        var alert = invalid ? "<p role=\"alert\">密码错误，请重试。</p>" : "";
        return new ContentResult { ContentType = "text/html; charset=utf-8", Content = $$"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>页面分享</title><style>body{font:16px system-ui,sans-serif;max-width:420px;margin:12vh auto;padding:24px;color:#18332d}form{display:grid;gap:14px}input,button{font:inherit;padding:10px;border:1px solid #abc4be;border-radius:8px}button{background:#08766d;color:white;cursor:pointer}p{color:#b42332}</style>
            <h1>输入分享密码</h1>{{alert}}<form method="post" action="/share/{{slug}}"><label for="code">访问密码</label><input id="code" name="code" type="password" autocomplete="off" required maxlength="64" autofocus><button type="submit">打开页面</button></form>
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
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{{encodedTitle}}</title>
            {{styleTags}}<style>
            html,body{margin:0;min-height:100%;background:#ffffff;color:#111c2d}
            .share-shell{display:flex;flex-direction:column;min-height:100vh}
            .share-frame{display:block;width:100%;flex:1 0 auto;min-height:420px;border:0;background:transparent}
            @media (max-width:900px){.share-navigation{padding:14px 20px 0 !important} }
            </style></head>
            <body><main class="share-shell">{{navigation}}<iframe id="knowledge-share-frame" class="share-frame" title="{{encodedTitle}}" data-node-kind="{{nodeKind}}" sandbox="allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads" srcdoc="{{WebUtility.HtmlEncode(previewHtml)}}"></iframe></main><div id="knowledge-share-viewer-host"></div>{{scriptTag}}</body></html>
            """;
    }

    private static string SimplePage(string title, string navigation, string body) => $$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{{WebUtility.HtmlEncode(title)}}</title>
        <link rel="stylesheet" href="/markdown-theme-light.css"><style>body{margin:0}.knowledge-preview{box-sizing:border-box;max-width:900px;margin:auto;padding:28px 36px 72px;min-height:100vh}.knowledge-preview img{max-width:100%}</style></head>
        <body>{{navigation}}<article class="knowledge-preview markdown-body"><h1>{{WebUtility.HtmlEncode(title)}}</h1>{{body}}</article></body></html>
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
