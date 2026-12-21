using Cairn.Server.Files;

namespace Cairn.Server.Indexing;

public static class IndexTextExtractor
{
    public static Task<string> ExtractAsync(string source, FileNodeKind kind) =>
        Task.FromResult(MarkdownHtmlParser.TruncateSurrogateSafe(
            MarkdownHtmlParser.ExtractFullText(source, kind),
            MarkdownHtmlParser.ExtractedTextMaxChars));
}
