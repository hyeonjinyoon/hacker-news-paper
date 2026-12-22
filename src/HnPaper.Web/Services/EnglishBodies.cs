using System.Text.Json;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public static class EnglishBodies
{
    private const int MaxCjk = 20;

    public static readonly Lang[] SourceLangs = [Lang.Zh, Lang.Ko];

    public static Lang? SourceLang(PaperOptions options, string date, long id) =>
        SourceLangs.FirstOrDefault(l => File.Exists(options.BodyPath(l, date, id)));

    public static Dictionary<long, string[]> Index(PaperOptions options)
    {
        var index = new Dictionary<long, List<string>>();
        if (Directory.Exists(options.EnglishDirectory))
        {
            foreach (var dir in Directory.EnumerateDirectories(options.EnglishDirectory))
            {
                var date = Path.GetFileName(dir);
                if (!Kst.DatePattern.IsMatch(date))
                    continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                {
                    if (long.TryParse(Path.GetFileNameWithoutExtension(file), out var id))
                        (index.TryGetValue(id, out var dates) ? dates : index[id] = []).Add(date);
                }
            }
        }
        return index.ToDictionary(e => e.Key, e => e.Value.OrderDescending(StringComparer.Ordinal).ToArray());
    }

    public static string? Resolve(IReadOnlyDictionary<long, string[]> index, string date, long id)
    {
        if (!index.TryGetValue(id, out var dates))
            return null;
        return dates.FirstOrDefault(d => string.CompareOrdinal(d, date) <= 0) ?? dates[0];
    }

    public static string? Fresh(PaperOptions options, IReadOnlyDictionary<long, string[]> index, string date, long id)
    {
        if (SourceLang(options, date, id) is not { } lang || !index.TryGetValue(id, out var dates))
            return null;
        var source = File.ReadAllText(options.BodyPath(lang, date, id));
        foreach (var d in dates)
        {
            var sourcePath = options.BodyPath(lang, d, id);
            if (!File.Exists(sourcePath) || SourceLang(options, d, id) != lang)
                continue;
            if (File.GetLastWriteTimeUtc(options.EnglishBodyPath(d, id)) >= File.GetLastWriteTimeUtc(sourcePath)
                && (d == date || File.ReadAllText(sourcePath) == source))
                return d;
        }
        return null;
    }

    public static List<string> Check(PaperOptions options, string date, long id)
    {
        var errors = new List<string>();
        var path = options.EnglishBodyPath(date, id);
        TranslatedItem? item;
        try
        {
            item = PaperJson.Read<TranslatedItem>(path);
        }
        catch (JsonException e)
        {
            return [$"couldn't read JSON: {e.Message}"];
        }
        if (item is null || string.IsNullOrWhiteSpace(item.Body))
            return ["the body is empty"];
        if (item.Id != id)
            errors.Add($"id is {item.Id}, not {id}");

        var cjk = item.Body.Count(IsCjk);
        if (cjk > MaxCjk)
            errors.Add($"{cjk} Korean or Chinese characters are left (translate them into English)");

        if (SourceLang(options, date, id) is { } lang && PaperJson.Read<TranslatedItem>(options.BodyPath(lang, date, id))?.Body is { } source)
        {
            var (headings, notes) = (Count(item.Body, "### "), Count(item.Body, "[^"));
            var (sourceHeadings, sourceNotes) = (Count(source, "### "), Count(source, "[^"));
            if (headings != sourceHeadings)
                errors.Add($"{headings} subheadings (###), but the {lang.EnglishName} body has {sourceHeadings}");
            if (notes != sourceNotes)
                errors.Add($"{notes} footnote markers and lines ([^n]), but the {lang.EnglishName} body has {sourceNotes}");
        }
        return errors;
    }

    private static int Count(string text, string marker)
    {
        var count = 0;
        for (var i = text.IndexOf(marker, StringComparison.Ordinal); i >= 0; i = text.IndexOf(marker, i + marker.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static bool IsCjk(char c) => c is >= '가' and <= '힣' or >= 'ㄱ' and <= 'ㆎ' or >= 'ぁ' and <= 'ヺ' or >= '一' and <= '鿿';
}
