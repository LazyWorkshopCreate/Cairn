using System.Globalization;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Cairn.Server.Files;
using Markdig;

namespace Cairn.Server.Tasks;

public static class TaskContentPlainText
{
    private static readonly MarkdownPipeline PlainTextPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .UseSafeBreakTag()
        .Build();

    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template"
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "br", "dd", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "table",
        "tbody", "td", "tfoot", "th", "thead", "tr", "ul"
    };

    public static string? ExtractSummary(string? source, string? format = "markdown", int maxElements = 80, int maxRunes = 100)
    {
        if (string.IsNullOrWhiteSpace(source))
            return null;

        var raw = string.Equals(format, "html", StringComparison.Ordinal)
            ? ExtractHtmlText(source)
            : Markdown.ToPlainText(source, PlainTextPipeline);

        var collapsed = CollapseWhitespace(raw);
        if (collapsed.Length == 0)
            return null;

        return TruncateByTextElements(collapsed, maxElements, maxRunes);
    }

    public static string ExtractPlainText(string? source, string? format = "markdown", int maxChars = 16_000)
    {
        if (string.IsNullOrWhiteSpace(source) || maxChars <= 0)
            return string.Empty;

        var raw = string.Equals(format, "html", StringComparison.OrdinalIgnoreCase)
            ? ExtractHtmlText(source)
            : Markdown.ToPlainText(source, PlainTextPipeline);

        var collapsed = CollapseWhitespace(raw);
        if (collapsed.Length <= maxChars)
            return collapsed;

        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(collapsed[cut - 1]))
            cut--;
        return cut <= 0 ? string.Empty : collapsed[..cut].TrimEnd();
    }

    private static string ExtractHtmlText(string html)
    {
        var parser = new HtmlParser();
        using var document = parser.ParseDocument(html);
        var root = (INode?)document.Body ?? document.DocumentElement;
        if (root is null)
            return string.Empty;

        var sb = new StringBuilder(Math.Min(html.Length, 512));
        AppendNodeText(root, sb);
        return sb.ToString();
    }

    private static void AppendNodeText(INode node, StringBuilder sb)
    {
        if (node is IText text)
        {
            sb.Append(text.Data);
            return;
        }

        if (node is IElement element)
        {
            if (SkippedElements.Contains(element.TagName))
                return;
            var isBlock = BlockElements.Contains(element.TagName);
            if (isBlock && sb.Length > 0)
                sb.Append(' ');
            foreach (var child in element.ChildNodes)
                AppendNodeText(child, sb);
            if (isBlock && sb.Length > 0)
                sb.Append(' ');
            return;
        }

        foreach (var child in node.ChildNodes)
            AppendNodeText(child, sb);
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, 256));
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string TruncateByTextElements(string text, int maxElements, int maxRunes)
    {
        var sb = new StringBuilder(Math.Min(text.Length, maxRunes * 2));
        var elements = 0;
        var runes = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            var elementRunes = element.EnumerateRunes().Count();
            if (elements >= maxElements || runes + elementRunes > maxRunes)
                break;
            sb.Append(element);
            elements++;
            runes += elementRunes;
        }
        return sb.ToString().TrimEnd();
    }
}
