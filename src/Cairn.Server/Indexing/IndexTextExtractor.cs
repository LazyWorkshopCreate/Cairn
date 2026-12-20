using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Cairn.Server.Files;
using Markdig;

namespace Cairn.Server.Indexing;

public static partial class IndexTextExtractor
{
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions().Build();

    public static async Task<string> ExtractAsync(string source, FileNodeKind kind)
    {
        var html = kind == FileNodeKind.Markdown ? Markdown.ToHtml(source, MarkdownPipeline) : source;
        var document = await new HtmlParser().ParseDocumentAsync(html);
        foreach (var excluded in document.QuerySelectorAll("script,style,noscript,template,svg"))
            excluded.Remove();
        var fragments = new List<string>();
        if (document.Body is not null) CollectText(document.Body, fragments);
        var text = Whitespace().Replace(string.Join(' ', fragments), " ").Trim();
        const int maxProjectionChars = 20_000;
        if (text.Length <= maxProjectionChars) return text;
        var end = char.IsHighSurrogate(text[maxProjectionChars - 1]) ? maxProjectionChars - 1 : maxProjectionChars;
        return text[..end];
    }

    private static void CollectText(INode node, List<string> fragments)
    {
        if (node.NodeType == NodeType.Text && !string.IsNullOrWhiteSpace(node.TextContent))
        {
            fragments.Add(node.TextContent);
            return;
        }
        foreach (var child in node.ChildNodes) CollectText(child, fragments);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
