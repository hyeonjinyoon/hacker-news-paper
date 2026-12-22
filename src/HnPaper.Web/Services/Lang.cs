using System.Globalization;
using System.Text.RegularExpressions;

namespace HnPaper.Web.Services;

// 언어마다 주소를 나눈 것은 검색엔진이 따로 색인하게 하려는 것이다(같은 주소에서 쿠키로 언어만 바꾸면 한 언어만 색인된다).
public sealed class Lang
{
    public static readonly Lang Ko = new("ko", "", "KR", "한국어", "Korean", "ko", "ko_KR", "ko-KR", "Asia/Seoul", "KST", UiText.Ko);
    public static readonly Lang Zh = new("zh", "/cn", "CN", "简体中文", "Chinese", "zh-Hans", "zh_CN", "zh-CN", "Asia/Shanghai", "CST", UiText.Zh);

    public static readonly IReadOnlyList<Lang> All = [Ko, Zh];
    public static readonly IReadOnlyList<Lang> Menu = [Zh, Ko];

    private Lang(string code, string prefix, string label, string name, string englishName, string htmlLang, string ogLocale, string culture, string zone, string zoneName, UiText text)
    {
        Code = code;
        Prefix = prefix;
        Label = label;
        Name = name;
        EnglishName = englishName;
        HtmlLang = htmlLang;
        OgLocale = ogLocale;
        Culture = CultureInfo.GetCultureInfo(culture);
        Zone = TimeZoneInfo.FindSystemTimeZoneById(zone);
        ZoneName = zoneName;
        Text = text;
    }

    public string Code { get; }
    public string Prefix { get; }
    public string Label { get; }
    public string Name { get; }
    public string EnglishName { get; }
    public string HtmlLang { get; }
    public string OgLocale { get; }
    public CultureInfo Culture { get; }
    public TimeZoneInfo Zone { get; }
    public string ZoneName { get; }
    public UiText Text { get; }

    public bool IsDefault => ReferenceEquals(this, Ko);

    public bool TranslatesComments => !ReferenceEquals(this, Zh);

    public string Path(string path) => IsDefault ? path : path == "/" ? Prefix : Prefix + path;

    public static Lang? Find(string? code) => All.FirstOrDefault(l => l.Code == code);

    public override string ToString() => Code;
}

public static partial class LangRouting
{
    public const string CookieName = "hnp_lang";
    // 크롬이 쿠키 수명을 400일로 자른다.
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(400);
    private static readonly object ItemKey = new();
    private const string ClosedPrefix = "/jp";

    public static Lang Language(this HttpContext http) => http.Items[ItemKey] as Lang ?? Lang.Ko;

    public static Task HandleAsync(HttpContext http, RequestDelegate next, EditionStore store)
    {
        var request = http.Request;
        var path = request.Path.Value ?? "/";
        if (path == ClosedPrefix || path.StartsWith(ClosedPrefix + "/", StringComparison.Ordinal))
        {
            var moved = path[ClosedPrefix.Length..];
            if (moved.Length < 2 || moved[1] is '/' or '\\')
                moved = "/";
            http.Response.Redirect(new PathString(moved).ToUriComponent() + request.QueryString.ToUriComponent(), permanent: true);
            return Task.CompletedTask;
        }
        var (lang, rest) = Split(path);
        if (!lang.IsDefault)
        {
            http.Items[ItemKey] = lang;
            request.Path = rest;
            return next(http);
        }

        if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && PagePath().IsMatch(path))
        {
            http.Response.Headers.Vary = "Accept-Language, Cookie";
            if (Preferred(request, store) is { IsDefault: false } preferred)
            {
                http.Response.Headers.CacheControl = "private, no-store";
                http.Response.Redirect(new PathString(preferred.Path(path)).ToUriComponent() + request.QueryString.ToUriComponent());
                return Task.CompletedTask;
            }
        }
        return next(http);
    }

    // 쿠키를 서버가 굽는 이유: 사파리(ITP)는 자바스크립트로 쓴 쿠키를 7일 뒤에 지운다.
    // GET 링크가 아니라 POST인 이유: 크롤러나 브라우저의 미리 읽기가 따라가다 언어를 바꾸지 않게 한다.
    public static async Task ChooseAsync(HttpContext http, IHostEnvironment env)
    {
        // 폼이 아닌 본문(봇이 보낸 JSON 등)은 ReadFormAsync가 예외를 던져 500이 된다.
        if (!http.Request.HasFormContentType)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var form = await http.Request.ReadFormAsync();
        var lang = Lang.Find(form["lang"]) ?? Lang.Ko;
        http.Response.Cookies.Append(CookieName, lang.Code, new CookieOptions
        {
            MaxAge = CookieLifetime,
            Path = "/",
            HttpOnly = true,
            // 개발 서버(http://localhost)에서는 사파리가 Secure 쿠키를 받지 않는다.
            Secure = !env.IsDevelopment(),
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
        });
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Location = Localize(lang, form["to"]);
        http.Response.StatusCode = StatusCodes.Status303SeeOther;
    }

    // to는 브라우저가 보낸 값이라 사이트 안의 경로일 때만 쓴다("//evil.example", "/\evil.example"은 다른 사이트로 간다).
    // 언어 접두어를 뗀 뒤에 봐야 "/cn//evil.example"도 걸린다.
    // _Lang.cshtml은 퍼센트 인코딩한 값을 보낸다. 그 밖의 글자(한글, 공백, 제어 문자)는 Location 헤더에 넣을 수 없다.
    private static string Localize(Lang lang, string? to)
    {
        if (to is not { Length: > 0 and <= 500 } || to[0] != '/' || to.Any(c => c is < '!' or > '~'))
            return lang.Path("/");
        var query = to.IndexOf('?');
        var path = Split(query < 0 ? to : to[..query]).Path;
        if (path.AsSpan(1).IndexOfAny('/', '\\') == 0)
            return lang.Path("/");
        return new PathString(lang.Path(path)).ToUriComponent() + (query < 0 ? "" : to[query..]);
    }

    public static (Lang Lang, string Path) Split(string path)
    {
        foreach (var lang in Lang.All)
        {
            if (lang.IsDefault)
                continue;
            if (path == lang.Prefix)
                return (lang, "/");
            if (path.StartsWith(lang.Prefix + "/", StringComparison.Ordinal))
                return (lang, path[lang.Prefix.Length..]);
        }
        return (Lang.Ko, path);
    }

    private static Lang? Preferred(HttpRequest request, EditionStore store)
    {
        if (Lang.Find(request.Cookies[CookieName]) is { } chosen)
            return chosen;
        var device = FromAcceptLanguage(request.Headers.AcceptLanguage.ToString());
        if (device is not null && store.HasTranslations(device))
            return device;
        return IsAbroad(request) && store.HasTranslations(Lang.Zh) ? Lang.Zh : null;
    }

    private static bool IsAbroad(HttpRequest request) =>
        SiteAnalytics.Country(request) is not ("unknown" or "KR" or "XX" or "T1")
        && SiteAnalytics.IsPerson(request.Headers.UserAgent.ToString());

    internal static Lang? FromAcceptLanguage(string header)
    {
        Lang? best = null;
        var bestQuality = 0.0;
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = part.Split(';', StringSplitOptions.TrimEntries);
            var quality = 1.0;
            foreach (var field in fields.Skip(1))
            {
                if (field.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && !double.TryParse(field.AsSpan(2), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out quality))
                    quality = 0;
            }
            var primary = fields[0].Split('-')[0].ToLowerInvariant();
            if (quality > bestQuality && Lang.Find(primary) is { } lang)
                (best, bestQuality) = (lang, quality);
        }
        return best;
    }

    [GeneratedRegex(@"^/(?:(?:editions(?:/\d{4}-\d{2})?|search)?|\d{4}-\d{2}-\d{2}(?:/\d+)?)/?$")]
    private static partial Regex PagePath();
}
