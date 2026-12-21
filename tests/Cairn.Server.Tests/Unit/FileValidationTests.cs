using System.Text;
using Cairn.Server.Files;

namespace Cairn.Server.Tests;

[Trait("Category", "Unit")]
public sealed class FileValidationTests
{
    [Theory]
    [InlineData("../secret.md")]
    [InlineData("/absolute.md")]
    [InlineData("folder\\secret.md")]
    [InlineData("folder/%2e%2e/secret.md")]
    [InlineData("folder//secret.md")]
    [InlineData("folder /secret.md")]
    public void RejectsAmbiguousOrEscapingPaths(string path) => Assert.Null(FilePath.Parse(path));

    [Fact]
    public void AllowsDepth63AndLiteralPercentWhileRejectingPercentEncoding()
    {
        var depth63 = Enumerable.Range(1, 63).Select(i => $"d{i}").ToArray();
        Assert.Equal(depth63, FilePath.Parse(string.Join('/', depth63)));
        Assert.Null(FilePath.Parse(string.Join('/', Enumerable.Range(1, 64).Select(i => $"d{i}"))));
        var percent = FilePath.Parse("Q1 100%.md");
        Assert.NotNull(percent);
        Assert.Equal(["Q1 100%.md"], percent);
        var encodedSegment = FilePath.ParseSegments(["Q1 %2e%2e.md"]);
        Assert.NotNull(encodedSegment);
        Assert.Equal(["Q1 %2e%2e.md"], encodedSegment);
        Assert.Null(FilePath.Parse("folder/%2E%2E/secret.md"));
        Assert.Null(FilePath.Parse("folder/%20name.md"));
    }

    [Fact]
    public void RejectsHtmlDisguisedAsImageAndInvalidUtf8()
    {
        Assert.Null(FileContentValidator.Validate("picture.png", "image/png", "<script>"u8));
        Assert.Null(FileContentValidator.Validate("guide.md", "text/markdown", new byte[] { 0xff }));
        Assert.Equal(FileNodeKind.Markdown,
            FileContentValidator.Validate("guide.md", "text/markdown", Encoding.UTF8.GetBytes("# 标题"))!.Value.Kind);
    }
}
