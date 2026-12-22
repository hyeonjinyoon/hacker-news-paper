using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HnPaper.Web.Services;

/// <summary>
/// 데이터 폴더 위치. 설정(Paper:DataDirectory, 환경 변수 Paper__DataDirectory)이 없으면
/// 저장소 루트의 data/를 쓴다.
/// </summary>
public sealed partial record PaperOptions(string DataDirectory)
{
    public string RawDirectory => Path.Combine(DataDirectory, "raw");
    public string LangDirectory(Lang lang) => Path.Combine(DataDirectory, lang.Code);

    public string RawPath(string date) => Path.Combine(RawDirectory, date + ".json");
    public string TitlesPath(Lang lang, string date) => Path.Combine(LangDirectory(lang), date + ".json");

    // 기사별 파일: 댓글 수집본, 중간 페이지 본문 번역본, 댓글 번역본
    public string RawItemPath(string date, long id) => Path.Combine(RawDirectory, date, id + ".json");
    public string BodyPath(Lang lang, string date, long id) => Path.Combine(LangDirectory(lang), date, id + ".json");
    public string CommentsPath(Lang lang, string date, long id) => Path.Combine(LangDirectory(lang), date, id + ".comments.json");
    // hn-paper-comments가 새로 번역한 댓글만 잠깐 담는 파일. merge-comments가 댓글 번역본에 합치고 지운다.
    public string NewCommentsPath(Lang lang, string date, long id) => Path.Combine(LangDirectory(lang), date, id + ".comments.new.json");
    public string EnglishDirectory => Path.Combine(DataDirectory, "en");
    public string EnglishBodyPath(string date, long id) => Path.Combine(EnglishDirectory, date, id + ".json");

    // WebP로 압축해 저장한 대표 이미지: 원본 크기는 data/img/{date}/{id}-{버전}.webp, 1면 썸네일은 {id}-{폭}-{버전}.webp.
    // 사이트는 /thumbs/로 제공한다. 형식 버전이 파일 이름에 들어 있어, 규칙을 바꾸면 주소도 바뀌고 캐시된 옛 이미지가 쓰이지 않는다.
    public string ThumbDirectory => Path.Combine(DataDirectory, "img");
    public string ThumbPath(string date, long id, int? width = null) => Path.Combine(ThumbDirectory, date, ThumbFileName(id, width));
    public static string ThumbFileName(long id, int? width = null) =>
        width is null ? $"{id}-{ThumbnailMaker.Version}.webp" : $"{id}-{width}-{ThumbnailMaker.Version}.webp";
    public string OgPath(Lang lang, string date, long id, string key) => Path.Combine(ThumbDirectory, date, OgFilePrefix(lang, id) + key + ".jpg");
    public static string OgFilePrefix(Lang lang, long id) => lang.IsDefault ? $"{id}-og-" : $"{id}-og-{lang.Code}-";

    public string IconDirectory => Path.Combine(ThumbDirectory, "icons");
    public string IconPath(string host) => Path.Combine(IconDirectory, host + ".png");
    public string IconMissPath(string host) => Path.Combine(IconDirectory, host + ".none");
    public static string IconUrl(string host) => $"/thumbs/icons/{host}.png";
    public static string? IconHost(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && uri.IdnHost.ToLowerInvariant() is var host && HostName().IsMatch(host) ? host : null;

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?$")]
    private static partial Regex HostName();

    public string ModelDirectory(string model) => Path.Combine(DataDirectory, "models", model);
    public string VectorDirectory(string model) => Path.Combine(DataDirectory, "vec", model);

    public static PaperOptions Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return new PaperOptions(Path.GetFullPath(configured));
        return new PaperOptions(Path.Combine(RepositoryRoot() ?? Directory.GetCurrentDirectory(), "data"));
    }

    public static string? RepositoryRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "src", "HnPaper.Web", "HnPaper.Web.csproj")))
                    return dir.FullName;
            }
        }
        return null;
    }
}

public static class Kst
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
    public static readonly Regex DatePattern = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    public static DateTimeOffset Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone);
}

public static class PaperJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static T? Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, Options) + "\n");
    }
}
