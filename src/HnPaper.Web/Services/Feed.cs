using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Xml;
using System.Xml.Linq;
using HnPaper.Web.Models;
using Microsoft.AspNetCore.Html;

namespace HnPaper.Web.Services;

public static class Feed
{
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    private const int Editions = 2;

    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(30);

    public static string Build(string siteUrl, Lang lang, EditionStore store, DateTime utcNow)
    {
        var editions = store.List(lang)
            .Where(e => e.Translated)
            .Select(e => store.Load(lang, e.Date))
            .OfType<EditionView>()
            .Where(e => utcNow - e.ChangedAt >= Settle)
            .Take(Editions)
            .ToList();

        var channel = new XElement("channel",
            new XElement("title", "Hacker Newspaper"),
            new XElement("link", siteUrl + lang.Path("/")),
            new XElement("description", lang.Text.SiteDescription),
            new XElement("language", lang.Culture.Name),
            new XElement(Atom + "link",
                new XAttribute("href", siteUrl + lang.Path("/feed.xml")), new XAttribute("rel", "self"), new XAttribute("type", "application/rss+xml")),
            editions.Count == 0 ? null : new XElement("lastBuildDate", Rfc1123(editions.Max(e => e.ChangedAt))),
            editions.SelectMany(e => e.All.Select(story => Item(siteUrl, e, story))));

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("rss",
                new XAttribute("version", "2.0"),
                new XAttribute(XNamespace.Xmlns + "content", Content),
                new XAttribute(XNamespace.Xmlns + "atom", Atom),
                channel));
        return doc.Declaration + "\n" + doc;
    }

    private static XElement Item(string siteUrl, EditionView edition, StoryView story)
    {
        var link = siteUrl + story.Href;
        return new XElement("item",
            new XElement("title", Clean(story.Title)),
            new XElement("link", link),
            new XElement("guid", new XAttribute("isPermaLink", "true"), link),
            new XElement("pubDate", Rfc1123(edition.CollectedAt.UtcDateTime.AddSeconds(-story.Raw.Rank))),
            new XElement("comments", link + "#comments"),
            story.Summary is { } summary ? new XElement("description", Clean(WebUtility.HtmlEncode(summary))) : null,
            new XElement(Content + "encoded", Clean(Html(siteUrl, story, link))));
    }

    private static string Html(string siteUrl, StoryView story, string link)
    {
        var t = story.Lang.Text;
        var html = new StringBuilder();
        if (story.HasImage
            && Uri.TryCreate(new Uri(siteUrl + "/"), story.ImageUrl, out var image)
            && image.Scheme is "http" or "https")
            html.Append($"<p><img src=\"{WebUtility.HtmlEncode(image.AbsoluteUri)}\" alt=\"\"></p>\n");

        var body = MarkdownRenderer.RenderBody(story.Body);
        html.Append(Text(body.Text));
        if (body.Notes is not null)
            html.Append(Text(body.Notes));

        var source = story.IsSelfPost ? t.ReadOriginalOnHn : t.ReadOriginal;
        html.Append($"<p><a href=\"{WebUtility.HtmlEncode(story.SourceUrl)}\">{WebUtility.HtmlEncode(source)}</a></p>\n");
        if (story.Raw.Comments > 0)
            html.Append($"<p><a href=\"{WebUtility.HtmlEncode(link)}#comments\">{WebUtility.HtmlEncode(string.Format(t.Comments, story.Raw.Comments))}</a></p>\n");
        return html.ToString();
    }

    private static string Text(IHtmlContent content)
    {
        using var writer = new StringWriter();
        content.WriteTo(writer, HtmlEncoder.Default);
        return writer.ToString();
    }

    private static string Rfc1123(DateTime utc) => utc.ToString("r", CultureInfo.InvariantCulture);

    private static string Clean(string text)
    {
        if (text.All(XmlConvert.IsXmlChar))
            return text;

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (XmlConvert.IsXmlChar(text[i]))
                builder.Append(text[i]);
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
                builder.Append(text, i++, 2);
        }
        return builder.ToString();
    }
}
