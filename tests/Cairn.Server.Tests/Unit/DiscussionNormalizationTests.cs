using Cairn.Server.Data;
using Cairn.Server.Discussions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Tests;

/// <summary>
/// CA-03/04/11/12：kb-nt-v1 归一化、code point 坐标、唯一匹配校验与四态重锚的纯逻辑断言。
/// 不依赖 PostgreSQL / Docker。
/// </summary>
[Trait("Category", "Unit")]
public sealed class DiscussionNormalizationTests
{
    private const string SimplePreview =
        "<!doctype html><html><body><article class=\"knowledge-preview markdown-body\">" +
        "<p>甲😀乙</p><p>丙丁</p></article></body></html>";

    private static NormalizedTextService CreateService() => new(
        new CairnDbContext(new DbContextOptionsBuilder<CairnDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused").Options),
        null!, null!, Options.Create(new DiscussionOptions()), TimeProvider.System);

    private static Projection From(string html)
    {
        var normalized = NormalizedTextService.Normalize(html);
        return new Projection(normalized.Text, normalized.Blocks, normalized.Sha256);
    }

    private static AnchorRequest Anchor(string exact, string prefix, int start, int end,
        string? blockKey = null) => new("text_quote", exact, prefix, string.Empty,
        start, end, blockKey, "unicode-code-point", NormalizedTextService.Profile);

    [Fact]
    public void Normalize_uses_code_points_and_block_offsets()
    {
        var normalized = NormalizedTextService.Normalize(SimplePreview);
        Assert.Equal("甲😀乙\n丙丁", normalized.Text);
        Assert.Equal(6, NormalizedTextService.CodePointLength(normalized.Text));
        Assert.Equal(2, normalized.Blocks.Count);
        Assert.Equal("b0", normalized.Blocks[0].Key);
        Assert.Equal(0, normalized.Blocks[0].Start);
        Assert.Equal(3, normalized.Blocks[0].End);
        Assert.Equal("b1", normalized.Blocks[1].Key);
        Assert.Equal(4, normalized.Blocks[1].Start);
        Assert.Equal(6, normalized.Blocks[1].End);
        Assert.Equal("😀", NormalizedTextService.Slice(normalized.Text, 1, 2));
    }

    [Fact]
    public void Normalize_folds_crlf_nfc_and_whitespace_but_keeps_block_separator()
    {
        var html = "<article class=\"knowledge-preview\"><p>  A\r\n  B  </p><p>C</p></article>";
        var normalized = NormalizedTextService.Normalize(html);
        Assert.Equal("A B\nC", normalized.Text);
    }

    [Fact]
    public void Normalize_skips_injected_asset_cards_and_nested_blocks()
    {
        var html = "<article class=\"knowledge-preview\"><ul><li>正文</li></ul>" +
                   "<span class=\"knowledge-asset-card\">[资源失效] 不应计入</span></article>";
        var normalized = NormalizedTextService.Normalize(html);
        Assert.Equal("正文", normalized.Text);
        Assert.Single(normalized.Blocks);
    }

    [Fact]
    public void FindMatches_reports_every_occurrence_in_code_points()
    {
        Assert.Equal(new[] { 0, 3 }, NormalizedTextService.FindMatches("abcabc", "abc"));
        Assert.Equal(new[] { 1 }, NormalizedTextService.FindMatches("甲😀乙", "😀"));
    }

    [Fact]
    public void ValidateAnchor_accepts_unique_match_and_rejects_utf16_offsets()
    {
        var service = CreateService();
        var projection = From(SimplePreview);
        Assert.True(service.ValidateAnchor(Anchor("😀乙", "甲", 1, 3), projection).IsValid);
        var utf16 = service.ValidateAnchor(Anchor("😀乙", "甲", 2, 4), projection);
        Assert.False(utf16.IsValid);
        Assert.Equal("anchor_mismatch", utf16.Error);
    }

    [Fact]
    public void ValidateAnchor_rejects_missing_ambiguous_and_unsupported_kinds()
    {
        var service = CreateService();
        var repeated = From("<article class=\"knowledge-preview\"><p>重复 重复</p></article>");
        Assert.Equal("anchor_not_found",
            service.ValidateAnchor(Anchor("不存在", "", 0, 3), repeated).Error);
        Assert.Equal("anchor_ambiguous",
            service.ValidateAnchor(Anchor("重复", "", 0, 2), repeated).Error);
        var unsupported = new AnchorRequest("image_region", null, null, null, null, null, null,
            "unicode-code-point", NormalizedTextService.Profile);
        Assert.Equal("anchor_unsupported_kind",
            service.ValidateAnchor(unsupported, repeated).Error);
        var wrongProfile = new AnchorRequest("text_quote", "重复", "", "", 0, 2, null,
            "unicode-code-point", "other-profile");
        Assert.Equal("anchor_mismatch", service.ValidateAnchor(wrongProfile, repeated).Error);
    }

    [Fact]
    public void ValidateAnchor_rejects_unknown_or_mismatched_block()
    {
        var service = CreateService();
        var projection = From(SimplePreview);
        Assert.Equal("anchor_block_missing",
            service.ValidateAnchor(Anchor("😀乙", "甲", 1, 3, "b999"), projection).Error);
        Assert.True(service.ValidateAnchor(Anchor("😀乙", "甲", 1, 3, "b0"), projection).IsValid);
    }

    [Fact]
    public void Reanchor_uses_fast_path_then_moved_then_orphaned()
    {
        var service = CreateService();
        var original = From(SimplePreview);
        var thread = new DiscussionThread
        {
            AnchorKind = DiscussionAnchorKind.TextQuote,
            AnchorExact = "😀乙", AnchorPrefix = "甲", AnchorSuffix = string.Empty,
            AnchorStart = 1, AnchorEnd = 3, BlockKey = "b0",
            NormalizedTextSha256 = original.Sha256,
            AnchorState = DiscussionAnchorState.Anchored
        };
        Assert.Equal(DiscussionAnchorState.Anchored, service.Reanchor(thread, original).State);

        var shifted = From("<article class=\"knowledge-preview\"><p>引言</p><p>甲😀乙</p></article>");
        var moved = service.Reanchor(thread, shifted);
        Assert.Equal(DiscussionAnchorState.Moved, moved.State);
        Assert.Equal(4, moved.Start);
        Assert.Equal(6, moved.End);

        var removed = From("<article class=\"knowledge-preview\"><p>完全改写</p></article>");
        Assert.Equal(DiscussionAnchorState.Orphaned, service.Reanchor(thread, removed).State);

        thread.AnchorKind = DiscussionAnchorKind.None;
        Assert.Equal(DiscussionAnchorState.Unanchored, service.Reanchor(thread, removed).State);
    }

    [Fact]
    public void DiscussionOptions_defaults_are_bounded()
    {
        var options = new DiscussionOptions();
        options.Validate();
        Assert.True(options.BodyMaxLength > 0);
        Assert.True(options.ListPageSizeMax >= options.ListPageSize);
        Assert.True(options.AnchorBatch > 0);
    }
}
