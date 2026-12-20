using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Discussions;

public sealed record NormalizedBlock(string Key, string Kind, int Start, int End, string TextSha256);

public sealed record NormalizedDocument(string Text, List<NormalizedBlock> Blocks, string Sha256);

public sealed record Projection(string Text, List<NormalizedBlock> Blocks, string Sha256);

public sealed record ReanchorResult(DiscussionAnchorState State, int? Start, int? End, string? BlockKey);

/// <summary>
/// kb-nt-v1：服务端唯一的锚点归一化与重锚实现（ADR-0003 A3 / A14）。
/// 输入是 PreviewHtmlBuilder 生成的净化后预览 HTML，保证坐标与用户所见一致；
/// 计数单位为 Unicode code point，不是 UTF-16 code unit，也不是字节。
/// </summary>
public sealed class NormalizedTextService(
    CairnDbContext db,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    IOptions<DiscussionOptions> options,
    TimeProvider clock)
{
    public const string Profile = "kb-nt-v1";
    public const string BlockSelector = "p,h1,h2,h3,h4,h5,h6,li,td,th,blockquote,pre,figcaption";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private DiscussionOptions Limits => options.Value;

    /// <summary>纯函数，供单元测试与坐标一致性 fixture 使用。</summary>
    public static NormalizedDocument Normalize(string previewHtml)
    {
        var document = new HtmlParser().ParseDocument(previewHtml);
        var root = document.QuerySelector("article.knowledge-preview") as IElement
                   ?? document.Body as IElement
                   ?? document.DocumentElement;

        var candidates = SelectBlocks(root);
        var text = new StringBuilder();
        var blocks = new List<NormalizedBlock>();
        int position = 0;
        foreach (var element in candidates)
        {
            var fragment = new StringBuilder();
            AppendText(element, fragment, isRoot: true);
            var normalized = NormalizeFragment(fragment.ToString());
            if (position > 0)
            {
                text.Append('\n');
                position += 1;
            }
            var start = position;
            foreach (var rune in normalized.EnumerateRunes())
            {
                text.Append(rune.ToString());
                position += 1;
            }
            blocks.Add(new NormalizedBlock(
                $"b{blocks.Count}", element.LocalName, start, position,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
                    .ToLowerInvariant()));
        }
        var full = text.ToString();
        return new NormalizedDocument(full, blocks,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant());
    }

    /// <summary>
    /// 取得某不可变 revision 的归一化文本投影；首次访问时按 revision 计算并缓存，永不失效。
    /// 源码只经 PreviewHtmlBuilder 净化，不进入索引 / 模型 / 日志。
    /// </summary>
    public async Task<Projection> GetProjectionAsync(Guid workspaceId, FileNode node, Guid revisionId,
        CancellationToken cancellationToken)
    {
        var cached = await db.DiscussionTextProjections.AsNoTracking().SingleOrDefaultAsync(
            item => item.RevisionId == revisionId && item.Profile == Profile, cancellationToken);
        if (cached is not null)
            return new Projection(cached.NormalizedText, DeserializeBlocks(cached.BlocksJson), cached.Sha256);

        var revision = await db.FileRevisions.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == revisionId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw new InvalidOperationException("Revision not found for discussion projection.");
        var bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken);
        var source = Encoding.UTF8.GetString(bytes);
        var documentPath = await ShareAssetScope.ResolveActivePathAsync(db, workspaceId, node, cancellationToken)
            ?? [node.Name];
        var contentHtml = await PreviewHtmlBuilder.RenderContentAsync(source, node.Kind,
            documentPath, workspaceId, async assetPath =>
            {
                var asset = await tree.ResolveAsync(workspaceId, assetPath, cancellationToken);
                return asset is { Kind: FileNodeKind.Image or FileNodeKind.Asset, CurrentRevisionId: not null }
                    && asset.DeletedAt is null;
            });
        var normalized = Normalize(contentHtml);
        var blocksJson = JsonSerializer.Serialize(normalized.Blocks, JsonOptions);
        try
        {
            db.DiscussionTextProjections.Add(new DiscussionTextProjection
            {
                RevisionId = revisionId,
                Profile = Profile,
                NormalizedText = normalized.Text,
                BlocksJson = blocksJson,
                Sha256 = normalized.Sha256,
                CreatedAt = clock.GetUtcNow()
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // 并发首次计算：另一请求已写入同一 (revision, profile)，回读即可。
            var winner = await db.DiscussionTextProjections.AsNoTracking().SingleAsync(
                item => item.RevisionId == revisionId && item.Profile == Profile, cancellationToken);
            return new Projection(winner.NormalizedText, DeserializeBlocks(winner.BlocksJson), winner.Sha256);
        }
        return new Projection(normalized.Text, normalized.Blocks, normalized.Sha256);
    }

    /// <summary>创建 / 重新定位时的服务端权威校验：唯一匹配才允许落库。</summary>
    public AnchorValidation ValidateAnchor(AnchorRequest? anchor, Projection projection)
    {
        if (anchor is null || anchor.Kind == "none")
            return AnchorValidation.Ok(null, null, null, null);
        if (anchor.Kind != "text_quote") return AnchorValidation.Fail("anchor_unsupported_kind");
        if (anchor.CoordinateUnit != "unicode-code-point" || anchor.NormalizationProfile != Profile)
            return AnchorValidation.Fail("anchor_mismatch");
        var exact = anchor.Exact ?? string.Empty;
        var prefix = anchor.Prefix ?? string.Empty;
        var suffix = anchor.Suffix ?? string.Empty;
        if (exact.Length == 0 || CodePointLength(exact) > Limits.AnchorExactMaxLength
            || CodePointLength(prefix) > Limits.ContextLength || CodePointLength(suffix) > Limits.ContextLength)
            return AnchorValidation.Fail("comment_body_invalid");
        if (anchor.Start is < 0 || anchor.End is null || anchor.End <= anchor.Start)
            return AnchorValidation.Fail("anchor_mismatch");

        var matches = FindMatches(projection.Text, prefix + exact + suffix);
        if (matches.Count == 0) return AnchorValidation.Fail("anchor_not_found");
        if (matches.Count > 1) return AnchorValidation.Fail("anchor_ambiguous");
        var start = matches[0] + CodePointLength(prefix);
        var end = start + CodePointLength(exact);
        if (Slice(projection.Text, start, end) != exact) return AnchorValidation.Fail("anchor_mismatch");
        if (anchor.Start != start || anchor.End != end) return AnchorValidation.Fail("anchor_mismatch");

        string? blockKey = null;
        string? blockSha = null;
        if (!string.IsNullOrEmpty(anchor.BlockKey))
        {
            var block = projection.Blocks.FirstOrDefault(item => item.Key == anchor.BlockKey);
            if (block is null) return AnchorValidation.Fail("anchor_block_missing");
            if (start < block.Start || end > block.End) return AnchorValidation.Fail("anchor_block_missing");
            blockKey = block.Key;
            blockSha = block.TextSha256;
        }
        return AnchorValidation.Ok(start, end, blockKey, blockSha);
    }

    /// <summary>ADR-0003 A8：只做精确重锚，从精确到保守，不做模糊匹配。</summary>
    public ReanchorResult Reanchor(DiscussionThread thread, Projection current)
    {
        if (thread.AnchorKind == DiscussionAnchorKind.None)
            return new ReanchorResult(DiscussionAnchorState.Unanchored, null, null, null);
        if (thread.NormalizedTextSha256 == current.Sha256 && thread.AnchorStart is { } originalStart)
            return new ReanchorResult(DiscussionAnchorState.Anchored, originalStart,
                thread.AnchorEnd, thread.BlockKey);

        var exact = thread.AnchorExact ?? string.Empty;
        var prefix = thread.AnchorPrefix ?? string.Empty;
        var suffix = thread.AnchorSuffix ?? string.Empty;
        var matches = FindMatches(current.Text, prefix + exact + suffix);
        var exactOnly = false;
        if (matches.Count == 0)
        {
            matches = FindMatches(current.Text, exact);
            exactOnly = true;
        }
        if (matches.Count == 0 || matches.Count > 1)
            return new ReanchorResult(DiscussionAnchorState.Orphaned, null, null, null);

        var start = matches[0] + (exactOnly ? 0 : CodePointLength(prefix));
        var end = start + CodePointLength(exact);
        if (Slice(current.Text, start, end) != exact)
            return new ReanchorResult(DiscussionAnchorState.Orphaned, null, null, null);
        if (exactOnly && Math.Abs(start - (thread.AnchorStart ?? start)) > Limits.ReanchorProximity)
            return new ReanchorResult(DiscussionAnchorState.Orphaned, null, null, null);

        var block = current.Blocks.LastOrDefault(item => item.Start <= start && item.End >= end);
        var state = !exactOnly && start == thread.AnchorStart && block?.Key == thread.BlockKey
            ? DiscussionAnchorState.Anchored : DiscussionAnchorState.Moved;
        return new ReanchorResult(state, start, end, block?.Key);
    }

    /// <summary>
    /// 服务端与预览注入共用的块选择规则：最内层块、且归一化后文本非空。
    /// 两边必须用同一方法，否则前端回溯的 blockKey 与投影偏移不一致。
    /// </summary>
    public static IElement[] SelectBlocks(IElement root) =>
        root.QuerySelectorAll(BlockSelector)
            .Where(element => element.QuerySelectorAll(BlockSelector).Length == 0)
            .Where(element =>
            {
                var fragment = new StringBuilder();
                AppendText(element, fragment, isRoot: true);
                return NormalizeFragment(fragment.ToString()).Length > 0;
            })
            .ToArray();

    public static int CodePointLength(string value) => CodePointLength(value.AsSpan());

    public static int CodePointLength(ReadOnlySpan<char> value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes()) count++;
        return count;
    }

    public static string Slice(string value, int start, int end)
    {
        var result = new StringBuilder();
        var index = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (index >= start && index < end) result.Append(rune.ToString());
            index++;
        }
        return result.ToString();
    }

    public static List<int> FindMatches(string haystack, string needle)
    {
        var result = new List<int>();
        if (needle.Length == 0) return result;
        var offset = 0;
        while (offset <= haystack.Length - needle.Length)
        {
            var found = haystack.IndexOf(needle, offset, StringComparison.Ordinal);
            if (found < 0) break;
            result.Add(CodePointLength(haystack.AsSpan(0, found)));
            offset = found + needle.Length;
        }
        return result;
    }

    private static List<NormalizedBlock> DeserializeBlocks(string json) =>
        JsonSerializer.Deserialize<List<NormalizedBlock>>(json, JsonOptions) ?? [];

    private static void AppendText(INode node, StringBuilder builder, bool isRoot = false)
    {
        if (!isRoot && node is IElement element
            && (element.ClassList.Any(item => item.StartsWith("knowledge-", StringComparison.Ordinal))
                || element.ClassList.Contains("math")))
            return;
        if (node.NodeType == NodeType.Text)
        {
            builder.Append(node.TextContent);
            return;
        }
        foreach (var child in node.ChildNodes) AppendText(child, builder);
    }

    public static string NormalizeFragment(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC);
        var result = new StringBuilder();
        var pendingSpace = false;
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (result.Length > 0) pendingSpace = true;
            }
            else
            {
                if (pendingSpace) result.Append(' ');
                pendingSpace = false;
                result.Append(rune.ToString());
            }
        }
        return result.ToString();
    }
}

public sealed record AnchorValidation(
    bool IsValid, string? Error, int? Start, int? End, string? BlockKey, string? BlockTextSha256)
{
    public static AnchorValidation Ok(int? start, int? end, string? blockKey, string? blockSha) =>
        new(true, null, start, end, blockKey, blockSha);
    public static AnchorValidation Fail(string error) => new(false, error, null, null, null, null);
}

public sealed record AnchorRequest(
    string Kind, string? Exact, string? Prefix, string? Suffix,
    int? Start, int? End, string? BlockKey,
    string CoordinateUnit, string NormalizationProfile);
