using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Cairn.Server.Files;

/// <summary>
/// Registers safe attribute-less &lt;br&gt; hard line-break parsing while keeping arbitrary raw HTML disabled.
/// Uses a dedicated inline node instead of <see cref="LineBreakInline"/> so Markdig's PipeTableParser
/// does not interpret &lt;br&gt; inside a table cell as a table row separator.
/// </summary>
public static class MarkdownBreakTagExtensions
{
    public static MarkdownPipelineBuilder UseSafeBreakTag(this MarkdownPipelineBuilder pipeline)
    {
        pipeline.Extensions.AddIfNotAlready<SafeBreakTagExtension>();
        return pipeline;
    }

    private sealed class SafeBreakTagExtension : IMarkdownExtension
    {
        public void Setup(MarkdownPipelineBuilder pipeline)
        {
            if (!pipeline.InlineParsers.Contains<SafeBreakTagInlineParser>())
            {
                pipeline.InlineParsers.Add(new SafeBreakTagInlineParser());
            }
        }

        public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
        {
            if (renderer is HtmlRenderer htmlRenderer)
            {
                htmlRenderer.ObjectRenderers.AddIfNotAlready<SafeBreakInlineRenderer>();
            }
        }
    }

    private sealed class SafeBreakInline : LeafInline;

    private sealed class SafeBreakInlineRenderer : HtmlObjectRenderer<SafeBreakInline>
    {
        protected override void Write(HtmlRenderer renderer, SafeBreakInline obj)
        {
            if (renderer.EnableHtmlForInline)
            {
                renderer.Write("<br />");
            }

            renderer.WriteLine();
        }
    }

    private sealed class SafeBreakTagInlineParser : InlineParser
    {
        public SafeBreakTagInlineParser()
        {
            OpeningCharacters = ['<'];
        }

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            var span = slice.AsSpan();
            if (span.Length < 4 || span[0] != '<' || span[1] is not ('b' or 'B') || span[2] is not ('r' or 'R'))
            {
                return false;
            }

            var index = 3;
            while (index < span.Length && span[index] is ' ' or '\t')
            {
                index++;
            }

            if (index < span.Length && span[index] == '/')
            {
                index++;
            }

            if (index >= span.Length || span[index] != '>')
            {
                return false;
            }

            var consumed = index + 1;
            var sourceStart = processor.GetSourcePosition(slice.Start, out var line, out var column);
            slice.Start += consumed;
            processor.Inline = new SafeBreakInline
            {
                Span = new SourceSpan(sourceStart, sourceStart + consumed - 1),
                Line = line,
                Column = column,
            };
            return true;
        }
    }
}
