using System.Globalization;
using System.Xml.Linq;

namespace HnPaper.Web.Services;

/// <summary>
/// 번역 전인 호는 영어 제목만 있어 뺀다. lastmod는 그 페이지가 쓰는 번역본 파일을 마지막으로 고친 시각이다.
/// 같은 페이지의 다른 언어 주소는 xhtml:link(hreflang)로 묶는다. _Layout의 &lt;link rel="alternate"&gt;와 같은 짝이어야 한다.
/// </summary>
public static class Sitemap
{
    private static readonly XNamespace Ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";

    public static string Build(string siteUrl, EditionStore store, PaperOptions options)
    {
        var pages = Lang.All.ToDictionary(lang => lang, lang => Pages(lang, store, options));
        var paths = pages.ToDictionary(p => p.Key, p => p.Value.Select(page => page.Path).ToHashSet());

        var urls = new List<XElement>();
        foreach (var lang in Lang.All)
        {
            foreach (var (path, lastModified) in pages[lang])
            {
                var alternates = Lang.All.Where(other => paths[other].Contains(path)).ToList();
                urls.Add(Url(siteUrl, lang, path, lastModified, alternates));
            }
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(Ns + "urlset", new XAttribute(XNamespace.Xmlns + "xhtml", Xhtml), urls));
        return doc.Declaration + "\n" + doc;
    }

    private static List<(string Path, DateTime LastModified)> Pages(Lang lang, EditionStore store, PaperOptions options)
    {
        var editionPages = new List<(string, DateTime)>();
        var stamps = new List<DateTime>();
        string? newer = null;
        foreach (var info in store.List(lang).Where(e => e.Translated))
        {
            if (store.Load(lang, info.Date) is not { } edition)
                continue;

            // 기사 페이지는 본문 번역본과 댓글 번역본을, 호의 1면은 제목 번역본과 기사들의 본문 번역본(요약 첫 문단)을 쓴다.
            var editionStamp = Stamp(options.TitlesPath(lang, info.Date));
            var storyPages = new List<(string, DateTime)>();
            foreach (var story in edition.All)
            {
                var storyStamp = Max(Stamp(options.BodyPath(lang, info.Date, story.Raw.Id)), Stamp(options.CommentsPath(lang, info.Date, story.Raw.Id)));
                editionStamp = Max(editionStamp, storyStamp);
                storyPages.Add(($"/{info.Date}/{story.Raw.Id}", storyStamp == DateTime.MinValue ? editionStamp : storyStamp));
            }
            // 가장 최근 호의 /{date}는 1면(/)과 같은 페이지라 대표 주소인 1면만 싣는다. 다음 호가 나오면 1면과 달라지고
            // 대표 주소도 자기 주소로 바뀌므로, 다음 호 번역본을 고친 시각을 lastmod에 넣어 검색엔진이 다시 가져가게 한다.
            if (newer is not null)
                editionPages.Add(($"/{info.Date}", Max(editionStamp, Stamp(options.TitlesPath(lang, newer)))));
            editionPages.AddRange(storyPages);
            stamps.Add(editionStamp);
            newer = info.Date;
        }

        if (stamps.Count == 0 && !lang.IsDefault)
            return [];

        // 1면(/)은 가장 최근 호를, 지난 호(/editions)는 모든 호의 머리기사를 보여 준다.
        var latest = stamps.Count > 0 ? stamps[0] : DateTime.MinValue;
        var newest = stamps.Count > 0 ? stamps.Max() : DateTime.MinValue;
        return [("/", latest), ("/editions", newest), .. editionPages];
    }

    private static XElement Url(string siteUrl, Lang lang, string path, DateTime lastModified, List<Lang> alternates) =>
        new(Ns + "url",
            new XElement(Ns + "loc", Absolute(siteUrl, lang, path)),
            lastModified == DateTime.MinValue
                ? null
                : new XElement(Ns + "lastmod", lastModified.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
            alternates.Count < 2
                ? null
                : alternates.Select(other => new XElement(Xhtml + "link",
                    new XAttribute("rel", "alternate"), new XAttribute("hreflang", other.HtmlLang), new XAttribute("href", Absolute(siteUrl, other, path)))));

    private static string Absolute(string siteUrl, Lang lang, string path) => siteUrl + lang.Path(path);

    private static DateTime Stamp(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
