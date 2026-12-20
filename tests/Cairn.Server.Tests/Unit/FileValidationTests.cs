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
    public void RejectsHtmlDisguisedAsImageAndInvalidUtf8()
    {
        Assert.Null(FileContentValidator.Validate("picture.png", "image/png", "<script>"u8));
        Assert.Null(FileContentValidator.Validate("guide.md", "text/markdown", new byte[] { 0xff }));
        Assert.Equal(FileNodeKind.Markdown,
            FileContentValidator.Validate("guide.md", "text/markdown", Encoding.UTF8.GetBytes("# 标题"))!.Value.Kind);
    }
}
