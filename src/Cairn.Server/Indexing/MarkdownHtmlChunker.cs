using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Cairn.Server.Files;
using Markdig;

namespace Cairn.Server.Indexing;

public static partial class MarkdownHtmlChunker
{
    public const int MinChars = 400;
    public const int MaxChars = 800;
    public const int OverlapChars = 64;
    public const int MaxChunks = 500;
    public const int MaxHeadingChars = 512;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();
    private static readonly HashSet<string> Leaves = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "pre", "blockquote", "td", "th", "figcaption", "dt", "dd"
    };
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "ul", "ol", "li", "p", "pre", "blockquote", "div", "table", "thead", "tbody", "tfoot", "tr", "td", "th",
        "dl", "dt", "dd", "section", "article", "aside", "header", "footer", "nav", "main", "figure", "figcaption",
        "hr", "h1", "h2", "h3", "h4", "h5", "h6"
    };

    public sealed record TextChunk(int Index, string HeadingPath, string ContentText, string ContentSha256, int ByteLength);

    public static string Hash(string headingPath, string contentText) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(headingPath + "\n" + contentText))).ToLowerInvariant();

    public readonly record struct MatchWindow(string Text, int OffsetChars, int MaxChars);

    public static MatchWindow SliceAroundMatch(string? content, string? query, int maxUtf8Bytes)
    {
        if (string.IsNullOrEmpty(content) || maxUtf8Bytes <= 0) return new("", 0, 0);
        var anchor = EarliestMatch(content, query);
        if (anchor < 0) anchor = 0;
        if (char.IsLowSurrogate(content[anchor]) && anchor > 0) anchor--;
        var left = anchor;
        var right = RuneEnd(content, anchor);
        var takeRight = true;
        while (left > 0 || right < content.Length)
        {
            var progressed = false;
            if ((takeRight || left == 0) && right < content.Length)
            {
                var next = RuneEnd(content, right);
                if (Encoding.UTF8.GetByteCount(content.AsSpan(left, next - left)) <= maxUtf8Bytes)
                {
                    right = next;
                    progressed = true;
                }
            }
            if (left > 0)
            {
                var prev = RuneStart(content, left);
                if (Encoding.UTF8.GetByteCount(content.AsSpan(prev, right - prev)) <= maxUtf8Bytes)
                {
                    left = prev;
                    progressed = true;
                }
            }
            if (!progressed) break;
            takeRight = !takeRight;
        }
        var text = content[left..right];
        return new(text, left, text.Length);
    }

    public static string? SlicePinned(string? content, int offsetChars, int maxChars, int maxUtf8Bytes)
    {
        if (content is null || offsetChars < 0 || maxChars < 0 || offsetChars > content.Length || offsetChars + maxChars > content.Length)
            return null;
        if (offsetChars < content.Length && char.IsLowSurrogate(content[offsetChars])) return null;
        var end = offsetChars + maxChars;
        if (end > 0 && end <= content.Length && char.IsHighSurrogate(content[end - 1])) return null;
        var text = content.Substring(offsetChars, maxChars);
        return Encoding.UTF8.GetByteCount(text) <= maxUtf8Bytes ? text : null;
    }

    private static int EarliestMatch(string content, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return -1;
        var best = content.IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase);
        foreach (var token in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length == 0) continue;
            var at = content.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && (best < 0 || at < best)) best = at;
        }
        return best;
    }

    private static int RuneEnd(string content, int index)
    {
        if (index >= content.Length) return content.Length;
        if (char.IsHighSurrogate(content[index]) && index + 1 < content.Length && char.IsLowSurrogate(content[index + 1]))
            return index + 2;
        return index + 1;
    }

    private static int RuneStart(string content, int index)
    {
        var previous = index - 1;
        if (previous > 0 && char.IsLowSurrogate(content[previous]) && char.IsHighSurrogate(content[previous - 1]))
            return previous - 1;
        return previous < 0 ? 0 : previous;
    }

    public static IReadOnlyList<TextChunk> Chunk(string? source, FileNodeKind kind)
    {
        if (string.IsNullOrWhiteSpace(source) || kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            return [];
        var html = kind == FileNodeKind.Markdown ? Markdown.ToHtml(source, Pipeline) : source;
        var document = new HtmlParser().ParseDocument(html);
        foreach (var excluded in document.QuerySelectorAll("script,style,noscript,template,svg"))
            excluded.Remove();
        if (document.Body is null) return [];
        var blocks = new List<(string Heading, string Text)>();
        var headings = new string?[6];
        string? pendingHeading = null;
        Walk(document.Body, headings, blocks, ref pendingHeading);
        Add(blocks, headings, pendingHeading, ref pendingHeading);
        return Pack(blocks);
    }

    private static void Walk(IElement element, string?[] stack, List<(string Heading, string Text)> blocks,
        ref string? pendingHeading)
    {
        foreach (var child in element.ChildNodes.ToArray())
        {
            if (child is IText text)
            {
                Add(blocks, stack, text.Text, ref pendingHeading);
                continue;
            }
            if (child is not IElement node) continue;
            var name = node.LocalName;
            if (name is "script" or "style" or "noscript" or "template" or "svg") continue;
            if (name.Length == 2 && name[0] is 'h' or 'H' && name[1] is >= '1' and <= '6')
            {
                var level = name[1] - '1';
                Add(blocks, stack, pendingHeading, ref pendingHeading);
                stack[level] = pendingHeading = Collapse(node.TextContent);
                for (var deeper = level + 1; deeper < stack.Length; deeper++) stack[deeper] = null;
                continue;
            }
            if (Leaves.Contains(name))
            {
                Add(blocks, stack, node.TextContent, ref pendingHeading);
                continue;
            }
            if (name.Equals("li", StringComparison.OrdinalIgnoreCase))
            {
                WalkListItem(node, stack, blocks, ref pendingHeading);
                continue;
            }
            Walk(node, stack, blocks, ref pendingHeading);
        }
    }

    private static void WalkListItem(IElement listItem, string?[] stack, List<(string Heading, string Text)> blocks,
        ref string? pendingHeading)
    {
        var inline = new StringBuilder();

        void Flush(ref string? pending)
        {
            if (inline.Length == 0) return;
            Add(blocks, stack, inline.ToString(), ref pending);
            inline.Clear();
        }

        void Collect(INode child, ref string? pending)
        {
            if (child is IText text)
            {
                inline.Append(text.Text);
                return;
            }
            if (child is not IElement node) return;
            var name = node.LocalName;
            if (name is "script" or "style" or "noscript" or "template" or "svg") return;
            if (name.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                inline.Append(' ');
                return;
            }
            if (BlockTags.Contains(name))
            {
                Flush(ref pending);
                if (name.Length == 2 && name[0] is 'h' or 'H' && name[1] is >= '1' and <= '6')
                {
                    var level = name[1] - '1';
                    Add(blocks, stack, pending, ref pending);
                    stack[level] = pending = Collapse(node.TextContent);
                    for (var deeper = level + 1; deeper < stack.Length; deeper++) stack[deeper] = null;
                }
                else if (Leaves.Contains(name))
                {
                    Add(blocks, stack, node.TextContent, ref pending);
                }
                else if (name.Equals("li", StringComparison.OrdinalIgnoreCase))
                {
                    WalkListItem(node, stack, blocks, ref pending);
                }
                else
                {
                    Walk(node, stack, blocks, ref pending);
                }
                return;
            }
            foreach (var grandChild in node.ChildNodes.ToArray())
                Collect(grandChild, ref pending);
        }

        foreach (var child in listItem.ChildNodes.ToArray())
            Collect(child, ref pendingHeading);
        Flush(ref pendingHeading);
    }

    private static void Add(List<(string Heading, string Text)> blocks, string?[] stack, string? raw,
        ref string? pendingHeading)
    {
        var text = Collapse(raw);
        if (text.Length == 0) return;
        blocks.Add((Heading(stack), text));
        pendingHeading = null;
    }

    private static string Heading(string?[] stack)
    {
        var path = string.Join(" > ", stack.Where(part => !string.IsNullOrEmpty(part)));
        return Truncate(path, MaxHeadingChars);
    }

    private static List<TextChunk> Pack(List<(string Heading, string Text)> blocks)
    {
        var chunks = new List<TextChunk>();
        for (var start = 0; start < blocks.Count;)
        {
            var heading = blocks[start].Heading;
            var end = start + 1;
            while (end < blocks.Count && blocks[end].Heading == heading) end++;
            var body = string.Join("\n", blocks.Skip(start).Take(end - start).Select(block => block.Text));
            foreach (var part in Window(body))
            {
                if (chunks.Count == MaxChunks)
                {
                    // Keep a bounded terminal window even if earlier sections exhaust the budget.
                    var last = blocks.Count - 1;
                    while (last > 0 && blocks[last - 1].Heading == blocks[^1].Heading) last--;
                    var tail = last == start ? body
                        : string.Join("\n", blocks.Skip(last).Select(block => block.Text));
                    var offset = Align(tail, Math.Max(0, tail.Length - MaxChars));
                    chunks[^1] = ToChunk(MaxChunks - 1, blocks[^1].Heading, tail[offset..]);
                    return chunks;
                }
                chunks.Add(ToChunk(chunks.Count, heading, part));
            }
            start = end;
        }
        return chunks;
    }

    private static TextChunk ToChunk(int index, string heading, string text)
    {
        var content = text.Trim();
        return new(index, heading, content, Hash(heading, content), Encoding.UTF8.GetByteCount(content));
    }

    private static IEnumerable<string> Window(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
            if (start >= text.Length) yield break;
            var tail = text.Length - start;
            if (tail <= MaxChars)
            {
                yield return text[start..];
                yield break;
            }
            var preferred = Math.Min(start + 640, start + MaxChars);
            var min = start + MinChars;
            var cut = FindCut(text, min, preferred);
            cut = Fit(text, start, cut);
            if (cut <= start) cut = Math.Min(start + MinChars, text.Length);
            var max = Math.Min(start + MaxChars, text.Length);
            while (cut < max && text.AsSpan(start, cut - start).TrimEnd().Length < MinChars)
            {
                var candidate = Fit(text, start, cut + 1);
                if (candidate <= cut) break;
                cut = candidate;
            }
            yield return text[start..cut];
            if (cut >= text.Length) break;
            var next = Align(text, Math.Max(start + 1, cut - OverlapChars));
            if (next <= start || next >= text.Length) next = Math.Min(cut, text.Length - 1);
            if (next <= start) break;
            start = next;
        }
    }

    private static int FindCut(string text, int min, int preferred)
    {
        var last = Math.Min(preferred, text.Length - 1);
        for (var probe = last; probe >= min; probe--)
        {
            var ch = text[probe];
            if (ch == '\n') return probe;
            if (ch is '。' or '！' or '？' or '；') return probe + 1;
        }
        for (var probe = last; probe >= min; probe--)
        {
            var ch = text[probe];
            if (char.IsWhiteSpace(ch)) return probe;
            if (ch is '，' or '、') return probe + 1;
        }
        return preferred;
    }

    private static int Fit(string text, int start, int cut)
    {
        var min = Math.Min(start + MinChars, text.Length);
        var max = Math.Min(start + MaxChars, text.Length);
        if (cut < min) cut = min;
        if (cut > max) cut = max;
        if (cut > start && cut <= text.Length && char.IsHighSurrogate(text[cut - 1]))
        {
            if (cut < text.Length && cut + 1 <= max) cut++;
            else if (cut - 1 >= min) cut--;
        }
        return Math.Clamp(cut, start + 1, text.Length);
    }

    private static int Align(string text, int index)
    {
        if ((uint)index >= (uint)text.Length) return index;
        if (char.IsLowSurrogate(text[index]) && index + 1 <= text.Length) return index + 1;
        return index;
    }

    private static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
        return cut <= 0 ? "" : value[..cut];
    }

    private static string Collapse(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "" : Whitespace().Replace(raw, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
