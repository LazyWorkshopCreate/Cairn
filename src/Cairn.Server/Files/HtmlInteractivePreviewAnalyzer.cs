using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Cairn.Server.Files;

public sealed record HtmlAssetResolution(FileNode? Node, bool IsRestricted);

public sealed record HtmlRelativeAssetAnalysis(
    bool ParseExceededLimit,
    bool AssetLimitExceeded,
    bool ReferencesRestrictedAsset,
    IReadOnlyList<FileNode> ResolvedAssets,
    int UnresolvedAssetCount,
    bool RequiresExternalResources = false)
{
    public bool HasRelativeAssets => ResolvedAssets.Count + UnresolvedAssetCount > 0;
}

public static partial class HtmlInteractivePreviewAnalyzer
{
    public const long MaxHtmlBytes = FileContentValidator.TextLimit;
    public const int MaxRelativeAssetReferences = 200;
    public const int MaxDomNodes = 25_000;

    public const string SandboxSrcdocCsp =
        "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; " +
        "img-src data: blob:; media-src data: blob:; font-src data:; connect-src 'none'; " +
        "frame-src 'none'; object-src 'none'; form-action 'none'; base-uri 'none';";

    private static readonly (string Selector, string Attribute)[] AssetAttributes =
    [
        ("img[src]", "src"),
        ("audio[src]", "src"),
        ("video[src]", "src"),
        ("video[poster]", "poster"),
        ("source[src]", "src"),
    ];

    public static bool IsPreviewableMediaAsset(FileNode node) =>
        node.Kind == FileNodeKind.Image
        || (node.Kind == FileNodeKind.Asset
            && Path.GetExtension(node.Name).ToLowerInvariant() is ".mp4" or ".mp3" or ".m4a");

    public static async Task<HtmlRelativeAssetAnalysis> AnalyzeRelativeAssetsAsync(
        string rawHtml,
        IReadOnlyList<string> documentPath,
        Func<IReadOnlyList<string>, Task<HtmlAssetResolution>> resolveAsset,
        CancellationToken cancellationToken,
        bool requireSelfContained = false)
    {
        var parser = new HtmlParser();
        using var document = await parser.ParseDocumentAsync(rawHtml, cancellationToken);
        if (document.All.Length > MaxDomNodes)
        {
            return new HtmlRelativeAssetAnalysis(
                ParseExceededLimit: true,
                AssetLimitExceeded: false,
                ReferencesRestrictedAsset: false,
                ResolvedAssets: [],
                UnresolvedAssetCount: 0);
        }

        var resolvedById = new Dictionary<Guid, FileNode>();
        var distinctCandidateKeys = new HashSet<string>(StringComparer.Ordinal);
        var resolvedCache = new Dictionary<string, HtmlAssetResolution>(StringComparer.Ordinal);
        var unresolvedCount = 0;
        var referencesRestricted = false;
        var assetLimitExceeded = false;

        foreach (var (selector, attribute) in AssetAttributes)
        {
            foreach (var element in document.QuerySelectorAll(selector))
            {
                var rawValue = element.GetAttribute(attribute);
                if (!TryClassifyRelativeUrl(rawValue, out var trimmed)) continue;

                var segments = PreviewHtmlBuilder.ResolveImagePath(documentPath, trimmed);
                if (segments is null)
                {
                    unresolvedCount++;
                    continue;
                }

                var key = string.Join('/', segments);
                if (distinctCandidateKeys.Add(key) && distinctCandidateKeys.Count > MaxRelativeAssetReferences)
                {
                    assetLimitExceeded = true;
                    break;
                }

                if (!resolvedCache.TryGetValue(key, out var resolution))
                {
                    resolution = await resolveAsset(segments);
                    resolvedCache[key] = resolution;
                }

                if (resolution.IsRestricted)
                    referencesRestricted = true;

                if (resolution.Node is { } node && !resolution.IsRestricted && IsPreviewableMediaAsset(node))
                    resolvedById.TryAdd(node.Id, node);
                else
                    unresolvedCount++;
            }

            if (assetLimitExceeded) break;
        }

        return new HtmlRelativeAssetAnalysis(
            ParseExceededLimit: false,
            AssetLimitExceeded: assetLimitExceeded,
            ReferencesRestrictedAsset: referencesRestricted,
            ResolvedAssets: resolvedById.Values.ToArray(),
            UnresolvedAssetCount: unresolvedCount,
            RequiresExternalResources: document.QuerySelector("script[src], link[rel=stylesheet][href], iframe[src], object[data], embed[src]") is not null
                || AssetAttributes.Any(pair => document.QuerySelectorAll(pair.Selector).Any(element =>
                    element.GetAttribute(pair.Attribute) is { } value && !value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
                || requireSelfContained && HasUnsupportedDependencies(document));
    }

    private static bool HasUnsupportedDependencies(IDocument document) =>
        document.QuerySelector("[srcset], track[src]") is not null
        || document.QuerySelectorAll("script").Any(script => ScriptDependency().IsMatch(script.TextContent))
        || document.QuerySelectorAll("style").Any(style => StyleDependency().IsMatch(style.TextContent))
        || document.QuerySelectorAll("[style]").Any(element =>
            StyleDependency().IsMatch(element.GetAttribute("style")!))
        || document.All.Any(element => element.Attributes.Any(attribute =>
            attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
            && ScriptDependency().IsMatch(attribute.Value)));

    [GeneratedRegex("""\b(?:fetch|import|XMLHttpRequest|WebSocket|EventSource|Worker|SharedWorker|sendBeacon)\s*\(|\b(?:import|export)\s+[^;]*?\bfrom\s*['"]|\bimport\s*['"]""",
        RegexOptions.NonBacktracking)]
    private static partial Regex ScriptDependency();

    [GeneratedRegex("""@import\b|url\(\s*['"]?(?!data:|#)[^\s'")]+""", RegexOptions.IgnoreCase)]
    private static partial Regex StyleDependency();

    public static async Task<string> PrepareResponseHtmlAsync(
        string rawHtml,
        string bridgeNonce,
        string theme = "light",
        CancellationToken cancellationToken = default)
    {
        var normalizedTheme = NormalizeTheme(theme);
        var parser = new HtmlParser();
        using var document = await parser.ParseDocumentAsync(rawHtml, cancellationToken);
        StripDangerousHeadTags(document);
        PrependSecurityMetaTags(document, SandboxSrcdocCsp);
        ApplyInitialTheme(document, normalizedTheme);
        AppendBridgeScript(document, "vk-html-preview", bridgeNonce);
        return SerializeHtml(document, rawHtml);
    }

    private static bool TryClassifyRelativeUrl(string? rawValue, out string trimmed)
    {
        trimmed = string.Empty;
        if (string.IsNullOrWhiteSpace(rawValue)) return false;
        trimmed = rawValue.Trim();
        if (trimmed.StartsWith('#')
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || ExplicitSchemeRegex().IsMatch(trimmed))
        {
            return false;
        }

        return true;
    }

    private static void StripDangerousHeadTags(IDocument document)
    {
        foreach (var node in document.QuerySelectorAll("base").ToArray())
            node.Remove();

        foreach (var meta in document.QuerySelectorAll("meta[http-equiv]").ToArray())
        {
            var equiv = meta.GetAttribute("http-equiv")?.Trim();
            if (string.Equals(equiv, "content-security-policy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(equiv, "content-security-policy-report-only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(equiv, "refresh", StringComparison.OrdinalIgnoreCase))
            {
                meta.Remove();
            }
        }
    }

    private static void PrependSecurityMetaTags(IDocument document, string cspContent)
    {
        IElement? head = document.Head;
        if (head is null)
        {
            var root = document.DocumentElement;
            if (root is null) return;
            head = document.CreateElement("head");
            root.InsertBefore(head, root.FirstChild);
        }

        var cspMeta = document.CreateElement("meta");
        cspMeta.SetAttribute("http-equiv", "Content-Security-Policy");
        cspMeta.SetAttribute("content", cspContent);

        var referrerMeta = document.CreateElement("meta");
        referrerMeta.SetAttribute("name", "referrer");
        referrerMeta.SetAttribute("content", "no-referrer");

        head.InsertBefore(cspMeta, head.FirstChild);
        head.InsertBefore(referrerMeta, cspMeta.NextSibling);
    }

    private static void ApplyInitialTheme(IDocument document, string normalizedTheme)
    {
        if (document.DocumentElement is not { } html) return;
        html.SetAttribute("data-kb-theme", normalizedTheme);
        var style = html.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(style))
            html.SetAttribute("style", $"color-scheme: {normalizedTheme};");
    }

    private static void AppendBridgeScript(
        IDocument document,
        string channel,
        string bridgeNonce)
    {
        var body = (INode?)document.Body ?? document.DocumentElement;
        if (body is null) return;

        var channelJson = JsonSerializer.Serialize(channel);
        var nonceJson = JsonSerializer.Serialize(bridgeNonce);
        // 内层沙箱文档（opaque null origin）中 window.location.origin 为字符串 "null"，
        // 作为 targetOrigin 会抛 SyntaxError，故统一以 '*' 发送；接收侧依靠 channel + nonce + source 校验。
        var targetExpr = "'*'";

        var script = document.CreateElement("script");
        script.TextContent = $$"""
            (function(){
              var CH = {{channelJson}};
              var NONCE = {{nonceJson}};
              var TARGET = {{targetExpr}};
              var lastHeight = 0;
              var scheduled = false;
              function measureHeight() {
                var docEl = document.documentElement;
                var bodyEl = document.body;
                if (!docEl || !bodyEl) return 160;
                var maxBottom = 0;
                var children = bodyEl.children;
                for (var i = 0; i < children.length; i++) {
                  var child = children[i];
                  if (child.tagName === 'SCRIPT' || child.tagName === 'STYLE') continue;
                  var cs = window.getComputedStyle(child);
                  if (!cs || cs.display === 'none' || cs.position === 'fixed') continue;
                  var rect = child.getBoundingClientRect();
                  var mb = parseFloat(cs.marginBottom) || 0;
                  var b = rect.bottom + window.scrollY + mb;
                  if (b > maxBottom) maxBottom = b;
                }
                var bodyStyle = window.getComputedStyle(bodyEl);
                var pb = parseFloat(bodyStyle && bodyStyle.paddingBottom) || 0;
                var tight = maxBottom > 0 ? Math.ceil(maxBottom + pb) : 0;
                var raw = Math.max(bodyEl.scrollHeight || 0, docEl.scrollHeight || 0);
                var h = (raw <= window.innerHeight + 2 && tight > 0) ? tight : Math.max(tight, raw);
                if (!isFinite(h) || h < 160) h = 160;
                if (h > 20000) h = 20000;
                return Math.round(h);
              }
              function sendHeight() {
                scheduled = false;
                var h = measureHeight();
                if (h === lastHeight) return;
                lastHeight = h;
                try {
                  window.parent.postMessage({ channel: CH, nonce: NONCE, type: 'height', height: h }, TARGET);
                } catch (_) {}
              }
              function schedule() {
                if (scheduled) return;
                scheduled = true;
                (window.requestAnimationFrame || function(fn){ return setTimeout(fn, 16); })(sendHeight);
              }
              window.addEventListener('message', function(ev) {
                if (ev.source !== window.parent) return;
                var d = ev.data;
                if (!d || typeof d !== 'object' || d.channel !== CH || d.nonce !== NONCE) return;
                if (d.type === 'theme') {
                  var nextTheme = d.theme === 'dark' ? 'dark' : 'light';
                  var root = document.documentElement;
                  if (root) {
                    root.setAttribute('data-kb-theme', nextTheme);
                    root.style.colorScheme = nextTheme;
                    if (d.vars && typeof d.vars === 'object') {
                      var allowed = ['--kb-host-bg', '--kb-host-fg', '--kb-host-surface', '--kb-host-border', '--kb-host-accent'];
                      for (var k = 0; k < allowed.length; k++) {
                        var key = allowed[k];
                        if (typeof d.vars[key] === 'string' && d.vars[key].length <= 64) {
                          root.style.setProperty(key, d.vars[key]);
                        }
                      }
                    }
                  }
                } else if (d.type === 'measure') {
                  lastHeight = 0;
                  schedule();
                }
              });
              if (typeof ResizeObserver === 'function') {
                var ro = new ResizeObserver(schedule);
                ro.observe(document.documentElement);
                if (document.body) ro.observe(document.body);
              }
              if (typeof MutationObserver === 'function' && document.body) {
                var mo = new MutationObserver(schedule);
                mo.observe(document.body, { childList: true, subtree: true, attributes: true, characterData: true });
              }
              window.addEventListener('load', schedule);
              window.addEventListener('resize', schedule);
              if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', schedule);
              } else {
                schedule();
              }
            })();
            """;
        body.AppendChild(script);
    }

    private static string SerializeHtml(IDocument document, string originalHtml)
    {
        var html = document.ToHtml();
        if (html.TrimStart().StartsWith("<!", StringComparison.Ordinal))
            return html;
        return "<!DOCTYPE html>\n" + html;
    }

    private static string NormalizeTheme(string? theme) =>
        string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.-]*:", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitSchemeRegex();
}
