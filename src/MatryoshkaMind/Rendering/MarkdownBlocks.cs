using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;
using MatryoshkaMind.Claude;

namespace MatryoshkaMind.Rendering;

public enum BlockKind { Normal, ListItem, Illustration }

/// <summary>
/// One insertion point for nested cards. Free text isn't a tree, so we pick the most natural
/// granularity: top-level blocks (paragraphs, tables, code…) and individual list items.
/// </summary>
public sealed record RenderBlock(
    int Index,
    BlockKind Kind,
    string Html,
    int ListGroup = -1,
    bool Ordered = false,
    int ListStart = 1,
    bool Pending = false)
{
    /// <summary>Stable identity for @key so changed blocks are replaced wholesale, never patched.</summary>
    public string Key => $"{Index}:{Html.GetHashCode()}:{Pending}";
}

public static partial class MarkdownBlocks
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    private static readonly ConcurrentDictionary<(string, bool), IReadOnlyList<RenderBlock>> Cache = new();

    public static IReadOnlyList<RenderBlock> Parse(string markdown, bool streaming)
    {
        if (Cache.TryGetValue((markdown, streaming), out var hit)) return hit;
        var blocks = ParseCore(markdown, streaming);
        if (Cache.Count > 4000) Cache.Clear();
        Cache[(markdown, streaming)] = blocks;
        return blocks;
    }

    /// <summary>Removes the hidden gist comment (and a partially streamed one) from display text.</summary>
    public static string CleanForDisplay(string markdown)
    {
        var s = Prompts.GistComment().Replace(markdown, "");
        var open = s.LastIndexOf("<!--", StringComparison.Ordinal);
        if (open >= 0 && s.IndexOf("-->", open, StringComparison.Ordinal) < 0) s = s[..open];
        // a lone trailing "<", "<!" or "<!-" while the comment is still streaming in
        s = TrailingCommentStart().Replace(s, "");
        return s.TrimEnd();
    }

    private static List<RenderBlock> ParseCore(string markdown, bool streaming)
    {
        var doc = Markdown.Parse(CleanForDisplay(markdown), Pipeline);
        var result = new List<RenderBlock>();
        var listGroup = 0;
        var topLevel = doc.ToList();

        for (var bi = 0; bi < topLevel.Count; bi++)
        {
            var block = topLevel[bi];
            var isLast = bi == topLevel.Count - 1;
            switch (block)
            {
                case ListBlock list:
                {
                    var group = listGroup++;
                    var start = int.TryParse(list.OrderedStart, out var s) ? s : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var html = RenderChildren(item, implicitParagraph: !list.IsLoose);
                        result.Add(new RenderBlock(result.Count, BlockKind.ListItem, PostProcess(html), group, list.IsOrdered, start));
                    }
                    break;
                }
                case FencedCodeBlock fenced when IsIllustration(fenced.Info):
                {
                    var closed = fenced.ClosingFencedCharCount > 0;
                    var pending = streaming && isLast && !closed;
                    var code = fenced.Lines.ToString();
                    result.Add(new RenderBlock(result.Count, BlockKind.Illustration, pending ? "" : code, Pending: pending));
                    break;
                }
                default:
                    result.Add(new RenderBlock(result.Count, BlockKind.Normal, PostProcess(Render(block))));
                    break;
            }
        }
        return result;
    }

    private static bool IsIllustration(string? info) =>
        info is not null && (info.Equals("illustration", StringComparison.OrdinalIgnoreCase)
                             || info.Equals("html-illustration", StringComparison.OrdinalIgnoreCase));

    private static string Render(Block block)
    {
        using var sw = new StringWriter();
        var r = new HtmlRenderer(sw);
        Pipeline.Setup(r);
        r.Render(block);
        sw.Flush();
        return sw.ToString();
    }

    private static string RenderChildren(ContainerBlock container, bool implicitParagraph)
    {
        using var sw = new StringWriter();
        var r = new HtmlRenderer(sw);
        Pipeline.Setup(r);
        var saved = r.ImplicitParagraph;
        r.ImplicitParagraph = implicitParagraph;
        foreach (var child in container) r.Render(child);
        r.ImplicitParagraph = saved;
        sw.Flush();
        // Wrap so the MarkupString's top-level nodes are always elements (safe for client-side enhancement).
        return $"<div class=\"mm-li\">{sw}</div>";
    }

    private static string PostProcess(string html)
    {
        html = DocLink().Replace(html, m => $"<a class=\"mm-doc\" data-doc=\"{m.Groups["id"].Value}\" href=\"#\" title=\"Open from your library\"");
        html = ExternalLink().Replace(html, "<a target=\"_blank\" rel=\"noopener noreferrer\" href=\"http");
        return html;
    }

    [GeneratedRegex(@"<a href=""mm-doc:(?<id>\d+)""")]
    private static partial Regex DocLink();

    [GeneratedRegex(@"<a href=""http")]
    private static partial Regex ExternalLink();

    [GeneratedRegex(@"<!?-?$")]
    private static partial Regex TrailingCommentStart();
}
