using AngleSharp.Html.Parser;
using Cairn.Server.Discussions;
using Cairn.Server.Files;

namespace Cairn.Server.Tests;

/// <summary>
/// CA-11/12/14：预览块标识注入与服务端归一化投影的一致性 fixture。
/// 两侧共用 NormalizedTextService.SelectBlocks，防止前端回溯的 blockKey 与坐标漂移。
/// </summary>
[Trait("Category", "Unit")]
public sealed class DiscussionAnchorParityTests
{
    private static async Task<string> Content(string source, FileNodeKind kind = FileNodeKind.Markdown) =>
        await PreviewHtmlBuilder.RenderContentAsync(source, kind, ["guide.md"], Guid.NewGuid(),
            _ => Task.FromResult(false));

    private static string[] BlockKeys(string contentHtml) =>
        new HtmlParser().ParseDocument(contentHtml).QuerySelectorAll("[data-kb-block]")
            .Select(element => element.GetAttribute("data-kb-block") ?? string.Empty).ToArray();

    [Fact]
    public async Task InjectedBlockKeysMatchNormalizedProjection()
    {
        var source = "# 标题\n\n第一段包含 甲😀乙。\n\n- 列表项一\n- 列表项二\n\n" +
                     "| 列 | 值 |\n| --- | --- |\n| A | B |\n";
        var content = await Content(source);
        var keys = BlockKeys(content);
        var normalized = NormalizedTextService.Normalize(content);

        Assert.NotEmpty(keys);
        Assert.Equal(normalized.Blocks.Select(block => block.Key), keys);
        Assert.All(keys, key => Assert.Matches("^b[0-9]+$", key));
        Assert.Contains("甲😀乙", normalized.Text);
    }

    [Fact]
    public async Task SourceSuppliedBlockKeysAreStrippedThenRewritten()
    {
        var content = await Content(
            "<p data-kb-block=\"evil\">第一段</p><p data-kb-block=\"evil2\">第二段</p>",
            FileNodeKind.Html);
        var keys = BlockKeys(content);
        Assert.Equal(new[] { "b0", "b1" }, keys);
        Assert.DoesNotContain("evil", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SharedPageHeaderIsNotPartOfAnchorText()
    {
        var full = await PreviewHtmlBuilder.RenderAsync("# 正文段落", FileNodeKind.Markdown,
            ["guide.md"], Guid.NewGuid(), _ => Task.FromResult(false),
            headerHtml: "<p>分享导航</p>");
        var normalized = NormalizedTextService.Normalize(full);

        Assert.Contains("data-kb-block=\"b0\"", full);
        Assert.Contains("正文段落", normalized.Text);
        Assert.DoesNotContain("分享导航", normalized.Text);
        Assert.Single(normalized.Blocks);
    }

    [Fact]
    public async Task InjectedCardsDoNotCreateAnchorBlocks()
    {
        var content = await Content("# 指南\n\n![失效](missing.png)", FileNodeKind.Markdown);
        var normalized = NormalizedTextService.Normalize(content);
        Assert.Equal(BlockKeys(content).Length, normalized.Blocks.Count);
        Assert.DoesNotContain("资源失效", normalized.Text);
    }

    [Fact]
    public async Task SanitizerStillRemovesScriptsAfterBlockInjection()
    {
        var content = await Content("<p>安全</p><script>alert(1)</script>", FileNodeKind.Html);
        Assert.DoesNotContain("<script", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-kb-block=\"b0\"", content);
    }

    [Fact]
    public async Task SpoofedKnowledgeClassesAndVideoPosterAreStripped()
    {
        var html = "<p class=\"knowledge-fake kb-fake\">第一段</p>" +
                   "<p><a href=\"/v1/admin/secret\" class=\"knowledge-viewer-card\">假卡片</a></p>" +
                   "<video src=\"https://evil.com/v.mp4\" class=\"knowledge-media\" poster=\"https://evil.com/track.png\"></video>";
        var content = await Content(html, FileNodeKind.Html);
        Assert.DoesNotContain("knowledge-fake", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kb-fake", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("knowledge-viewer-card", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("knowledge-media", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("poster=", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/v1/admin/secret", content, StringComparison.OrdinalIgnoreCase);

        var normalized = NormalizedTextService.Normalize(content);
        Assert.Equal("第一段\n假卡片", normalized.Text);
        Assert.Equal(2, normalized.Blocks.Count);
    }

    [Fact]
    public async Task MissingAssetLinkPreservesLabelTextAndMatchesExistingLinkOffsets()
    {
        var source = "[Report](report.pdf)\n\n正文跟随段落";
        var missing = await PreviewHtmlBuilder.RenderContentAsync(
            source, FileNodeKind.Markdown, ["docs", "page.md"], Guid.NewGuid(), _ => Task.FromResult(false));
        var existing = await PreviewHtmlBuilder.RenderContentAsync(
            source, FileNodeKind.Markdown, ["docs", "page.md"], Guid.NewGuid(), _ => Task.FromResult(true));

        var normMissing = NormalizedTextService.Normalize(missing);
        var normExisting = NormalizedTextService.Normalize(existing);

        Assert.Equal(normExisting.Text, normMissing.Text);
        Assert.Equal(normExisting.Blocks.Count, normMissing.Blocks.Count);
        for (var i = 0; i < normExisting.Blocks.Count; i++)
        {
            Assert.Equal(normExisting.Blocks[i].Start, normMissing.Blocks[i].Start);
            Assert.Equal(normExisting.Blocks[i].End, normMissing.Blocks[i].End);
        }
        Assert.Contains("knowledge-asset-missing", missing);
        Assert.Equal("Report\n正文跟随段落", normMissing.Text);
    }

    [Fact]
    public async Task InlineMathDoesNotShiftSurroundingNormalizedTextOffsets()
    {
        var withMath = await Content("计算 $S_{\\text{mem}}(a \\mid x)$ 后的净收益。", FileNodeKind.Markdown);
        var withoutMath = await Content("计算 后的净收益。", FileNodeKind.Markdown);

        var normWith = NormalizedTextService.Normalize(withMath);
        var normWithout = NormalizedTextService.Normalize(withoutMath);

        Assert.Equal("计算 后的净收益。", normWith.Text);
        Assert.Equal(normWithout.Text, normWith.Text);
        Assert.Equal(normWithout.Blocks.Single().TextSha256, normWith.Blocks.Single().TextSha256);
    }
}
