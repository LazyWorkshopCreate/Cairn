using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Cairn.Server.Files;
using Markdig;

namespace Cairn.Server.Indexing;

public sealed record ParsedMarkdownHtmlDocument(
    string FullText,
    string ExtractedText,
    string FullContentHash,
    IReadOnlyList<MarkdownHtmlChunker.TextChunk> Chunks)
{
    public static readonly ParsedMarkdownHtmlDocument Empty = new(
        string.Empty,
        string.Empty,
        MarkdownHtmlParser.ComputeFullContentHash(string.Empty),
        Array.Empty<MarkdownHtmlChunker.TextChunk>());
}

/// <summary>
/// Single-pass Markdown/HTML parser that runs Markdig + AngleSharp once to simultaneously produce
/// full normalized plain text, 20k excerpt, full-content SHA-256 hash, and search chunks.
/// </summary>
public static partial class MarkdownHtmlParser
{
    public const int ExtractedTextMaxChars = 20_000;

    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions().Build();

    private static readonly HashSet<string> ChunkLeaves = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "pre", "blockquote", "td", "th", "figcaption", "dt", "dd"
    };

    private static readonly HashSet<string> NestedBlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "ul", "ol", "p", "pre", "blockquote", "div", "table", "section", "article",
        "h1", "h2", "h3", "h4", "h5", "h6"
    };

    public static string ComputeFullContentHash(string? fullText) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullText ?? string.Empty))).ToLowerInvariant();

    public static string ExtractFullText(string? source, FileNodeKind kind)
    {
        if (string.IsNullOrWhiteSpace(source) || kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            return string.Empty;

        var html = kind == FileNodeKind.Markdown ? Markdown.ToHtml(source, MarkdownPipeline) : source;
        var document = new HtmlParser().ParseDocument(html);
        foreach (var excluded in document.QuerySelectorAll("script,style,noscript,template,svg").ToArray())
            excluded.Remove();

        if (document.Body is null)
            return string.Empty;

        var textFragments = new List<string>();
        CollectText(document.Body, textFragments);
        return Whitespace().Replace(string.Join(' ', textFragments), " ").Trim();
    }

    public static ParsedMarkdownHtmlDocument Parse(string? source, FileNodeKind kind)
    {
        if (string.IsNullOrWhiteSpace(source) || kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            return ParsedMarkdownHtmlDocument.Empty;

        var html = kind == FileNodeKind.Markdown ? Markdown.ToHtml(source, MarkdownPipeline) : source;
        var document = new HtmlParser().ParseDocument(html);
        foreach (var excluded in document.QuerySelectorAll("script,style,noscript,template,svg").ToArray())
            excluded.Remove();

        if (document.Body is null)
            return ParsedMarkdownHtmlDocument.Empty;

        var textFragments = new List<string>();
        CollectText(document.Body, textFragments);
        var fullText = Whitespace().Replace(string.Join(' ', textFragments), " ").Trim();
        var extractedText = TruncateSurrogateSafe(fullText, ExtractedTextMaxChars);
        var fullContentHash = ComputeFullContentHash(fullText);

        var blocks = new List<(string Heading, string Text)>();
        WalkForChunks(document.Body, new string?[6], blocks);
        var chunks = PackChunks(blocks);

        return new ParsedMarkdownHtmlDocument(
            fullText,
            extractedText,
            fullContentHash,
            chunks);
    }

    private static void CollectText(INode node, List<string> fragments)
    {
        if (node.NodeType == NodeType.Text && !string.IsNullOrWhiteSpace(node.TextContent))
        {
            fragments.Add(node.TextContent);
            return;
        }
        foreach (var child in node.ChildNodes)
            CollectText(child, fragments);
    }

    private static void WalkForChunks(IElement element, string?[] stack, List<(string Heading, string Text)> blocks)
    {
        foreach (var child in element.ChildNodes)
        {
            if (child is IText text)
            {
                AddBlock(blocks, stack, text.Text);
                continue;
            }
            if (child is not IElement node)
                continue;

            var name = node.LocalName;
            if (name is "script" or "style" or "noscript" or "template" or "svg")
                continue;

            if (name.Length == 2 && name[0] is 'h' or 'H' && name[1] is >= '1' and <= '6')
            {
                var level = name[1] - '1';
                var headingText = Collapse(node.TextContent);
                stack[level] = headingText;
                for (var deeper = level + 1; deeper < stack.Length; deeper++)
                    stack[deeper] = null;
                AddBlock(blocks, stack, headingText);
                continue;
            }

            if (ChunkLeaves.Contains(name))
            {
                AddBlock(blocks, stack, node.TextContent);
                continue;
            }

            if (name.Equals("li", StringComparison.OrdinalIgnoreCase))
            {
                CollectListItemBlocks(node, stack, blocks);
                continue;
            }

            WalkForChunks(node, stack, blocks);
        }
    }

    private static void CollectListItemBlocks(IElement listItem, string?[] stack, List<(string Heading, string Text)> blocks)
    {
        var inlineBuffer = new StringBuilder();

        void FlushInline()
        {
            if (inlineBuffer.Length == 0) return;
            AddBlock(blocks, stack, inlineBuffer.ToString());
            inlineBuffer.Clear();
        }

        foreach (var child in listItem.ChildNodes)
        {
            if (child is IText text)
            {
                inlineBuffer.Append(text.Text);
                continue;
            }
            if (child is not IElement node)
                continue;
            var name = node.LocalName;
            if (name is "script" or "style" or "noscript" or "template" or "svg")
                continue;
            if (NestedBlockTags.Contains(name))
            {
                FlushInline();
                WalkForChunks(node, stack, blocks);
            }
            else
            {
                inlineBuffer.Append(node.TextContent);
            }
        }

        FlushInline();
    }

    private static void AddBlock(List<(string Heading, string Text)> blocks, string?[] stack, string? raw)
    {
        var text = Collapse(raw);
        if (text.Length > 0)
            blocks.Add((FormatHeading(stack), text));
    }

    private static string FormatHeading(string?[] stack)
    {
        var path = string.Join(" > ", stack.Where(part => !string.IsNullOrEmpty(part)));
        return TruncateSurrogateSafe(path, MarkdownHtmlChunker.MaxHeadingChars);
    }

    private static List<MarkdownHtmlChunker.TextChunk> PackChunks(List<(string Heading, string Text)> blocks)
    {
        var chunks = new List<MarkdownHtmlChunker.TextChunk>();
        for (var start = 0; start < blocks.Count;)
        {
            var heading = blocks[start].Heading;
            var end = start + 1;
            while (end < blocks.Count && blocks[end].Heading == heading)
                end++;
            var body = string.Join('\n', blocks.Skip(start).Take(end - start).Select(block => block.Text));
            foreach (var part in Window(body))
            {
                if (chunks.Count == MarkdownHtmlChunker.MaxChunks)
                {
                    // Keep a bounded terminal window even if earlier sections exhaust the budget.
                    var last = blocks.Count - 1;
                    while (last > 0 && blocks[last - 1].Heading == blocks[^1].Heading)
                        last--;
                    var tail = last == start
                        ? body
                        : string.Join('\n', blocks.Skip(last).Select(block => block.Text));
                    var offset = AlignSurrogate(tail, Math.Max(0, tail.Length - MarkdownHtmlChunker.MaxChars));
                    var tailContent = tail[offset..].Trim();
                    var tailHeading = blocks[^1].Heading;
                    chunks[^1] = new MarkdownHtmlChunker.TextChunk(
                        MarkdownHtmlChunker.MaxChunks - 1,
                        tailHeading,
                        tailContent,
                        MarkdownHtmlChunker.Hash(tailHeading, tailContent),
                        Encoding.UTF8.GetByteCount(tailContent));
                    return chunks;
                }
                var content = part.Trim();
                chunks.Add(new MarkdownHtmlChunker.TextChunk(
                    chunks.Count,
                    heading,
                    content,
                    MarkdownHtmlChunker.Hash(heading, content),
                    Encoding.UTF8.GetByteCount(content)));
            }
            start = end;
        }
        return chunks;
    }

    private static List<string> Window(string text)
    {
        var parts = new List<string>();
        if (text.Length == 0)
            return parts;
        var start = 0;
        while (start < text.Length)
        {
            var tail = text.Length - start;
            if (tail <= MarkdownHtmlChunker.MaxChars)
            {
                parts.Add(text[start..]);
                break;
            }
            var preferred = Math.Min(start + 640, start + MarkdownHtmlChunker.MaxChars);
            var min = start + MarkdownHtmlChunker.MinChars;
            var cut = FindCutPoint(text, start, min, preferred);
            cut = Fit(text, start, cut);
            if (cut <= start)
                cut = Math.Min(start + MarkdownHtmlChunker.MinChars, text.Length);
            parts.Add(text[start..cut]);
            if (cut >= text.Length)
                break;
            var next = AlignSurrogate(text, Math.Max(start + 1, cut - MarkdownHtmlChunker.OverlapChars));
            if (next <= start || next >= text.Length)
                next = Math.Min(cut, text.Length - 1);
            if (next <= start)
                break;
            start = next;
        }
        return parts;
    }

    private static int FindCutPoint(string text, int start, int min, int preferred)
    {
        var probeStart = Math.Min(preferred, text.Length - 1);
        var clauseFallback = -1;
        for (var probe = probeStart; probe >= min; probe--)
        {
            var ch = text[probe];
            if (char.IsWhiteSpace(ch))
                return probe;
            if (ch is '。' or '！' or '？' or '；' or '.' or '!' or '?' or ';')
                return probe + 1;
            if (clauseFallback < 0 && ch is '，' or '、' or ',')
                clauseFallback = probe + 1;
        }
        return clauseFallback > start ? clauseFallback : preferred;
    }

    private static int Fit(string text, int start, int cut)
    {
        var min = Math.Min(start + MarkdownHtmlChunker.MinChars, text.Length);
        var max = Math.Min(start + MarkdownHtmlChunker.MaxChars, text.Length);
        if (cut < min) cut = min;
        if (cut > max) cut = max;
        if (cut > start && cut <= text.Length && char.IsHighSurrogate(text[cut - 1]))
        {
            if (cut < text.Length && cut + 1 <= max) cut++;
            else if (cut - 1 >= min) cut--;
        }
        return Math.Clamp(cut, start + 1, text.Length);
    }

    private static int AlignSurrogate(string text, int index)
    {
        if ((uint)index >= (uint)text.Length) return index;
        if (char.IsLowSurrogate(text[index]) && index + 1 <= text.Length) return index + 1;
        return index;
    }

    internal static string TruncateSurrogateSafe(string value, int max)
    {
        if (value.Length <= max) return value;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
        return cut <= 0 ? string.Empty : value[..cut];
    }

    private static string Collapse(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : Whitespace().Replace(raw, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
