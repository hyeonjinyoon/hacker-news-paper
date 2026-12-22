using Markdig;
using Markdig.Extensions.Footnotes;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Html;

namespace HnPaper.Web.Services;

/// <summary>
/// 중간 페이지의 본문·댓글 마크다운을 HTML로 바꾼다. 번역본과 댓글은 외부에서 온 글이므로
/// 원시 HTML은 막고, http(s)·mailto가 아닌 링크는 지우고, 외부 이미지는 링크로만 남긴다.
/// </summary>
public static class MarkdownRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseAutoLinks()
        .Build();

    // 각주([^1])는 우리가 쓴 본문에만 켠다. 댓글에 켜면 남이 쓴 [^…] 꼴이 각주로 바뀐다.
    // 출력의 클래스(footnote-ref, footnotes, footnote-back-ref)와 id(fnref:n, fn:n)를 paper.css와 Story.cshtml의 말풍선 스크립트가 찾는다.
    private static readonly MarkdownPipeline BodyPipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseAutoLinks()
        .UseFootnotes()
        .Build();

    public sealed record BodyHtml(IHtmlContent Text, IHtmlContent? Notes);

    public static IHtmlContent Render(string? markdown) =>
        string.IsNullOrWhiteSpace(markdown) ? HtmlString.Empty : ToHtml(Parse(markdown, Pipeline), Pipeline);

    public static int CommentEmphasisCount(string? markdown) =>
        string.IsNullOrWhiteSpace(markdown) ? 0 : Markdown.Parse(markdown, Pipeline).Descendants<EmphasisInline>().Count();

    public static BodyHtml RenderBody(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return new(HtmlString.Empty, null);

        var document = Parse(markdown, BodyPipeline);
        var notes = document.Descendants<FootnoteGroup>().FirstOrDefault();
        notes?.Parent?.Remove(notes);
        return new(ToHtml(document, BodyPipeline), notes is null ? null : ToHtml(notes, BodyPipeline));
    }

    private static MarkdownDocument Parse(string markdown, MarkdownPipeline pipeline)
    {
        var document = Markdown.Parse(markdown, pipeline);
        foreach (var link in document.Descendants<LinkInline>())
        {
            link.IsImage = false;
            if (!IsSafe(link.Url))
                link.Url = "#";
            AddExternalAttributes(link);
        }
        foreach (var link in document.Descendants<AutolinkInline>())
        {
            if (!link.IsEmail && !IsSafe(link.Url))
                link.Url = "#";
            AddExternalAttributes(link);
        }

        MoveFootnoteBackLinksToFront(document);
        return document;
    }

    private static IHtmlContent ToHtml(MarkdownObject markdown, MarkdownPipeline pipeline)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        pipeline.Setup(renderer);
        renderer.ObjectRenderers.ReplaceOrAdd<HtmlFootnoteLinkRenderer>(new FootnoteLinkRenderer());
        renderer.Render(markdown);
        writer.Flush();
        return new HtmlString(writer.ToString());
    }

    private static void MoveFootnoteBackLinksToFront(MarkdownDocument document)
    {
        foreach (var footnote in document.Descendants<Footnote>().ToList())
        {
            var backLinks = footnote.Descendants<FootnoteLink>().Where(l => l.IsBackLink).ToList();
            if (backLinks.Count == 0 || footnote.OfType<ParagraphBlock>().FirstOrDefault()?.Inline is not { } first)
                continue;

            foreach (var link in backLinks)
                link.Remove();
            var head = first.FirstChild;
            foreach (var link in backLinks)
            {
                if (head is null)
                    first.AppendChild(link);
                else
                    head.InsertBefore(link);
            }
        }
    }

    private sealed class FootnoteLinkRenderer : HtmlObjectRenderer<FootnoteLink>
    {
        protected override void Write(HtmlRenderer renderer, FootnoteLink link)
        {
            var order = link.Footnote.Order;
            renderer.Write(link.IsBackLink
                ? $"<a href=\"#fnref:{link.Index}\" class=\"footnote-back-ref\">[{order}]</a>"
                : $"<a id=\"fnref:{link.Index}\" href=\"#fn:{order}\" class=\"footnote-ref\"><sup>{order}</sup></a>");
        }
    }

    /// <summary>
    /// 본문 마크다운에서 첫 소제목 앞의 문단들을 평문으로 꺼낸다. 1면의 요약과 리드는 따로 쓰지 않고 이것을 쓴다.
    /// </summary>
    public static IReadOnlyList<string> IntroParagraphs(string? markdown, int max)
    {
        if (string.IsNullOrWhiteSpace(markdown) || max <= 0)
            return [];

        var paragraphs = new List<string>();
        // 본문과 같은 문법으로 읽어야 도입 문단의 각주 표시([^1])가 글자로 남지 않고 빠진다.
        foreach (var block in Markdown.Parse(markdown, BodyPipeline))
        {
            if (block is HeadingBlock or FootnoteGroup || paragraphs.Count >= max)
                break;
            if (block is ParagraphBlock { Inline: { } inline })
            {
                var text = PlainText(inline).Trim();
                if (text.Length > 0)
                    paragraphs.Add(text);
            }
        }
        return paragraphs;
    }

    /// <summary>
    /// 본문 마크다운의 문단·목록 항목·코드 블록을 차례대로 평문으로 꺼낸다. 검색이 찾을 콘텐츠다.
    /// 소제목(왜 중요한가, 핵심 내용, HN 반응 등)은 모든 기사에 같은 말이라 뺀다.
    /// </summary>
    public static IEnumerable<string> TextBlocks(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            yield break;

        foreach (var block in Markdown.Parse(markdown, BodyPipeline).Descendants<LeafBlock>())
        {
            if (LeafText(block) is { } text)
                yield return text;
        }
    }

    public static IReadOnlyList<(string? Heading, IReadOnlyList<string> Blocks)> Sections(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return [];

        var sections = new List<(string? Heading, List<string> Blocks)> { (null, []) };
        foreach (var block in Markdown.Parse(markdown, BodyPipeline))
        {
            if (block is HeadingBlock heading)
            {
                sections.Add((heading.Inline is { } inline ? PlainText(inline).Trim() : null, []));
                continue;
            }
            if (block is FootnoteGroup)
                sections.Add((null, []));
            IEnumerable<LeafBlock> leaves = block switch
            {
                LeafBlock leaf => [leaf],
                ContainerBlock container => container.Descendants<LeafBlock>(),
                _ => [],
            };
            foreach (var leaf in leaves)
            {
                if (LeafText(leaf) is { } text)
                    sections[^1].Blocks.Add(text);
            }
        }
        return sections
            .Where(s => s.Blocks.Count > 0)
            .Select(s => (s.Heading, (IReadOnlyList<string>)s.Blocks))
            .ToList();
    }

    private static string? LeafText(LeafBlock block)
    {
        var text = block switch
        {
            ParagraphBlock { Inline: { } inline } => PlainText(inline),
            CodeBlock code => code.Lines.ToString(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string PlainText(ContainerInline container)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    builder.Append(literal.Content);
                    break;
                case CodeInline code:
                    builder.Append(code.Content);
                    break;
                case AutolinkInline autolink:
                    builder.Append(autolink.Url);
                    break;
                case LineBreakInline:
                    builder.Append(' ');
                    break;
                case ContainerInline nested:
                    builder.Append(PlainText(nested));
                    break;
            }
        }
        return builder.ToString();
    }

    private static void AddExternalAttributes(Inline link)
    {
        var attributes = link.GetAttributes();
        attributes.AddPropertyIfNotExist("target", "_blank");
        attributes.AddPropertyIfNotExist("rel", "noopener nofollow");
    }

    private static bool IsSafe(string? url) =>
        url is not null
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" or "mailto";
}
