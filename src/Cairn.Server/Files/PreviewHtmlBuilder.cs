using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using Cairn.Server.Discussions;
using Markdig;

namespace Cairn.Server.Files;

public static class PreviewHtmlBuilder
{
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions().DisableHtml().UseSafeBreakTag().Build();
    private static string PreviewStart(string theme, int columns, bool wide, string headerHtml) => $$"""
        <!doctype html><html lang="zh-CN" class="theme-{{theme}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <link rel="stylesheet" href="/markdown-theme-{{theme}}.css">
        <link rel="stylesheet" href="/katex.min.css">
        <style>
        html { background: #fff; }
        html.theme-dark { background: #0d1117; }
        @media (prefers-color-scheme: dark) { html.theme-system { background: #0d1117; } }
        body { margin: 0; }
        .knowledge-preview { box-sizing: border-box; max-width: {{(wide ? "none" : columns == 1 ? "900px" : columns == 2 ? "1500px" : "1800px")}}; min-height: 100vh; margin: 0 auto; padding: 28px 36px 72px; overflow-wrap: anywhere; }
        .markdown-body { font-family: Inter, "Noto Sans SC", "Microsoft YaHei", system-ui, sans-serif; font-size: 14px; line-height: 1.65; }
        .markdown-body h1 { font-size: 1.65em; } .markdown-body h2 { font-size: 1.35em; } .markdown-body h3 { font-size: 1.16em; }
        .markdown-body p, .markdown-body ul, .markdown-body ol { margin-bottom: 12px; }
        .markdown-body img, .markdown-body video { max-width: 100%; height: auto; }
        .knowledge-asset-card, .knowledge-viewer-card { display: inline-block; padding: 10px 14px; border: 1px solid #c9d6d2; border-radius: 8px; background: #f6f9f8; color: #18332d; text-decoration: none; }
        .knowledge-viewer-card { border-color: #9db9b0; background: #eef6f3; }
        .knowledge-asset-missing { border-color: #d5a3a3; background: #fdf2f2; color: #8a1f1f; }
        .knowledge-asset-warning { color: #8a1f1f; }
        .knowledge-media-block { display: block; margin: 12px 0; }
        .knowledge-media-block video, .knowledge-media-block audio { max-width: 100%; }
        .markdown-body { column-count: {{columns}}; column-gap: 40px; }
        .markdown-body h1, .markdown-body h2, .markdown-body h3, .markdown-body h4, .markdown-body pre, .markdown-body table, .markdown-body blockquote { break-inside: avoid-column; }
        .markdown-body .katex-display { max-width: 100%; overflow-x: auto; overflow-y: hidden; padding: 6px 0 12px; }
        .knowledge-math-block { margin: 12px 0; max-width: 100%; overflow-x: auto; overflow-y: hidden; }
        @media (max-width: 900px) { .markdown-body { column-count: 1; padding: 22px 20px 56px; } }
        </style></head><body>{{headerHtml}}<article class="knowledge-preview markdown-body">
        """;
    private const string PreviewEnd = "</article></body></html>";

    public const string StandaloneAttachmentCsp =
        "default-src 'none'; script-src 'none'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'none'; connect-src 'none'; base-uri 'none'; form-action 'none'";

    public const string StandaloneAttachmentHttpCsp =
        "sandbox allow-popups allow-popups-to-escape-sandbox; " + StandaloneAttachmentCsp + "; object-src 'none'";

    private static string StandalonePreviewStart(string theme, bool wide) => $$"""
        <!doctype html><html lang="zh-CN" class="theme-{{theme}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <meta http-equiv="Content-Security-Policy" content="{{StandaloneAttachmentCsp}}">
        <link rel="stylesheet" href="/markdown-theme-{{theme}}.css">
        <style>
        html { background: #fff; }
        html.theme-dark { background: #0d1117; }
        @media (prefers-color-scheme: dark) { html.theme-system { background: #0d1117; } }
        body { margin: 0; }
        .knowledge-preview { box-sizing: border-box; max-width: {{(wide ? "none" : "900px")}}; min-height: 100vh; margin: 0 auto; padding: 24px 32px 56px; overflow-wrap: anywhere; }
        .markdown-body { font-family: Inter, "Noto Sans SC", "Microsoft YaHei", system-ui, sans-serif; font-size: 14px; line-height: 1.65; }
        .markdown-body h1 { font-size: 1.65em; } .markdown-body h2 { font-size: 1.35em; } .markdown-body h3 { font-size: 1.16em; }
        .markdown-body p, .markdown-body ul, .markdown-body ol { margin-bottom: 12px; }
        .markdown-body .math { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 0.92em; background: rgba(127, 127, 127, 0.12); padding: 1px 5px; border-radius: 4px; }
        .markdown-body div.math { display: block; padding: 10px 14px; margin: 12px 0; overflow-x: auto; white-space: pre-wrap; }
        @media (max-width: 900px) { .markdown-body { padding: 18px 18px 44px; } }
        </style></head><body><article class="knowledge-preview markdown-body">
        """;

    public static async Task<string> RenderStandaloneAttachmentAsync(
        string source, FileNodeKind kind, string theme = "light", bool wide = false)
    {
        if (kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (theme is not ("light" or "dark" or "system"))
            throw new ArgumentOutOfRangeException(nameof(theme));

        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in new[] { "a", "article", "blockquote", "br", "code", "dd", "del", "div",
                     "dl", "dt", "em", "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6",
                     "header", "hr", "i", "li", "main", "ol", "p", "pre", "s", "section", "span", "strong",
                     "sub", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "u", "ul" })
            sanitizer.AllowedTags.Add(tag);
        sanitizer.AllowedAttributes.Clear();
        foreach (var attribute in new[] { "href", "title", "class", "colspan", "rowspan" })
            sanitizer.AllowedAttributes.Add(attribute);
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.Add("https");

        var raw = kind == FileNodeKind.Markdown
            ? Markdown.ToHtml(source, MarkdownPipeline)
            : (await new HtmlParser().ParseDocumentAsync(source)).Body?.InnerHtml ?? source;
        var sanitized = sanitizer.Sanitize(raw);

        var document = await new HtmlParser().ParseDocumentAsync(sanitized);
        foreach (var blocked in document.QuerySelectorAll("img, video, audio, source, picture, svg, iframe, script, style, object, embed, form, input, button, select, textarea, link, meta, base").ToArray())
            blocked.Remove();

        foreach (var element in document.All)
        {
            if (kind == FileNodeKind.Html)
            {
                element.RemoveAttribute("class");
            }
            else if (element.ClassList.Length > 0)
            {
                var kept = element.ClassList
                    .Where(cls => cls.Equals("math", StringComparison.Ordinal)
                        || cls.StartsWith("math-", StringComparison.Ordinal)
                        || cls.StartsWith("language-", StringComparison.Ordinal))
                    .ToArray();
                if (kept.Length == 0) element.RemoveAttribute("class");
                else element.ClassName = string.Join(' ', kept);
            }
        }

        foreach (var link in document.QuerySelectorAll("a[href]").ToArray())
        {
            var href = link.GetAttribute("href");
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            {
                link.RemoveAttribute("href");
            }
            else
            {
                link.SetAttribute("rel", "noopener noreferrer");
                link.SetAttribute("target", "_blank");
            }
        }

        var body = document.Body?.InnerHtml ?? string.Empty;
        return StandalonePreviewStart(theme, wide) + body + PreviewEnd;
    }

    public static async Task<string> RenderAsync(string source, FileNodeKind kind,
        IReadOnlyList<string> documentPath, Guid workspaceId,
        Func<IReadOnlyList<string>, Task<bool>> imageExists,
        string theme = "light", int columns = 1, bool wide = false,
        Func<IReadOnlyList<string>, string>? imageUrl = null, string headerHtml = "",
        Func<IReadOnlyList<string>, string?>? protectedMediaUrl = null)
    {
        if (kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (theme is not ("light" or "dark" or "system") || columns is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(theme));
        var content = await RenderContentAsync(source, kind, documentPath, workspaceId,
            imageExists, imageUrl, protectedMediaUrl);
        return PreviewStart(theme, columns, wide, headerHtml) + content + PreviewEnd;
    }

    /// <summary>
    /// 返回净化并重写后的正文片段（不含外壳）。C2：块标识在净化与二次重写之后覆盖式注入，
    /// HtmlSanitizer.AllowedAttributes 不含 id / data-*，也不因批注放宽；
    /// NormalizedTextService 以同一片段计算坐标，保证前端回溯的 blockKey 与服务端投影一致。
    /// </summary>
    public static async Task<string> RenderContentAsync(string source, FileNodeKind kind,
        IReadOnlyList<string> documentPath, Guid workspaceId,
        Func<IReadOnlyList<string>, Task<bool>> imageExists,
        Func<IReadOnlyList<string>, string>? imageUrl = null,
        Func<IReadOnlyList<string>, string?>? protectedMediaUrl = null)
    {
        if (kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            throw new ArgumentOutOfRangeException(nameof(kind));

        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in new[] { "a", "article", "audio", "blockquote", "br", "code", "dd", "del", "div",
                     "dl", "dt", "em", "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6",
                     "header", "hr", "i", "img", "li", "main", "ol", "p", "pre", "s", "section", "source",
                     "span", "strong", "table", "tbody", "td", "th", "thead", "tr", "u", "ul", "video" })
            sanitizer.AllowedTags.Add(tag);
        sanitizer.AllowedAttributes.Clear();
        foreach (var attribute in new[] { "href", "src", "alt", "title", "class", "colspan", "rowspan",
                     "controls", "preload", "playsinline", "width", "height", "type", "download", "muted" })
            sanitizer.AllowedAttributes.Add(attribute);
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.Add("https");
        var content = kind == FileNodeKind.Markdown
            ? Markdown.ToHtml(source, MarkdownPipeline)
            : (await new HtmlParser().ParseDocumentAsync(source)).Body?.InnerHtml ?? source;
        var html = sanitizer.Sanitize(content);

        var document = await new HtmlParser().ParseDocumentAsync(html);
        StripReservedClasses(document);
        string Url(IReadOnlyList<string> path) => imageUrl?.Invoke(path) ?? protectedMediaUrl?.Invoke(path) ??
            $"/v1/workspaces/{workspaceId:D}/files/" + string.Join('/', path.Select(Uri.EscapeDataString));

        foreach (var image in document.QuerySelectorAll("img").ToArray())
        {
            var path = ResolveImagePath(documentPath, image.GetAttribute("src"));
            var isAsset = path is not null && FileContentValidator.IsAssetName(path[^1]);
            if (path is null || !await imageExists(path))
            {
                // 旧图片无效引用保持静默移除（向后兼容，设计 §3.1 例外）；
                // 新资产引用失效必须留下可见的「资源失效」状态，便于作者发现断链（R10）。
                if (!isAsset) image.Remove();
                else image.OuterHtml = FailureCard(path is null ? "(无效路径)" : path[^1]);
                continue;
            }
            var url = Url(path);
            if (isAsset)
            {
                var label = WebUtility.HtmlEncode(path![^1]);
                var extension = Path.GetExtension(path[^1]).ToLowerInvariant();
                if (imageUrl is null && extension == ".pdf")
                {
                    // 文档沙箱禁脚本：这里只放「打开查看器」链接，viewer 由可信壳在独立源承载（ADR-0001）。
                    var viewer = "/viewer?workspaceId=" + workspaceId.ToString("D")
                        + "&path=" + Uri.EscapeDataString(string.Join('/', path));
                    image.OuterHtml = $"<a class=\"knowledge-viewer-card\" href=\"{WebUtility.HtmlEncode(viewer)}\" " +
                        "target=\"_blank\" rel=\"noopener noreferrer\">" +
                        $"[查看器] {label}（在新标签打开只读查看器）</a>";
                }
                else if (MediaKind(extension) is { } media)
                {
                    // Markdown 的 ![](clip.mp4) 会被解析成 img；按格式生成原生媒体元素，
                    // 并保留静态降级下载卡片。文档预览 script-src 'none'，无法做 error 事件降级。
                    image.OuterHtml = MediaBlock(url, label, media.Tag, media.Mime, protectedMediaUrl?.Invoke(path) is not null);
                }
                else
                {
                    image.OuterHtml = $"<a class=\"knowledge-asset-card\" href=\"{WebUtility.HtmlEncode(url)}\" " +
                        $"download rel=\"noopener noreferrer\">[资源] {label}（点击下载，不提供在线查看）" +
                        RiskNotice(path[^1]) + "</a>";
                }
                continue;
            }
            image.SetAttribute("src", url);
        }
        // 媒体标签的 src 复用同一套相对路径校验；附件类资产禁止内联播放。
        foreach (var media in document.QuerySelectorAll("video[src], audio[src], source[src]").ToArray())
        {
            // 上一步由服务端生成的原生媒体元素携带已鉴权 URL，不能再走相对路径解析。
            if (media.ClassList.Contains("knowledge-media")) continue;
            var path = ResolveImagePath(documentPath, media.GetAttribute("src"));
            if (path is null || !await imageExists(path) || FileContentValidator.IsAttachmentName(path[^1]))
            {
                media.Remove();
                continue;
            }
            media.SetAttribute("src", Url(path));
        }
        foreach (var link in document.QuerySelectorAll("a[href]").ToArray())
        {
            // 上一步由服务端生成的资源卡片携带可信鉴权 URL，不能再走「外部链接」净化。
            if (link.ClassList.Contains("knowledge-asset-card")
                || link.ClassList.Contains("knowledge-viewer-card")) continue;
            var href = link.GetAttribute("href");
            var path = ResolveImagePath(documentPath, href);
            if (path is not null && FileContentValidator.IsAssetName(path[^1]))
            {
                // 新资产引用失效：保留原链接可见文本与失效状态卡片，避免归一化块偏移且不丢失断链提示（R10 / F-18）。
                if (!await imageExists(path))
                {
                    link.OuterHtml = $"{link.InnerHtml}{FailureCard(path[^1])}";
                    continue;
                }
                var extension = Path.GetExtension(path[^1]).ToLowerInvariant();
                var label = WebUtility.HtmlEncode(path[^1]);
                if (imageUrl is null && extension == ".pdf")
                {
                    link.SetAttribute("href", "/viewer?workspaceId=" + workspaceId.ToString("D")
                        + "&path=" + Uri.EscapeDataString(string.Join('/', path)));
                    link.SetAttribute("target", "_blank");
                    link.RemoveAttribute("download");
                    link.SetAttribute("rel", "noopener noreferrer");
                }
                else if (MediaKind(extension) is { } media)
                {
                    link.OuterHtml = MediaBlock(Url(path), label, media.Tag, media.Mime, protectedMediaUrl?.Invoke(path) is not null);
                }
                else
                {
                    link.SetAttribute("href", Url(path));
                    link.SetAttribute("download", path[^1]);
                    link.SetAttribute("rel", "noopener noreferrer");
                    link.InnerHtml += RiskNotice(path[^1]);
                }
                continue;
            }
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                link.RemoveAttribute("href");
            else
            {
                link.SetAttribute("rel", "noopener noreferrer");
                link.SetAttribute("target", "_blank");
            }
        }
        // 注入发生在净化之后：属性值由序号生成、不含用户输入，源文档自带同名属性被覆盖。
        InjectBlockKeys(document.Body as IElement ?? document.DocumentElement);
        return document.Body?.InnerHtml ?? string.Empty;
    }

    private static void StripReservedClasses(AngleSharp.Dom.IDocument document)
    {
        foreach (var element in document.All)
        {
            var reserved = element.ClassList
                .Where(item => item.StartsWith("knowledge-", StringComparison.OrdinalIgnoreCase)
                    || item.StartsWith("kb-", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (reserved.Length == 0) continue;
            foreach (var item in reserved) element.ClassList.Remove(item);
            if (element.ClassList.Length == 0) element.RemoveAttribute("class");
        }
    }

    private static void InjectBlockKeys(IElement root)
    {
        var blocks = NormalizedTextService.SelectBlocks(root);
        for (var index = 0; index < blocks.Length; index++)
        {
            blocks[index].RemoveAttribute("data-kb-block");
            blocks[index].SetAttribute("data-kb-block", $"b{index}");
        }
    }

    private static (string Tag, string Mime)? MediaKind(string extension) => extension switch
    {
        ".mp4" => ("video", "video/mp4"),
        ".mp3" => ("audio", "audio/mpeg"),
        ".m4a" => ("audio", "audio/mp4"),
        _ => null
    };

    private static bool IsArchiveOrDesign(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".rar" or ".7z" or ".tar"
            or ".gz" or ".tgz" or ".psd" or ".ai" or ".sketch" or ".fig" or ".dwg";

    // U2 纳入的归档包 / 设计源文件不解压、不查毒、不 CDR；下载侧必须明示风险。
    private static string RiskNotice(string name) => IsArchiveOrDesign(name)
        ? "<small class=\"knowledge-asset-warning\">（未做安全扫描，请确认来源）</small>"
        : "";

    private static string FailureCard(string label) =>
        "<span class=\"knowledge-asset-card knowledge-asset-missing\" role=\"status\">" +
        $"[资源失效] {WebUtility.HtmlEncode(label)}（引用不存在或无权访问）</span>";

    // 文档预览的 CSP 为 script-src 'none'，无法绑定 error 事件；这里提供静态降级
    // 下载卡片。资产详情面板另有 error 事件驱动的 L3 降级。
    private static string MediaBlock(string url, string encodedLabel, string tag, string mime, bool protectedMedia)
    {
        var encoded = WebUtility.HtmlEncode(url);
        var controls = protectedMedia ? "controls controlslist=\"nodownload\"" : "controls";
        var download = protectedMedia ? string.Empty
            : $"<a class=\"knowledge-asset-card\" href=\"{encoded}\" download rel=\"noopener noreferrer\">" +
              $"[资源] {encodedLabel}（下载原文件 / 播放失败时点此）</a>";
        return "<span class=\"knowledge-media-block\">" +
            $"<{tag} class=\"knowledge-media\" {controls} preload=\"metadata\" playsinline>" +
            $"<source class=\"knowledge-media\" src=\"{encoded}\" type=\"{mime}\">" +
            $"浏览器不支持该媒体格式。</{tag}>" +
            download + "</span>";
    }

    internal static IReadOnlyList<string>? ResolveImagePath(IReadOnlyList<string> documentPath, string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.StartsWith('/') || source.Contains('\\')
            || source.Contains('?') || source.Contains('#') || source.Contains(':')) return null;
        var path = documentPath.Take(documentPath.Count - 1).ToList();
        foreach (var raw in source.Split('/'))
        {
            string part;
            try { part = Uri.UnescapeDataString(raw); }
            catch (UriFormatException) { return null; }
            if (part == ".") continue;
            if (part == "..")
            {
                if (path.Count == 0) return null;
                path.RemoveAt(path.Count - 1);
                continue;
            }
            if (string.IsNullOrWhiteSpace(part) || part.Contains('/') || part.Contains('\\')
                || part.Contains(':') || part.Any(char.IsControl)) return null;
            path.Add(part);
        }
        return FilePath.Parse(string.Join('/', path));
    }
}
