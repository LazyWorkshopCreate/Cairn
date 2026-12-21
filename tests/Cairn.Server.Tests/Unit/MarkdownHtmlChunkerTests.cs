using System.Text;
using Cairn.Server.Files;
using Cairn.Server.Indexing;

namespace Cairn.Server.Tests;

[Trait("Category", "Unit")]
public sealed class MarkdownHtmlChunkerTests
{
    [Fact]
    public void MarkdownHeadingsBecomeBreadcrumbsAndHtmlDropsHiddenElements()
    {
        var markdown = """
            # 架构设计

            总览段落说明模块边界。

            ## 权限模型

            细则段落说明授权。

            ### 角色

            成员段落说明职责。
            """;
        var chunks = MarkdownHtmlChunker.Chunk(markdown, FileNodeKind.Markdown);
        Assert.Contains(chunks, chunk => chunk.HeadingPath == "架构设计" && chunk.ContentText.Contains("总览段落", StringComparison.Ordinal));
        Assert.Contains(chunks, chunk => chunk.HeadingPath == "架构设计 > 权限模型" && chunk.ContentText.Contains("细则段落", StringComparison.Ordinal));
        Assert.Contains(chunks, chunk => chunk.HeadingPath == "架构设计 > 权限模型 > 角色" && chunk.ContentText.Contains("成员段落", StringComparison.Ordinal));

        var html = """
            <h1>可见标题</h1>
            <script>SECRET_SCRIPT_TOKEN</script>
            <style>SECRET_STYLE_TOKEN</style>
            <noscript>SECRET_NOSCRIPT_TOKEN</noscript>
            <template>SECRET_TEMPLATE_TOKEN</template>
            <svg><text>SECRET_SVG_TOKEN</text></svg>
            <p>可见正文</p>
            """;
        var htmlChunks = MarkdownHtmlChunker.Chunk(html, FileNodeKind.Html);
        var visible = string.Join('\n', htmlChunks.Select(chunk => chunk.HeadingPath + "\n" + chunk.ContentText));
        Assert.Contains("可见标题", visible, StringComparison.Ordinal);
        Assert.Contains("可见正文", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_", visible, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsStayInsideTheSizeBandWithSurrogateSafeOverlap()
    {
        var body = string.Join(' ', Enumerable.Range(0, 900).Select(index => $"w{index:0000}"));
        var chunks = MarkdownHtmlChunker.Chunk("# 篇幅\n\n" + body, FileNodeKind.Markdown);
        Assert.True(chunks.Count >= 3);
        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.InRange(chunks[i].ContentText.Length, i == chunks.Count - 1 ? 1 : MarkdownHtmlChunker.MinChars, MarkdownHtmlChunker.MaxChars);
            Assert.True(IsSurrogateSafe(chunks[i].ContentText));
            Assert.True(IsSurrogateSafe(chunks[i].HeadingPath));
            Assert.Equal(Encoding.UTF8.GetByteCount(chunks[i].ContentText), chunks[i].ByteLength);
            Assert.Equal(MarkdownHtmlChunker.Hash(chunks[i].HeadingPath, chunks[i].ContentText), chunks[i].ContentSha256);
            if (i == 0) continue;
            Assert.InRange(SharedOverlap(chunks[i - 1].ContentText, chunks[i].ContentText), 50, 80);
        }
    }

    [Fact]
    public void EmojiAtTheCutStaysPairedAndLongDocumentsKeepTheirTail()
    {
        var emoji = "\U0001F600";
        var around = new string('a', 639) + emoji + new string('b', 900);
        var split = MarkdownHtmlChunker.Chunk("# 边界\n\n" + around, FileNodeKind.Markdown);
        Assert.Contains(split, chunk => chunk.ContentText.Contains(emoji, StringComparison.Ordinal));
        Assert.All(split, chunk => Assert.True(IsSurrogateSafe(chunk.ContentText)));

        var tail = "TAIL_MARKER_ZXQ";
        var longBody = new string('文', 26_000) + tail;
        var indexed = MarkdownHtmlChunker.Chunk("# 长文\n\n" + longBody, FileNodeKind.Markdown);
        Assert.Contains(indexed, chunk => chunk.ContentText.Contains(tail, StringComparison.Ordinal));
        Assert.All(indexed, chunk => Assert.True(chunk.ContentText.Length <= MarkdownHtmlChunker.MaxChars));
        Assert.InRange(indexed.Count, 2, MarkdownHtmlChunker.MaxChunks - 1);

        var huge = string.Join("\n\n", Enumerable.Range(0, 4_000).Select(index => new string('段', 120) + index.ToString()));
        var capped = MarkdownHtmlChunker.Chunk("# 超限\n\n" + huge, FileNodeKind.Markdown);
        Assert.Equal(MarkdownHtmlChunker.MaxChunks, capped.Count);
        Assert.Equal(Enumerable.Range(0, MarkdownHtmlChunker.MaxChunks), capped.Select(chunk => chunk.Index));
        Assert.EndsWith("3999", capped[^1].ContentText, StringComparison.Ordinal);
        Assert.InRange(capped[^1].ContentText.Length, 1, MarkdownHtmlChunker.MaxChars);
        Assert.True(IsSurrogateSafe(capped[^1].ContentText));
    }

    [Fact]
    public void HeadingPathTruncationDoesNotSplitASurrogate()
    {
        var emoji = "\U0001F600";
        var heading = new string('标', 511) + emoji + new string('尾', 20);
        var chunks = MarkdownHtmlChunker.Chunk("# " + heading + "\n\n正文", FileNodeKind.Markdown);
        var chunk = Assert.Single(chunks);
        Assert.True(chunk.HeadingPath.Length <= MarkdownHtmlChunker.MaxHeadingChars);
        Assert.True(IsSurrogateSafe(chunk.HeadingPath));
        Assert.DoesNotContain(emoji, chunk.HeadingPath, StringComparison.Ordinal);
        Assert.Contains("正文", chunk.ContentText, StringComparison.Ordinal);
    }

    [Fact]
    public void StandaloneFinalHeadingIsSearchableAfterTheChunkLimit()
    {
        var document = string.Concat(Enumerable.Range(0, MarkdownHtmlChunker.MaxChunks)
            .Select(index => $"## Entry {index}\n\nWoodland observations.\n\n")) + "## LastHeadingMarker";
        var chunks = MarkdownHtmlChunker.Chunk(document, FileNodeKind.Markdown);
        Assert.Equal(MarkdownHtmlChunker.MaxChunks, chunks.Count);
        Assert.Equal("LastHeadingMarker", chunks[^1].ContentText);
        Assert.Equal("LastHeadingMarker", chunks[^1].HeadingPath);
    }

    [Fact]
    public void ListItemPreservesInlineDomOrderAndFlushesNestedBlocks()
    {
        var markdown = """
            # 命令清单

            - 使用 `git status` 检查 **当前变更** 并查看 [发布说明](https://example.test) 后提交
            - 外层条目含 `alpha` 标记
              - 嵌套子项含 **beta** 与 `gamma`
            """;
        var chunks = MarkdownHtmlChunker.Chunk(markdown, FileNodeKind.Markdown);
        var chunk = Assert.Single(chunks);
        Assert.Contains("使用 git status 检查 当前变更 并查看 发布说明 后提交", chunk.ContentText, StringComparison.Ordinal);
        Assert.Contains("外层条目含 alpha 标记\n嵌套子项含 beta 与 gamma", chunk.ContentText, StringComparison.Ordinal);

        var html = """
            <ul>
              <li>Prefix <code>code-one</code> middle <strong>bold-two</strong><br>tail<ul><li>Sub <em>inner</em></li></ul>after <span>end</span></li>
            </ul>
            """;
        var htmlChunk = Assert.Single(MarkdownHtmlChunker.Chunk(html, FileNodeKind.Html));
        Assert.Contains("Prefix code-one middle bold-two tail\nSub inner\nafter end", htmlChunk.ContentText, StringComparison.Ordinal);
    }

    [Fact]
    public void ChineseTextBreaksAtSentenceAndClausePunctuationInsteadOfHardCutting640()
    {
        // Primary sentence boundary (。！？；) inside [400, 640] without any whitespace.
        var sentence = new string('甲', 52) + "。";
        var chineseArticle = string.Concat(Enumerable.Repeat(sentence, 25)); // 25 * 53 = 1325 chars, zero spaces
        var chunks = MarkdownHtmlChunker.Chunk("# 中文断句\n\n" + chineseArticle, FileNodeKind.Markdown);
        Assert.True(chunks.Count >= 2);
        Assert.EndsWith("。", chunks[0].ContentText, StringComparison.Ordinal);
        Assert.NotEqual(640, chunks[0].ContentText.Length);
        Assert.InRange(chunks[0].ContentText.Length, MarkdownHtmlChunker.MinChars, MarkdownHtmlChunker.MaxChars);

        // Secondary clause boundary (，、) when no primary sentence punctuation or whitespace exists in [400, 640].
        var clause = new string('乙', 52) + "，";
        var chineseClauses = string.Concat(Enumerable.Repeat(clause, 25)); // 1325 chars, only commas
        var clauseChunks = MarkdownHtmlChunker.Chunk("# 分句回退\n\n" + chineseClauses, FileNodeKind.Markdown);
        Assert.True(clauseChunks.Count >= 2);
        Assert.EndsWith("，", clauseChunks[0].ContentText, StringComparison.Ordinal);
        Assert.NotEqual(640, clauseChunks[0].ContentText.Length);
        Assert.InRange(clauseChunks[0].ContentText.Length, MarkdownHtmlChunker.MinChars, MarkdownHtmlChunker.MaxChars);
    }

    [Fact]
    public void NonFinalChunksStayAboveMinCharsAfterTrimmingLeadingWhitespace()
    {
        var firstParagraph = new string('甲', 536) + " " + new string('乙', 62) + "。" + new string('丙', 336);
        var secondParagraph = string.Concat(Enumerable.Repeat(new string('丁', 60) + "。", 12));
        var markdown = "# 边界修剪\n\n" + firstParagraph + "\n\n" + secondParagraph;
        var chunks = MarkdownHtmlChunker.Chunk(markdown, FileNodeKind.Markdown);
        Assert.True(chunks.Count >= 2);
        for (var i = 0; i < chunks.Count - 1; i++)
        {
            Assert.InRange(chunks[i].ContentText.Length, MarkdownHtmlChunker.MinChars, MarkdownHtmlChunker.MaxChars);
            Assert.Equal(chunks[i].ContentText, chunks[i].ContentText.Trim());
        }
        Assert.InRange(chunks[^1].ContentText.Length, 1, MarkdownHtmlChunker.MaxChars);
    }

    private static int SharedOverlap(string previous, string next)
    {
        var limit = Math.Min(previous.Length, next.Length);
        for (var length = limit; length > 0; length--)
            if (next.StartsWith(previous[^length..], StringComparison.Ordinal)) return length;
        return 0;
    }

    private static bool IsSurrogateSafe(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(value[i])) return false;
        }
        return true;
    }
}
