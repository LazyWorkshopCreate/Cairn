using Cairn.Server.Files;
using Cairn.Server.Indexing;

namespace Cairn.Server.Tests;

[Trait("Category", "Unit")]
public sealed class IndexTextExtractorTests
{
    [Fact]
    public async Task IgnoresHtmlScriptsAndMarkdownRawHtml()
    {
        var html = await IndexTextExtractor.ExtractAsync(
            "<h1>公开标题</h1><script>secret()</script><style>.x{}</style><p>正文</p>",
            FileNodeKind.Html);
        Assert.Equal("公开标题 正文", html);

        var markdown = await IndexTextExtractor.ExtractAsync(
            "# 知识标题\n<script>secret()</script>\n正文", FileNodeKind.Markdown);
        Assert.Contains("知识标题", markdown);
        Assert.Contains("正文", markdown);
        Assert.DoesNotContain("secret", markdown);
    }
}
