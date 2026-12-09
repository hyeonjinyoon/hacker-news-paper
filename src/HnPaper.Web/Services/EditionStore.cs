using System.Collections.Concurrent;
using System.Text.Json;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public sealed class EditionStore(PaperOptions options, GradientLibrary gradients, ILogger<EditionStore> logger)
{
    private sealed record CacheEntry(DateTime RawStamp, DateTime TitlesStamp, (DateTime Stamp, int Count) Bodies, (DateTime Stamp, int Count) Thumbs, EditionView View);
    private sealed record ItemCacheEntry(DateTime RawStamp, DateTime BodyStamp, DateTime CommentsStamp, ItemView View);

    private readonly ConcurrentDictionary<(Lang Lang, string Date), CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<(Lang Lang, string Date, long Id), ItemCacheEntry> _items = new();

    public ItemView LoadItem(EditionView edition, StoryView story)
    {
        var lang = edition.Lang;
        var rawPath = options.RawItemPath(edition.Date, story.Raw.Id);
        var bodyPath = options.BodyPath(lang, edition.Date, story.Raw.Id);
        var commentsPath = options.CommentsPath(lang, edition.Date, story.Raw.Id);
        var rawStamp = Stamp(rawPath);
        var bodyStamp = Stamp(bodyPath);
        var commentsStamp = Stamp(commentsPath);

        var key = (lang, edition.Date, story.Raw.Id);
        if (_items.TryGetValue(key, out var hit)
            && hit.RawStamp == rawStamp && hit.BodyStamp == bodyStamp && hit.CommentsStamp == commentsStamp)
            return hit.View;

        var raw = rawStamp == DateTime.MinValue ? null : TryRead<RawItem>(rawPath);
        var body = bodyStamp == DateTime.MinValue ? null : TryRead<TranslatedItem>(bodyPath);
        var comments = commentsStamp == DateTime.MinValue ? null : TryRead<TranslatedComments>(commentsPath);
        var view = EditionBuilder.BuildItem(story, raw, body, comments);
        _items[key] = new ItemCacheEntry(rawStamp, bodyStamp, commentsStamp, view);
        return view;
    }

    private static DateTime Stamp(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    private T? TryRead<T>(string path) where T : class
    {
        try
        {
            return PaperJson.Read<T>(path);
        }
        catch (JsonException e)
        {
            logger.LogWarning(e, "파일을 읽지 못해 건너뜁니다: {Path}", path);
            return null;
        }
    }

    public IReadOnlyList<EditionInfo> List(Lang lang)
    {
        if (!Directory.Exists(options.RawDirectory))
            return [];

        return Directory.EnumerateFiles(options.RawDirectory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(d => Kst.DatePattern.IsMatch(d))
            .Select(date => new EditionInfo(date, File.Exists(options.TitlesPath(lang, date))))
            .Where(e => lang.IsDefault || e.Translated)
            .OrderByDescending(e => e.Date, StringComparer.Ordinal)
            .ToList();
    }

    public static IReadOnlyList<string> Months(IEnumerable<EditionInfo> editions) =>
        editions.Select(e => e.Date[..7]).Distinct().OrderByDescending(m => m, StringComparer.Ordinal).ToList();

    public bool HasTranslations(Lang lang) => lang.IsDefault || List(lang).Any(e => e.Translated);

    public bool IsTranslated(Lang lang, string date) =>
        Kst.DatePattern.IsMatch(date) && File.Exists(options.TitlesPath(lang, date)) && File.Exists(options.RawPath(date));

    public string? LatestDate(Lang lang)
    {
        var all = List(lang);
        return (all.FirstOrDefault(e => e.Translated) ?? all.FirstOrDefault())?.Date
            ?? (lang.IsDefault ? null : LatestDate(Lang.Ko));
    }

    public EditionView? Load(Lang lang, string date)
    {
        if (!Kst.DatePattern.IsMatch(date))
            return null;

        var rawPath = options.RawPath(date);
        if (!File.Exists(rawPath))
            return null;

        var titlesPath = options.TitlesPath(lang, date);
        var rawStamp = File.GetLastWriteTimeUtc(rawPath);
        var titlesStamp = File.Exists(titlesPath) ? File.GetLastWriteTimeUtc(titlesPath) : DateTime.MinValue;

        // 1면 요약·리드는 기사별 본문 번역본에서 가져오므로 그 파일들이 바뀌어도 다시 읽는다.
        var bodyFiles = BodyFiles(lang, date);
        var bodies = (Stamp: bodyFiles.Count == 0 ? DateTime.MinValue : bodyFiles.Max(File.GetLastWriteTimeUtc), bodyFiles.Count);

        var thumbFiles = ThumbFiles(date);
        var thumbs = (thumbFiles.Count == 0 ? DateTime.MinValue : thumbFiles.Max(File.GetLastWriteTimeUtc), thumbFiles.Count);

        if (_cache.TryGetValue((lang, date), out var hit) && hit.RawStamp == rawStamp && hit.TitlesStamp == titlesStamp && hit.Bodies == bodies && hit.Thumbs == thumbs)
            return hit.View;

        var raw = PaperJson.Read<RawEdition>(rawPath);
        if (raw is null)
            return null;

        TranslatedEdition? translated = null;
        if (titlesStamp != DateTime.MinValue)
        {
            try
            {
                translated = PaperJson.Read<TranslatedEdition>(titlesPath);
            }
            catch (JsonException e)
            {
                logger.LogWarning(e, "번역 파일을 읽지 못해 원문으로 표시합니다: {Path}", titlesPath);
            }
        }

        var bodyById = new Dictionary<long, string>();
        foreach (var file in bodyFiles)
        {
            if (TryRead<TranslatedItem>(file) is { Body: { } body } item)
                bodyById.TryAdd(item.Id, body);
        }

        var names = thumbFiles.Select(Path.GetFileName).ToHashSet();
        var compressed = new HashSet<long>();
        var icons = new HashSet<long>();
        foreach (var id in raw.Stories.Select(s => s.Id))
        {
            if (!names.Contains(PaperOptions.ThumbFileName(id))
                || !names.Contains(PaperOptions.ThumbFileName(id, ThumbnailMaker.SmallWidth)))
                continue;
            if (ThumbnailMaker.ReadSize(options.ThumbPath(date, id)) is not { } full)
                continue;
            if (ThumbnailMaker.LooksLikeIcon(full.Width, full.Height))
                icons.Add(id);
            else
                compressed.Add(id);
        }

        var view = EditionBuilder.Build(lang, raw, translated, bodyById, compressed, icons);
        view.ChangedAt = titlesStamp > bodies.Stamp ? titlesStamp : bodies.Stamp;
        gradients.Assign(view);
        _cache[(lang, date)] = new CacheEntry(rawStamp, titlesStamp, bodies, thumbs, view);
        return view;
    }

    private List<string> ThumbFiles(string date)
    {
        var dir = Path.Combine(options.ThumbDirectory, date);
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.webp").ToList() : [];
    }

    private List<string> BodyFiles(Lang lang, string date)
    {
        var dir = Path.Combine(options.LangDirectory(lang), date);
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.json").Where(f => Path.GetFileNameWithoutExtension(f).All(char.IsAsciiDigit)).ToList()
            : [];
    }
}
