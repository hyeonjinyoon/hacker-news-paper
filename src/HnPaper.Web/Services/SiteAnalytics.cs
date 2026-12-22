using System.Collections.Frozen;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;

namespace HnPaper.Web.Services;

public sealed partial class SiteAnalytics : IDisposable
{
    public const string MeterName = "HnPaper.Web";
    public const string SearchItem = "analytics.search";

    private const int WeekDays = 7;
    private const int AgentLength = 300;
    private const string CookieName = "hnp_vid";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(400);
    // Grafana 대시보드(~/.local/grafana/hn-paper.build.py)가 이 두 속성과 hnpaper.owners 지표 이름으로 내 기기 몫을 뺀다.
    // 이름·값을 바꾸면 거기도 바꿔야 한다.
    private static readonly KeyValuePair<string, object?> SelfTag = new("visitor.self", "1");
    private const string VisitorIdTag = "visitor.id";
    private const string VisitorItem = "analytics.visitor";

    public const string BeaconPolicy = "beacon";
    private const int MaxBeaconBytes = 2048;

    private const int MaxVisitorsPerNetwork = 500;
    private const int MaxVerifiedPerNetwork = 100;

    private const int DailyDistinctLimit = 2000;
    private const string Overflow = "(하루 한도 초과)";

    private static readonly int VisitRetentionDays = (int)CookieLifetime.TotalDays;
    private const int DetailRetentionDays = 90;
    private static readonly string[] DetailTables =
        ["page_views", "visitor_ips", "crawls", "searches", "not_found", "clicks", "ui_clicks", "read_depth", "read_body", "active_time", "view_beacons", "feed_fetches"];

    private readonly EditionStore _store;
    private readonly byte[] _salt;
    private readonly string _ownerKey;
    private volatile FrozenSet<string> _owners;
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();
    private long _version;
    private (string Today, long Version, int Daily, int Weekly, int SelfDaily, int SelfWeekly) _counts = ("", -1, 0, 0, 0, 0);
    private readonly Dictionary<string, (string Today, long Version, int Daily, int Weekly)> _zoneCounts = [];
    private string _prunedDay = "";
    private readonly DailyValues _notFoundPaths = new(DailyDistinctLimit);
    private readonly DailyValues _searchQueries = new(DailyDistinctLimit);
    private readonly DailyValues _clickLinks = new(DailyDistinctLimit);
    private readonly DailyValues _uiTargets = new(DailyDistinctLimit);
    private readonly DailyValues _beaconShapes = new(DailyDistinctLimit);
    private readonly DailyValues _feedFetchers = new(DailyDistinctLimit);

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _visitors;
    private readonly Counter<long> _pageViews;
    private readonly Counter<long> _pageVisitors;
    private readonly Counter<long> _crawls;
    private readonly Counter<long> _searches;
    private readonly Counter<long> _notFound;
    private readonly Counter<long> _clicks;
    private readonly Counter<long> _uiClicks;
    private readonly Counter<long> _depth;
    private readonly Counter<long> _active;
    private readonly Counter<long> _env;
    private readonly Counter<long> _unverified;
    private readonly Counter<long> _feedRequests;

    public SiteAnalytics(PaperOptions options, EditionStore store, IConfiguration configuration)
    {
        _store = store;
        var directory = configuration["Paper:AnalyticsDirectory"] is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.Combine(options.DataDirectory, "visits");
        Directory.CreateDirectory(directory);

        var saltPath = Path.Combine(directory, ".salt");
        if (!File.Exists(saltPath))
            WritePrivate(saltPath, RandomNumberGenerator.GetBytes(32));
        _salt = File.ReadAllBytes(saltPath);

        var keyPath = Path.Combine(directory, ".owner-key");
        if (!File.Exists(keyPath))
            WritePrivate(keyPath, Encoding.ASCII.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))));
        _ownerKey = File.ReadAllText(keyPath).Trim();

        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "visits.db") }.ToString());
        _db.Open();
        CreateSchema();
        ImportTextFiles(directory);
        _owners = LoadOwners();

        _visitors = _meter.CreateCounter<long>("hnpaper.visitors", "{visitor}", "그날 처음 온 방문자(순 방문자)");
        _pageViews = _meter.CreateCounter<long>("hnpaper.page.views", "{view}", "사람이 연 페이지");
        _pageVisitors = _meter.CreateCounter<long>("hnpaper.page.visitors", "{visitor}", "그날 그 페이지를 처음 연 방문자");
        _crawls = _meter.CreateCounter<long>("hnpaper.crawler.requests", "{request}", "검색엔진·봇 요청");
        _searches = _meter.CreateCounter<long>("hnpaper.search.queries", "{query}", "사이트 안 검색");
        _notFound = _meter.CreateCounter<long>("hnpaper.not_found", "{request}", "404 응답");
        _clicks = _meter.CreateCounter<long>("hnpaper.outbound.clicks", "{click}", "바깥 링크 클릭");
        _uiClicks = _meter.CreateCounter<long>("hnpaper.ui.clicks", "{click}", "링크·버튼을 누른 자리(ui.slot)·부분(ui.part)·간 곳(ui.target)");
        _depth = _meter.CreateCounter<long>("hnpaper.read.depth", "{page}", "기사 페이지를 떠날 때까지 내려 본 정도(%, read.depth = 댓글까지 기사 칸 전체, read.body = 본문 칸)");
        _active = _meter.CreateCounter<long>("hnpaper.active.time", "s", "탭이 보이고 마지막 입력 뒤 30초 안이던 시간");
        _env = _meter.CreateCounter<long>("hnpaper.visitors.env", "{visitor}", "방문자의 브라우저 시간대·언어(하루 한 번)");
        _unverified = _meter.CreateCounter<long>("hnpaper.unverified.renders", "{view}", "자바스크립트 확인 전 브라우저 요청");
        _feedRequests = _meter.CreateCounter<long>("hnpaper.feed.requests", "{request}", "RSS 피드 요청");
        _meter.CreateObservableGauge<long>("hnpaper.feed.subscribers", FeedSubscribers, "{subscriber}", "RSS 구독자 어림값(최근 24시간)");
        _meter.CreateObservableGauge<long>("hnpaper.visitors.today", () => { var c = Counts(); return Split(c.Daily, c.SelfDaily); }, "{visitor}", "오늘 순 방문자");
        _meter.CreateObservableGauge<long>("hnpaper.visitors.week", () => { var c = Counts(); return Split(c.Weekly, c.SelfWeekly); }, "{visitor}", "최근 7일 순 방문자");
        _meter.CreateObservableGauge<long>("hnpaper.owners", Owners, "{device}", "내 기기로 등록한 방문자 ID");
    }

    // 속성 없는 값(등록 수)은 목록이 비어도 매번 보낸다. 안 보내면 대시보드가 그 전 목록을 마지막 목록으로 잡는다.
    private IEnumerable<Measurement<long>> Owners()
    {
        var owners = _owners;
        yield return new(owners.Count);
        foreach (var id in owners)
            yield return new(1, new KeyValuePair<string, object?>(VisitorIdTag, id));
    }

    private static void WritePrivate(string path, byte[] bytes)
    {
        File.WriteAllBytes(path, bytes);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static Measurement<long>[] Split(int all, int self) => [new(all - self), new(self, SelfTag)];

    private sealed class DailyValues(int limit)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private string _day = "";

        public bool Keep(string day, string value)
        {
            lock (_seen)
            {
                if (_day != day)
                {
                    _seen.Clear();
                    _day = day;
                }
                return _seen.Contains(value) || (_seen.Count < limit && _seen.Add(value));
            }
        }
    }

    // visitor.id는 visits.db의 visitor와 같은 값이다. 이 속성 때문에 속성 조합이 사람 수만큼 늘어난다.
    // OTel SDK는 내보내기 한 번(1분)에 지표당 2000조합을 넘으면 otel.metric.overflow로 묶는다.
    private static TagList Mark(TagList tags, string? id, bool self)
    {
        if (id is not null)
            tags.Add(VisitorIdTag, id);
        if (self)
            tags.Add(SelfTag);
        return tags;
    }

    public void Dispose()
    {
        _meter.Dispose();
        _db.Dispose();
    }

    [GeneratedRegex(@"bot|crawl|spider|slurp|archiver|externalhit|externalagent|preview|embed|scrap|fetch|monitor|uptime|lighthouse|headless|phantom|python|curl|wget|http-?client|okhttp|java/|axios|feed|rss|inspectiontool|google-|yeti|daum/|daumoa", RegexOptions.IgnoreCase)]
    private static partial Regex NotAPerson();

    [GeneratedRegex(@"^[0-9a-f]{16}\z")]
    private static partial Regex IdPattern();

    public async Task TrackAsync(HttpContext http, RequestDelegate next)
    {
        var address = PublicAddress(http);
        if (address is null || http.Request.Path.StartsWithSegments("/b") || http.Request.Path.StartsWithSegments("/me"))
        {
            await next(http);
            return;
        }

        var agent = http.Request.Headers.UserAgent.ToString();
        var person = IsPerson(agent);
        var id = person && HttpMethods.IsGet(http.Request.Method) ? Identify(http, address, agent) : null;
        // 쿠키가 남지 않는 브라우저(Playwright MCP --isolated 등)도 IP·UA가 등록 때와 같으면 첫 요청부터 내 기기로 본다.
        var self = person && (id is not null ? _owners.Contains(id) : IsSelf(http.Request));
        if (id is not null)
        {
            http.Items[VisitorItem] = id;
            http.Response.OnStarting(() =>
            {
                if (IsPage(http.Response))
                    SetVisitorCookie(http.Response, id);
                return Task.CompletedTask;
            });
        }

        // 뒤의 LangRouting이 언어 접두어(/cn)를 떼므로 그 전에 읽는다. 브라우저 비콘이 보내는 location.pathname과 같은 값이어야
        // page_views의 (day, path, visitor)가 서로 맞는다.
        var path = http.Request.Path.Value ?? "/";

        await next(http);

        var status = http.Response.StatusCode;
        var pageType = PageType(path);
        try
        {
            if (!person)
                RecordCrawl(CrawlerName(agent), status, pageType, id: null, self: false);
            if (pageType == "feed")
                RecordFeed(path, agent, address, status);
            if (status == StatusCodes.Status404NotFound)
                RecordNotFound(path, bot: !person, id, self);
            if (id is not null && IsPage(http.Response) && RecordView(http, id, address, path, agent, self)
                && http.Items[SearchItem] is (string query, int results))
                RecordSearch(query, results, id, self);
        }
        catch (SqliteException)
        {
        }
    }

    public async Task BeaconAsync(HttpContext http)
    {
        http.Response.StatusCode = await ReadBeaconAsync(http);
    }

    private async Task<int> ReadBeaconAsync(HttpContext http)
    {
        var agent = http.Request.Headers.UserAgent.ToString();
        if (PublicAddress(http) is not { } address || !IsPerson(agent))
            return StatusCodes.Status204NoContent;
        if (http.Request.ContentLength is > MaxBeaconBytes)
            return StatusCodes.Status400BadRequest;
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = MaxBeaconBytes;

        Beacon? beacon;
        try
        {
            beacon = await JsonSerializer.DeserializeAsync<Beacon>(http.Request.Body, BeaconJson, http.RequestAborted);
        }
        catch (JsonException)
        {
            return StatusCodes.Status400BadRequest;
        }
        catch (BadHttpRequestException e)
        {
            return e.StatusCode;
        }
        if (beacon?.Path is not { } path || path.Length > 200 || !IsKnownPage(path))
            return StatusCodes.Status400BadRequest;

        var id = Identify(http, address, agent);
        var self = _owners.Contains(id);
        try
        {
            switch (beacon.T)
            {
                case "click" when beacon.Kind is "original" or "hn" or "external"
                                  && beacon.Host is { Length: > 0 and <= 100 } host && HostPattern().IsMatch(host):
                    RecordClick(path, beacon.Kind, host.ToLowerInvariant(), LinkUrl(beacon.Url, host), id, self);
                    if (IsUiPlace(beacon.Slot, beacon.Part))
                        RecordUi(path, beacon.Slot!, beacon.Part!, host.ToLowerInvariant(), id, self);
                    return StatusCodes.Status204NoContent;
                case "ui" when IsUiPlace(beacon.Slot, beacon.Part) && UiTarget(beacon.To) is { } to:
                    RecordUi(path, beacon.Slot!, beacon.Part!, to, id, self);
                    return StatusCodes.Status204NoContent;
                case "depth" when beacon.Depth is 0 or 25 or 50 or 75 or 100 && PageType(path) == "story":
                    RecordDepth(path, beacon.Depth.Value, beacon.Body is 0 or 25 or 50 or 75 or 100 ? beacon.Body : null, id, self);
                    return StatusCodes.Status204NoContent;
                // 브라우저는 한 번에 3600초까지만 보낸다(_Layout.cshtml).
                case "active" when beacon.Seconds is >= 1 and <= 3600:
                    RecordActive(path, beacon.Seconds.Value, id, self);
                    return StatusCodes.Status204NoContent;
                case "view":
                    return ReadView(http, beacon, address, path, agent, self);
                default:
                    return StatusCodes.Status400BadRequest;
            }
        }
        catch (SqliteException)
        {
            return StatusCodes.Status503ServiceUnavailable;
        }
    }

    private int ReadView(HttpContext http, Beacon beacon, string address, string path, string agent, bool self)
    {
        var cookie = http.Request.Cookies[CookieName];
        var visitor = cookie is not null && IdPattern().IsMatch(cookie) ? cookie : null;
        var tz = beacon.Tz;
        var outcome = visitor is null ? "no-cookie"
            : tz is not null && (tz.Length > 40 || !TimeZonePattern().IsMatch(tz)) ? "bad-tz"
            : beacon.Wd == true ? "webdriver"
            : tz is null ? "no-tz"
            : tz == "UTC" || tz.StartsWith("Etc/", StringComparison.Ordinal) ? "utc-tz"
            : "verified";
        if (outcome == "verified")
        {
            var lang = beacon.Lang is { Length: <= 35 } given && LanguagePattern().IsMatch(given) ? given : "";
            if (!Verify(http, visitor!, address, path, tz!, lang, Trim(beacon.Ref ?? "", 500), self))
                outcome = "network-cap";
        }
        RecordViewBeacon(http.Request, outcome, tz ?? "", beacon.Lang ?? "", agent);
        switch (outcome)
        {
            case "no-cookie" or "bad-tz":
                return StatusCodes.Status400BadRequest;
            case "verified" or "network-cap":
                return StatusCodes.Status204NoContent;
            default:
                RecordCrawl("automated-browser", StatusCodes.Status200OK, PageType(path), visitor, self);
                return StatusCodes.Status204NoContent;
        }
    }

    private sealed record Beacon(string? T, string? Path, string? Kind, string? Host, string? Url, int? Depth, int? Body, int? Seconds, string? Tz, string? Lang, bool? Wd,
        string? Ref, string? Slot, string? Part, string? To);

    private static readonly FrozenSet<string> UiSlots = FrozenSet.Create(StringComparer.Ordinal,
        "util", "logo", "gnb", "tools", "issue-nav", "hero", "subs", "side", "photo", "headlines", "briefs",
        "grid-a", "list-a", "grid-b", "popular", "most-commented", "more", "rank", "footer-nav", "footer", "lang",
        "welcome", "related");
    private static readonly FrozenSet<string> UiParts = FrozenSet.Create(StringComparer.Ordinal,
        "title", "thumb", "box", "comments", "link", "button", "menu");

    private static bool IsUiPlace(string? slot, string? part) =>
        slot is not null && UiSlots.Contains(slot) && part is not null && UiParts.Contains(part);

    private string? UiTarget(string? to)
    {
        if (to is null || to.Length > 200)
            return null;
        if (to == "lang" || (to.StartsWith("lang:", StringComparison.Ordinal) && Lang.Find(to[5..]) is not null) || UiAnchorPattern().IsMatch(to))
            return to;
        if (!to.StartsWith('/'))
            return null;
        var hash = to.IndexOf('#');
        var (path, anchor) = hash < 0 ? (to, "") : (to[..hash], to[hash..]);
        if (anchor.Length > 0 && !UiAnchorPattern().IsMatch(anchor))
            return null;
        return LangRouting.Split(path).Path is "/feed.xml" or "/go/github" || IsKnownPage(path) ? to : null;
    }

    [GeneratedRegex(@"^#[a-z-]{0,20}\z")]
    private static partial Regex UiAnchorPattern();

    private static string LinkUrl(string? url, string host) =>
        url is { Length: <= 300 } && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase)
            ? url
            : "";
    private static readonly JsonSerializerOptions BeaconJson = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^[A-Za-z0-9.-]+$")]
    private static partial Regex HostPattern();
    [GeneratedRegex(@"^[A-Za-z]+(/[A-Za-z0-9_+-]+){0,2}$")]
    private static partial Regex TimeZonePattern();
    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*$")]
    private static partial Regex LanguagePattern();

    internal static bool IsPerson(string agent) =>
        agent.Contains("Mozilla/", StringComparison.Ordinal) && !NotAPerson().IsMatch(agent);

    private string Identify(HttpContext http, string address, string agent)
    {
        if (http.Request.Cookies[CookieName] is { } cookie && IdPattern().IsMatch(cookie))
            return cookie;
        return Hash(address + "\n" + agent);
    }

    private bool IsSelf(HttpRequest request) =>
        request.Cookies[CookieName] is { } id && _owners.Contains(id);

    private static void SetVisitorCookie(HttpResponse response, string id) =>
        response.Cookies.Append(CookieName, id, new CookieOptions
        {
            MaxAge = CookieLifetime,
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
        });

    private static bool IsPage(HttpResponse response) =>
        response.StatusCode == StatusCodes.Status200OK
        && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;

    private static string? PublicAddress(HttpContext http)
    {
        var remote = http.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote))
            return null;
        return http.Request.Headers["CF-Connecting-IP"].ToString() is { Length: > 0 } forwarded && IPAddress.TryParse(forwarded, out _)
            ? forwarded
            : null;
    }

    public static RateLimitPartition<string> BeaconLimit(HttpContext http) =>
        PublicAddress(http) is { } address && ParseAddress(address) is { } ip
            ? RateLimitPartition.GetTokenBucketLimiter(Network(ip), _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 60,
                TokensPerPeriod = 1,
                ReplenishmentPeriod = TimeSpan.FromSeconds(2),
                QueueLimit = 0,
            })
            : RateLimitPartition.GetNoLimiter("");

    [GeneratedRegex(@"^/editions/\d{4}-\d{2}/?$")]
    private static partial Regex MonthPath();
    [GeneratedRegex(@"^/\d{4}-\d{2}-\d{2}/?$")]
    private static partial Regex EditionPath();
    [GeneratedRegex(@"^/\d{4}-\d{2}-\d{2}/\d+/?$")]
    private static partial Regex StoryPath();
    [GeneratedRegex(@"^/\d{4}-\d{2}-\d{2}/\d+/og\.jpg$")]
    private static partial Regex OgPath();
    [GeneratedRegex(@"^/(\d{4}-\d{2}-\d{2})/(\d+)/?$")]
    private static partial Regex StoryParts();

    private string TitleFor(string path)
    {
        var (lang, rest) = LangRouting.Split(path);
        if (StoryParts().Match(rest) is not { Success: true } match || !long.TryParse(match.Groups[2].Value, out var id))
            return "";
        return _store.Load(lang, match.Groups[1].Value)?.All.FirstOrDefault(s => s.Raw.Id == id)?.Title ?? "";
    }

    private bool IsKnownPage(string path)
    {
        var (lang, rest) = LangRouting.Split(path);
        if (StoryParts().Match(rest) is { Success: true } story)
            return long.TryParse(story.Groups[2].Value, out var id)
                && _store.Load(lang, story.Groups[1].Value)?.All.Any(s => s.Raw.Id == id) == true;
        if (EditionPath().IsMatch(rest))
            return _store.Load(lang, rest.Trim('/')) is not null;
        if (MonthPath().IsMatch(rest))
            return EditionStore.Months(_store.List(lang)).Contains(rest.TrimEnd('/')[^7..]);
        return rest is "/" or "/search" or "/editions";
    }

    private static string PageType(string path)
    {
        var rest = LangRouting.Split(path).Path;
        return rest switch
        {
            "/" => "front",
            "/search" => "search",
            "/editions" => "editions",
            "/sitemap.xml" => "sitemap",
            "/robots.txt" => "robots",
            "/feed.xml" => "feed",
            _ when MonthPath().IsMatch(rest) => "editions",
            _ when EditionPath().IsMatch(rest) => "edition",
            _ when StoryPath().IsMatch(rest) => "story",
            _ when OgPath().IsMatch(rest) => "og-image",
            _ => "other",
        };
    }

    private static readonly (string Suffix, string Name)[] Sources =
    [
        ("google.", "google"), ("naver.com", "naver"), ("daum.net", "daum"), ("bing.com", "bing"), ("duckduckgo.com", "duckduckgo"),
        ("yahoo.com", "yahoo"), ("ecosia.org", "ecosia"), ("t.co", "x"), ("x.com", "x"), ("twitter.com", "x"),
        ("threads.net", "threads"), ("threads.com", "threads"), ("facebook.com", "facebook"), ("instagram.com", "instagram"),
        ("kakao.com", "kakaotalk"), ("linkedin.com", "linkedin"), ("reddit.com", "reddit"), ("news.ycombinator.com", "hackernews"),
        ("news.hada.io", "geeknews"), ("youtube.com", "youtube"), ("chatgpt.com", "chatgpt"), ("perplexity.ai", "perplexity"),
        ("github.com", "github"), ("slack.com", "slack"), ("discord.com", "discord"),
    ];

    [GeneratedRegex(@"^[a-z0-9._-]{1,30}$")]
    private static partial Regex UtmPattern();

    private static string Source(HttpRequest request, string agent) =>
        Source(request.Query["utm_source"].ToString(), request.Headers.Referer.ToString(), request.Host.Host, agent);

    private static string Source(string utmSource, string refererText, string ownHost, string agent)
    {
        if (utmSource.ToLowerInvariant() is { Length: > 0 } utm && UtmPattern().IsMatch(utm))
            return utm;
        if (!Uri.TryCreate(refererText, UriKind.Absolute, out var referer))
            return agent.Contains("KAKAOTALK", StringComparison.OrdinalIgnoreCase) ? "kakaotalk" : "direct";
        var host = referer.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];
        if (host == ownHost.ToLowerInvariant() || host.EndsWith("uvucorp.com", StringComparison.Ordinal))
            return "internal";
        foreach (var (suffix, name) in Sources)
        {
            if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal) || (suffix.EndsWith('.') && host.Contains(suffix, StringComparison.Ordinal)))
                return name;
        }
        return host.Length <= 60 ? host : host[^60..];
    }

    [GeneratedRegex(@"iPad|Tablet|Android(?!.*Mobile)", RegexOptions.IgnoreCase)]
    private static partial Regex TabletAgent();
    [GeneratedRegex(@"Mobi|iPhone|iPod|Android", RegexOptions.IgnoreCase)]
    private static partial Regex MobileAgent();

    private static string Device(string agent) =>
        TabletAgent().IsMatch(agent) ? "tablet" : MobileAgent().IsMatch(agent) ? "mobile" : "desktop";

    internal static string Country(HttpRequest request) =>
        request.Headers["CF-IPCountry"].ToString() is { Length: 2 } code && char.IsAsciiLetterUpper(code[0]) && char.IsAsciiLetterOrDigit(code[1])
            ? code
            : "unknown";

    private sealed record Location(string Region, string RegionCode, string City, string TimeZone);

    private static Location IpLocation(HttpRequest request) => new(
        Header(request, "cf-region", 60), Header(request, "cf-region-code", 10), Header(request, "cf-ipcity", 60), Header(request, "cf-timezone", 40));

    private static string Header(HttpRequest request, string name, int max)
    {
        var value = request.Headers[name].ToString().Trim();
        if (value.Contains('%'))
            value = Uri.UnescapeDataString(value);
        return Trim(value, max);
    }

    private static readonly Dictionary<string, string> TimeZoneCountries = LoadTimeZoneCountries();

    private static Dictionary<string, string> LoadTimeZoneCountries()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Asia/Calcutta"] = "IN", ["Asia/Saigon"] = "VN", ["Asia/Katmandu"] = "NP", ["Asia/Rangoon"] = "MM",
            ["Europe/Kiev"] = "UA", ["America/Buenos_Aires"] = "AR", ["Asia/Ulan_Bator"] = "MN", ["Pacific/Truk"] = "FM",
        };
        const string path = "/usr/share/zoneinfo/zone.tab";
        if (!File.Exists(path))
            return map;
        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split('\t');
            if (!line.StartsWith('#') && parts.Length >= 3)
                map[parts[2]] = parts[0];
        }
        return map;
    }

    private static readonly (string Pattern, string Name)[] Crawlers =
    [
        ("Googlebot", "Googlebot"), ("Google-InspectionTool", "Google-InspectionTool"), ("GoogleOther", "GoogleOther"),
        ("AdsBot-Google", "Google-Ads"), ("Mediapartners-Google", "Google-AdSense"), ("Storebot-Google", "Google-Storebot"),
        ("bingbot", "Bingbot"), ("Yeti", "Naver"), ("Daum", "Daum"), ("DuckDuckBot", "DuckDuckBot"), ("Applebot", "Applebot"),
        ("YandexBot", "YandexBot"), ("Baiduspider", "Baiduspider"), ("GPTBot", "GPTBot"), ("OAI-SearchBot", "OAI-SearchBot"),
        ("ChatGPT-User", "ChatGPT-User"), ("ClaudeBot", "ClaudeBot"), ("Claude-", "Claude-User"), ("PerplexityBot", "PerplexityBot"),
        ("Perplexity-User", "Perplexity-User"), ("Bytespider", "Bytespider"), ("Amazonbot", "Amazonbot"),
        ("meta-externalagent", "Meta"), ("facebookexternalhit", "Meta"), ("Twitterbot", "Twitterbot"), ("Slackbot", "Slackbot"),
        ("Discordbot", "Discordbot"), ("TelegramBot", "TelegramBot"), ("kakaotalk-scrap", "Kakao"), ("LinkedInBot", "LinkedInBot"),
        ("AhrefsBot", "AhrefsBot"), ("SemrushBot", "SemrushBot"), ("MJ12bot", "MJ12bot"), ("DotBot", "DotBot"), ("PetalBot", "PetalBot"),
        ("HeadlessChrome", "HeadlessChrome"), ("curl/", "curl"), ("python", "python"), ("Go-http-client", "Go-http-client"),
    ];

    private static string CrawlerName(string agent)
    {
        if (agent.Length == 0)
            return "no-agent";
        foreach (var (pattern, name) in Crawlers)
        {
            if (agent.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return name;
        }
        return agent.Contains("Mozilla/", StringComparison.Ordinal) ? "other-bot" : "other-client";
    }

    private static readonly (string Pattern, string Name)[] FeedServices =
    [
        ("Feedly", "Feedly"), ("Inoreader", "Inoreader"), ("NewsBlur", "NewsBlur"), ("Feedbin", "Feedbin"),
        ("theoldreader", "The Old Reader"), ("BazQux", "BazQux"), ("Feedspot", "Feedspot"), ("Netvibes", "Netvibes"),
        ("Bloglovin", "Bloglovin"), ("Readwise", "Readwise"), ("Folo", "Folo"), ("Flipboard", "Flipboard"),
        ("Superfeedr", "Superfeedr"), ("Blogtrottr", "Blogtrottr"), ("MonitoRSS", "MonitoRSS"), ("IFTTT", "IFTTT"),
        ("Zapier", "Zapier"), ("Slackbot", "Slack"),
    ];

    private static readonly (string Pattern, string Name)[] FeedApps =
    [
        ("NetNewsWire", "NetNewsWire"), ("Reeder", "Reeder"), ("ReadKit", "ReadKit"), ("Miniflux", "Miniflux"),
        ("FreshRSS", "FreshRSS"), ("Tiny Tiny RSS", "Tiny Tiny RSS"), ("Nextcloud-News", "Nextcloud News"),
        ("Thunderbird", "Thunderbird"), ("Newsboat", "Newsboat"), ("Liferea", "Liferea"), ("QuiteRSS", "QuiteRSS"),
        ("Akregator", "Akregator"), ("Feeder", "Feeder"), ("rss2email", "rss2email"),
    ];

    [GeneratedRegex(@"\b\d{1,7}(?=\s*(?:subscribers?|readers?)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex SubscriberCount();

    private readonly record struct FeedClient(string Reader, string Kind, int? Subscribers);

    private static FeedClient ClassifyFeed(string agent)
    {
        int? count = SubscriberCount().Match(agent) is { Success: true } match ? int.Parse(match.ValueSpan, CultureInfo.InvariantCulture) : null;
        foreach (var (pattern, name) in FeedServices)
        {
            if (agent.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return new(name, "service", count);
        }
        foreach (var (pattern, name) in FeedApps)
        {
            if (agent.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return new(name, "app", null);
        }
        var crawler = CrawlerName(agent);
        if (crawler is not ("other-bot" or "other-client"))
            return new(crawler, "crawler", null);
        if (IsPerson(agent))
            return new("browser", "browser", null);
        return count is null ? new("other", "app", null) : new("other", "service", count);
    }

    private string FeedFetcher(FeedClient client, string agent, string address) => client switch
    {
        { Kind: "service", Reader: not "other" } or { Kind: "crawler" } => client.Reader,
        { Kind: "service" } => Hash(SubscriberCount().Replace(agent, "#", 1)),
        _ => Hash((ParseAddress(address) is { } ip ? Network(ip) : address) + "\n" + agent),
    };

    private void RecordFeed(string path, string agent, string address, int status)
    {
        var lang = LangRouting.Split(path).Lang.Code;
        var client = ClassifyFeed(agent);
        var fetcher = FeedFetcher(client, agent, address);
        var (reader, kind, stored, subscribers) = (client.Reader, client.Kind, Trim(agent, AgentLength), client.Subscribers);
        var today = Today();
        if (!_feedFetchers.Keep(today, lang + "\n" + fetcher))
            (fetcher, reader, kind, stored, subscribers) = (Overflow, Overflow, "overflow", "", null);
        lock (_gate)
            Execute("""
                INSERT INTO feed_fetches (day, lang, fetcher, reader, kind, agent, subscribers, requests, last_at)
                VALUES ($day, $lang, $fetcher, $reader, $kind, $agent, $subscribers, 1, $now)
                ON CONFLICT (day, lang, fetcher) DO UPDATE SET agent = excluded.agent,
                    subscribers = COALESCE(excluded.subscribers, subscribers), requests = requests + 1, last_at = excluded.last_at
                """, ("$day", today), ("$lang", lang), ("$fetcher", fetcher), ("$reader", reader), ("$kind", kind), ("$agent", stored),
                ("$subscribers", (object?)subscribers ?? DBNull.Value), ("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        _feedRequests.Add(1, new TagList
        {
            { "page.lang", lang }, { "feed.reader", reader }, { "feed.kind", kind }, { "http.response.status_code", status },
        });
    }

    private IEnumerable<Measurement<long>> FeedSubscribers()
    {
        var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)TimeSpan.FromDays(1).TotalSeconds;
        var latest = new Dictionary<(string Lang, string Fetcher), (string Reader, long Count, long At)>();
        try
        {
            lock (_gate)
            {
                using var select = Command("""
                    SELECT lang, fetcher, reader, CASE kind WHEN 'service' THEN COALESCE(subscribers, 1) WHEN 'app' THEN 1 ELSE 0 END, last_at
                    FROM feed_fetches WHERE day >= $from AND last_at >= $since
                    """, ("$from", Day(Today()).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$since", since));
                using var row = select.ExecuteReader();
                while (row.Read())
                {
                    var key = (row.GetString(0), row.GetString(1));
                    if (!latest.TryGetValue(key, out var seen) || row.GetInt64(4) > seen.At)
                        latest[key] = (row.GetString(2), row.GetInt64(3), row.GetInt64(4));
                }
            }
        }
        catch (SqliteException)
        {
            return [];
        }

        var measurements = new List<Measurement<long>>();
        foreach (var lang in Lang.All)
        {
            var langTag = new KeyValuePair<string, object?>("page.lang", lang.Code);
            var readers = latest.Where(e => e.Key.Lang == lang.Code && e.Value.Count > 0)
                .GroupBy(e => e.Value.Reader, e => e.Value.Count)
                .Select(g => (Reader: g.Key, Count: g.Sum()))
                .ToList();
            measurements.Add(new(readers.Sum(r => r.Count), langTag));
            foreach (var (reader, count) in readers)
                measurements.Add(new(count, langTag, new KeyValuePair<string, object?>("feed.reader", reader)));
        }
        return measurements;
    }

    private bool RecordView(HttpContext http, string id, string address, string path, string agent, bool self)
    {
        var request = http.Request;
        var device = Device(agent);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var today = Today();
        var location = IpLocation(request);
        var country = Country(request);
        bool verified, first;
        (int Days, string First) history = (0, "");
        lock (_gate)
        {
            if (VisitState(today, id) is null && NetworkVisitors(today, address, verified: false) >= MaxVisitorsPerNetwork)
            {
                _unverified.Add(1, Mark(new TagList { { "country", country }, { "page.type", PageType(path) }, { "device", device } }, id: null, self));
                return false;
            }
            using (var upsert = Command("""
                INSERT INTO visits (day, visitor, first_at, last_at, views, source, device, country, revisit, region, region_code, city, ip_tz, agent)
                VALUES ($day, $visitor, $now, $now, 1, $source, $device, $country,
                        EXISTS (SELECT 1 FROM visits WHERE visitor = $visitor AND day < $day), $region, $regionCode, $city, $ipTz, $agent)
                ON CONFLICT (day, visitor) DO UPDATE SET last_at = excluded.last_at, views = views + 1
                RETURNING verified
                """, ("$day", today), ("$visitor", id), ("$now", now), ("$source", Source(request, agent)), ("$device", device),
                ("$country", country), ("$region", location.Region), ("$regionCode", location.RegionCode),
                ("$city", location.City), ("$ipTz", location.TimeZone), ("$agent", Trim(agent, AgentLength))))
                verified = upsert.ExecuteScalar() is long flag && flag == 1;
            using (var view = Command("""
                INSERT INTO page_views (day, path, visitor, views) VALUES ($day, $path, $visitor, 1)
                ON CONFLICT (day, path, visitor) DO UPDATE SET views = views + 1
                RETURNING views
                """, ("$day", today), ("$path", Trim(path, 200)), ("$visitor", id)))
                first = view.ExecuteScalar() is long views && views == 1;
            RecordAddress(today, id, address, now);
            if (verified)
                history = History(id);
        }

        if (verified)
            CountPageView(path, device, first, self,
                new Reader(id, country, location.Region, location.RegionCode, location.City, history.Days, history.First, NetworkHash(address)));
        else
            _unverified.Add(1, Mark(new TagList { { "country", country }, { "page.type", PageType(path) }, { "device", device } }, id, self));
        return verified;
    }

    private bool Verify(HttpContext http, string visitor, string address, string path, string tz, string lang, string referer, bool self)
    {
        var request = http.Request;
        var agent = request.Headers.UserAgent.ToString();
        var device = Device(agent);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var today = Today();
        var location = IpLocation(request);
        (string Source, string Device, string Country, bool Returning, string Region, string RegionCode, string City)? visit = null;
        (int Days, string First) history = (0, "");
        lock (_gate)
        {
            if (VisitState(today, visitor) != true && NetworkVisitors(today, address, verified: true) >= MaxVerifiedPerNetwork)
                return false;
            const string columns = "source, device, country, revisit, region, region_code, city";
            using (var update = Command($"""
                UPDATE visits SET verified = 1, browser_tz = COALESCE(browser_tz, $tz), lang = COALESCE(lang, $lang)
                WHERE day = $day AND visitor = $visitor AND verified IS NOT 1
                RETURNING {columns}
                """, ("$tz", tz), ("$lang", lang), ("$day", today), ("$visitor", visitor)))
                visit = ReadVisit(update);
            if (visit is null)
            {
                using (var insert = Command($"""
                    INSERT INTO visits (day, visitor, first_at, last_at, views, source, device, country, revisit, region, region_code, city,
                                        ip_tz, browser_tz, lang, verified, agent)
                    VALUES ($day, $visitor, $now, $now, 1, $source, $device, $country,
                            EXISTS (SELECT 1 FROM visits WHERE visitor = $visitor AND day < $day), $region, $regionCode, $city,
                            $ipTz, $tz, $lang, 1, $agent)
                    ON CONFLICT (day, visitor) DO NOTHING
                    RETURNING {columns}
                    """, ("$day", today), ("$visitor", visitor), ("$now", now), ("$source", Source("", referer, request.Host.Host, agent)),
                    ("$device", device), ("$country", Country(request)), ("$region", location.Region), ("$regionCode", location.RegionCode),
                    ("$city", location.City), ("$ipTz", location.TimeZone), ("$tz", tz), ("$lang", lang), ("$agent", Trim(agent, AgentLength))))
                    visit = ReadVisit(insert);
                if (visit is not null)
                {
                    Execute("""
                        INSERT INTO page_views (day, path, visitor, views) VALUES ($day, $path, $visitor, 1)
                        ON CONFLICT (day, path, visitor) DO NOTHING
                        """, ("$day", today), ("$path", Trim(path, 200)), ("$visitor", visitor));
                    RecordAddress(today, visitor, address, now);
                }
            }
            if (visit is not null)
            {
                _version++;
                history = History(visitor);
            }
        }
        if (visit is not { } v)
            return true;

        _visitors.Add(1, Mark(new TagList
        {
            { "source", v.Source }, { "device", v.Device }, { "country", v.Country }, { "visitor.type", v.Returning ? "returning" : "new" },
            { "region", v.Region }, { "region.code", v.RegionCode }, { "city", v.City }, { "counting", "js" },
        }, visitor, self));
        var tzCountry = TimeZoneCountries.GetValueOrDefault(tz, "unknown");
        var match = v.Country == "unknown" || tzCountry == "unknown" ? "unknown" : v.Country == tzCountry ? "same" : "different";
        _env.Add(1, Mark(new TagList
        {
            { "ip.country", v.Country }, { "tz.country", tzCountry }, { "browser.timezone", tz },
            { "language", lang.Split('-')[0].ToLowerInvariant() }, { "location.match", match }, { "counting", "js" },
        }, visitor, self));
        CountPageView(path, v.Device, firstToday: true, self,
            new Reader(visitor, v.Country, v.Region, v.RegionCode, v.City, history.Days, history.First, NetworkHash(address)));
        return true;
    }

    private bool? VisitState(string day, string visitor)
    {
        using var select = Command("SELECT COALESCE(verified, 0) FROM visits WHERE day = $day AND visitor = $visitor", ("$day", day), ("$visitor", visitor));
        return select.ExecuteScalar() is long flag ? flag == 1 : null;
    }

    private int NetworkVisitors(string day, string address, bool verified)
    {
        if (ParseAddress(address) is not { } ip)
            return 0;
        using var count = Command(verified
            ? """
              SELECT COUNT(DISTINCT i.visitor) FROM visitor_ips i JOIN visits v ON v.day = i.day AND v.visitor = i.visitor
              WHERE i.network = $network AND i.day = $day AND v.verified = 1
              """
            : "SELECT COUNT(DISTINCT visitor) FROM visitor_ips WHERE network = $network AND day = $day",
            ("$network", Network(ip)), ("$day", day));
        return Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private void RecordAddress(string day, string visitor, string address, long now)
    {
        if (ParseAddress(address) is not { } ip)
            return;
        Execute("""
            INSERT INTO visitor_ips (day, visitor, ip, network, first_at, last_at, views)
            VALUES ($day, $visitor, $ip, $network, $now, $now, 1)
            ON CONFLICT (day, visitor, ip) DO UPDATE SET last_at = excluded.last_at, views = views + 1
            """, ("$day", day), ("$visitor", visitor), ("$ip", ip.ToString()), ("$network", Network(ip)), ("$now", now));
    }

    private static IPAddress? ParseAddress(string address)
    {
        if (!IPAddress.TryParse(address, out var ip))
            return null;
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    private string NetworkHash(string address) => ParseAddress(address) is { } ip ? Hash(Network(ip)) : "";

    private static string Network(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
            return ip.ToString();
        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    // 방문한 날 수는 자바스크립트 확인 전 날도 센다. 재방문 판정(visits.revisit)과 같은 기준이다.
    private (int Days, string First) History(string visitor)
    {
        using var select = Command("SELECT COUNT(*), MIN(day) FROM visits WHERE visitor = $visitor", ("$visitor", visitor));
        using var row = select.ExecuteReader();
        row.Read();
        return (row.GetInt32(0), row.IsDBNull(1) ? "" : row.GetString(1));
    }

    private static (string, string, string, bool, string, string, string)? ReadVisit(SqliteCommand command)
    {
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        string Text(int i) => row.IsDBNull(i) ? "unknown" : row.GetString(i);
        string Optional(int i) => row.IsDBNull(i) ? "" : row.GetString(i);
        return (Text(0), Text(1), Text(2), !row.IsDBNull(3) && row.GetInt64(3) == 1, Optional(4), Optional(5), Optional(6));
    }

    private readonly record struct Reader(
        string Id, string Country, string Region, string RegionCode, string City, int Days, string First, string IpHash);

    // Grafana "최근에 읽힌 페이지" 표가 visitor.id로 읽은 사람을 가르고, country·region·region.code·city와 visitor.days·visitor.first로
    // 그 사람의 지역·리텐션을 보인다.
    private void CountPageView(string path, string device, bool firstToday, bool self, Reader reader)
    {
        var tags = Mark(new TagList
        {
            { "page.type", PageType(path) }, { "page.path", Trim(path, 200) }, { "page.title", TitleFor(path) },
            { "page.lang", LangRouting.Split(path).Lang.Code },
            { "device", device }, { "visitor.days", reader.Days }, { "visitor.first", reader.First },
            { "country", reader.Country }, { "region", reader.Region }, { "region.code", reader.RegionCode }, { "city", reader.City },
            { "ip.hash", reader.IpHash }, { "counting", "js" },
        }, reader.Id, self);
        _pageViews.Add(1, tags);
        if (firstToday)
            _pageVisitors.Add(1, tags);
    }

    private void RecordCrawl(string crawler, int status, string pageType, string? id, bool self)
    {
        lock (_gate)
            Execute("""
                INSERT INTO crawls (day, crawler, status, page_type, requests) VALUES ($day, $crawler, $status, $type, 1)
                ON CONFLICT (day, crawler, status, page_type) DO UPDATE SET requests = requests + 1
                """, ("$day", Today()), ("$crawler", crawler), ("$status", status), ("$type", pageType));
        _crawls.Add(1, Mark(new TagList { { "crawler.name", crawler }, { "http.response.status_code", status }, { "page.type", pageType } }, id, self));
    }

    private void RecordViewBeacon(HttpRequest request, string outcome, string tz, string lang, string agent)
    {
        (tz, lang, agent) = (Trim(tz, 40), Trim(lang, 35), Trim(agent, AgentLength));
        if (!_beaconShapes.Keep(Today(), $"{tz}\n{lang}\n{agent}"))
            (tz, lang, agent) = ("", "", Overflow);
        lock (_gate)
            Execute("""
                INSERT INTO view_beacons (day, outcome, country, tz, lang, agent, count) VALUES ($day, $outcome, $country, $tz, $lang, $agent, 1)
                ON CONFLICT (day, outcome, country, tz, lang, agent) DO UPDATE SET count = count + 1
                """, ("$day", Today()), ("$outcome", outcome), ("$country", Country(request)), ("$tz", tz), ("$lang", lang), ("$agent", agent));
    }

    private void RecordNotFound(string path, bool bot, string? id, bool self)
    {
        var trimmed = Trim(path, 200);
        if (!_notFoundPaths.Keep(Today(), trimmed))
            trimmed = Overflow;
        lock (_gate)
            Execute("""
                INSERT INTO not_found (day, path, bot, hits) VALUES ($day, $path, $bot, 1)
                ON CONFLICT (day, path, bot) DO UPDATE SET hits = hits + 1
                """, ("$day", Today()), ("$path", trimmed), ("$bot", bot ? 1 : 0));
        _notFound.Add(1, Mark(new TagList { { "url.path", trimmed }, { "client.kind", bot ? "bot" : "person" } }, id, self));
    }

    private void RecordSearch(string query, int results, string id, bool self)
    {
        if (!_searchQueries.Keep(Today(), query))
            query = Overflow;
        lock (_gate)
            Execute("""
                INSERT INTO searches (day, query, results, count) VALUES ($day, $query, $results, 1)
                ON CONFLICT (day, query) DO UPDATE SET results = excluded.results, count = count + 1
                """, ("$day", Today()), ("$query", query), ("$results", results));
        _searches.Add(1, Mark(new TagList { { "search.query", query }, { "search.results", results }, { "counting", "js" } }, id, self));
    }

    private void RecordClick(string path, string kind, string host, string url, string id, bool self)
    {
        if (!_clickLinks.Keep(Today(), $"{host}\n{url}"))
            (host, url) = (Overflow, "");
        lock (_gate)
            Execute("""
                INSERT INTO clicks (day, path, kind, host, count) VALUES ($day, $path, $kind, $host, 1)
                ON CONFLICT (day, path, kind, host) DO UPDATE SET count = count + 1
                """, ("$day", Today()), ("$path", path), ("$kind", kind), ("$host", host));
        var tags = new TagList { { "link.kind", kind }, { "link.host", host }, { "page.path", path } };
        if (url.Length > 0)
            tags.Add("link.url", url);
        _clicks.Add(1, Mark(tags, id, self));
    }

    private void RecordUi(string path, string slot, string part, string target, string id, bool self)
    {
        if (!_uiTargets.Keep(Today(), target))
            target = Overflow;
        lock (_gate)
            Execute("""
                INSERT INTO ui_clicks (day, path, slot, part, target, count) VALUES ($day, $path, $slot, $part, $target, 1)
                ON CONFLICT (day, path, slot, part, target) DO UPDATE SET count = count + 1
                """, ("$day", Today()), ("$path", path), ("$slot", slot), ("$part", part), ("$target", target));
        _uiClicks.Add(1, Mark(new TagList
        {
            { "page.type", PageType(path) }, { "page.path", path }, { "ui.slot", slot }, { "ui.part", part }, { "ui.target", target },
        }, id, self));
    }

    private void RecordDepth(string path, int depth, int? body, string id, bool self)
    {
        lock (_gate)
        {
            Execute("""
                INSERT INTO read_depth (day, path, depth, count) VALUES ($day, $path, $depth, 1)
                ON CONFLICT (day, path, depth) DO UPDATE SET count = count + 1
                """, ("$day", Today()), ("$path", path), ("$depth", depth));
            if (body is { } b)
                Execute("""
                    INSERT INTO read_body (day, path, depth, count) VALUES ($day, $path, $depth, 1)
                    ON CONFLICT (day, path, depth) DO UPDATE SET count = count + 1
                    """, ("$day", Today()), ("$path", path), ("$depth", b));
        }
        var tags = new TagList { { "page.path", path }, { "read.depth", depth } };
        if (body is { } value)
            tags.Add("read.body", value);
        _depth.Add(1, Mark(tags, id, self));
    }

    // Grafana 대시보드가 page.path·visitor.id로 독자별·기사별 활성 시간을 보인다.
    private void RecordActive(string path, int seconds, string id, bool self)
    {
        lock (_gate)
            Execute("""
                INSERT INTO active_time (day, path, visitor, seconds) VALUES ($day, $path, $visitor, $seconds)
                ON CONFLICT (day, path, visitor) DO UPDATE SET seconds = seconds + excluded.seconds
                """, ("$day", Today()), ("$path", path), ("$visitor", id), ("$seconds", seconds));
        _active.Add(seconds, Mark(new TagList { { "page.type", PageType(path) }, { "page.path", path } }, id, self));
    }

    public (int Today, int Week) VisitorCounts(TimeZoneInfo zone)
    {
        if (zone.Id == Kst.Zone.Id)
        {
            var counts = Counts();
            return (counts.Daily, counts.Weekly);
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var key = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (_gate)
        {
            if (_zoneCounts.TryGetValue(zone.Id, out var cached) && cached.Today == key && cached.Version == _version)
                return (cached.Daily, cached.Weekly);
            var daySince = Midnight(today, zone);
            var weekSince = Midnight(today.AddDays(-(WeekDays - 1)), zone);
            using var count = Command("""
                SELECT (SELECT COUNT(DISTINCT visitor) FROM visits WHERE day >= $dayFrom AND last_at >= $daySince AND verified = 1),
                       (SELECT COUNT(DISTINCT visitor) FROM visits WHERE day >= $weekFrom AND last_at >= $weekSince AND verified = 1)
                """,
                ("$dayFrom", KstDate(daySince)), ("$daySince", daySince.ToUnixTimeSeconds()),
                ("$weekFrom", KstDate(weekSince)), ("$weekSince", weekSince.ToUnixTimeSeconds()));
            using var row = count.ExecuteReader();
            row.Read();
            var counts = (Today: key, Version: _version, Daily: row.GetInt32(0), Weekly: row.GetInt32(1));
            _zoneCounts[zone.Id] = counts;
            return (counts.Daily, counts.Weekly);
        }
    }

    private (string Today, long Version, int Daily, int Weekly, int SelfDaily, int SelfWeekly) Counts()
    {
        var today = Today();
        lock (_gate)
        {
            if (_prunedDay != today)
                Prune(today);
            if (_counts.Today != today || _counts.Version != _version)
            {
                using var count = Command("""
                    SELECT (SELECT COUNT(*) FROM visits WHERE day = $today AND verified = 1),
                           (SELECT COUNT(DISTINCT visitor) FROM visits WHERE day BETWEEN $from AND $today AND verified = 1),
                           (SELECT COUNT(*) FROM visits WHERE day = $today AND verified = 1 AND visitor IN (SELECT visitor FROM owners)),
                           (SELECT COUNT(DISTINCT visitor) FROM visits WHERE day BETWEEN $from AND $today AND verified = 1
                                                                            AND visitor IN (SELECT visitor FROM owners))
                    """, ("$today", today), ("$from", Day(today).AddDays(-(WeekDays - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                using var row = count.ExecuteReader();
                row.Read();
                _counts = (today, _version, row.GetInt32(0), row.GetInt32(1), row.GetInt32(2), row.GetInt32(3));
            }
            return _counts;
        }
    }

    private void Prune(string today)
    {
        string Cutoff(int days) => Day(today).AddDays(-days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            Execute("DELETE FROM visits WHERE day < $cutoff", ("$cutoff", Cutoff(VisitRetentionDays)));
            foreach (var table in DetailTables)
                Execute($"DELETE FROM {table} WHERE day < $cutoff", ("$cutoff", Cutoff(DetailRetentionDays)));
            _prunedDay = today;
        }
        catch (SqliteException)
        {
        }
    }

    private const string RepoUrl = "https://github.com/hyeonjinyoon/hacker-news-paper";

    public IResult OpenRepo(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Robots-Tag"] = "noindex";
        var from = http.Request.Query["from"].ToString();
        var agent = http.Request.Headers.UserAgent.ToString();
        if (PublicAddress(http) is not null && IsPerson(agent) && http.Request.Cookies[CookieName] is { } id && IdPattern().IsMatch(id)
            && from.Length <= 200 && IsKnownPage(from))
        {
            try
            {
                RecordClick(from, "external", "github.com", RepoUrl, id, _owners.Contains(id));
            }
            catch (SqliteException)
            {
            }
        }
        return Results.Redirect(RepoUrl);
    }

    public bool VisitedBefore(HttpContext http, string day)
    {
        if (http.Request.Cookies[CookieName] is not { } id || !IdPattern().IsMatch(id))
            return false;
        try
        {
            lock (_gate)
            {
                using var select = Command("SELECT 1 FROM visits WHERE visitor = $visitor AND day < $day LIMIT 1", ("$visitor", id), ("$day", day));
                return select.ExecuteScalar() is not null;
            }
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    // 내 기기도 기록은 그대로 하고 지표에 표시만 붙인다(빼는 건 대시보드가 한다). 사이트에 보이는 방문자 수는 일부러 내 기기도 센다.
    public bool IsOwnerKey(string? text) =>
        _ownerKey.Length > 0 && text is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(text.Trim().ToLowerInvariant()), Encoding.UTF8.GetBytes(_ownerKey.ToLowerInvariant()));

    public IResult Register(HttpContext http)
    {
        if (!IsOwnerKey(http.Request.Query["key"].ToString()))
            return Results.NotFound();
        // 방문자 쿠키는 사이트 도메인에 붙어야 하므로 Cloudflare를 거친 요청만 받는다.
        if (PublicAddress(http) is not { } address)
            return Results.Text("news.uvucorp.com 주소로 열어야 등록할 수 있습니다.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);

        var id = Identify(http, address, http.Request.Headers.UserAgent.ToString());
        var off = http.Request.Query.ContainsKey("off");
        lock (_gate)
        {
            if (off)
                Execute("DELETE FROM owners WHERE visitor = $visitor", ("$visitor", id));
            else
                Execute("INSERT OR IGNORE INTO owners (visitor, since) VALUES ($visitor, $now)",
                    ("$visitor", id), ("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            _owners = LoadOwners();
            _version++;
        }

        SetVisitorCookie(http.Response, id);
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Robots-Tag"] = "noindex";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        var message = off
            ? "이 브라우저를 내 기기에서 뺐습니다. 이제 이 브라우저의 방문도 대시보드에 나옵니다."
            : "이 브라우저를 내 기기로 등록했습니다. 방문 기록은 그대로 남고, 대시보드에서만 빠집니다.";
        return Results.Content($"""
            <!DOCTYPE html>
            <html lang="ko"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>내 기기</title></head>
            <body style="font: 16px/1.6 system-ui, sans-serif; max-width: 32rem; margin: 3rem auto; padding: 0 1rem">
            <p>{message}</p><p style="color: #666">방문자 ID {id}</p><p><a href="/">1면으로</a></p>
            </body></html>
            """, "text/html; charset=utf-8");
    }

    private FrozenSet<string> LoadOwners()
    {
        var owners = new List<string>();
        using var select = Command("SELECT visitor FROM owners");
        using var row = select.ExecuteReader();
        while (row.Read())
            owners.Add(row.GetString(0));
        return owners.ToFrozenSet(StringComparer.Ordinal);
    }

    private void CreateSchema()
    {
        Execute("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS visits (
                day TEXT NOT NULL, visitor TEXT NOT NULL, first_at INTEGER NOT NULL, last_at INTEGER NOT NULL, views INTEGER NOT NULL,
                PRIMARY KEY (day, visitor)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS page_views (
                day TEXT NOT NULL, path TEXT NOT NULL, visitor TEXT NOT NULL, views INTEGER NOT NULL,
                PRIMARY KEY (day, path, visitor)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS crawls (
                day TEXT NOT NULL, crawler TEXT NOT NULL, status INTEGER NOT NULL, page_type TEXT NOT NULL, requests INTEGER NOT NULL,
                PRIMARY KEY (day, crawler, status, page_type)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS searches (
                day TEXT NOT NULL, query TEXT NOT NULL, results INTEGER NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY (day, query)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS not_found (
                day TEXT NOT NULL, path TEXT NOT NULL, bot INTEGER NOT NULL, hits INTEGER NOT NULL,
                PRIMARY KEY (day, path, bot)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS clicks (
                day TEXT NOT NULL, path TEXT NOT NULL, kind TEXT NOT NULL, host TEXT NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY (day, path, kind, host)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS ui_clicks (
                day TEXT NOT NULL, path TEXT NOT NULL, slot TEXT NOT NULL, part TEXT NOT NULL, target TEXT NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY (day, path, slot, part, target)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS read_depth (
                day TEXT NOT NULL, path TEXT NOT NULL, depth INTEGER NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY (day, path, depth)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS read_body (
                day TEXT NOT NULL, path TEXT NOT NULL, depth INTEGER NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY (day, path, depth)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS active_time (
                day TEXT NOT NULL, path TEXT NOT NULL, visitor TEXT NOT NULL, seconds INTEGER NOT NULL,
                PRIMARY KEY (day, path, visitor)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS owners (visitor TEXT NOT NULL PRIMARY KEY, since INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS visitor_ips (
                day TEXT NOT NULL, visitor TEXT NOT NULL, ip TEXT NOT NULL, network TEXT NOT NULL,
                first_at INTEGER NOT NULL, last_at INTEGER NOT NULL, views INTEGER NOT NULL,
                PRIMARY KEY (day, visitor, ip)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS visitor_ips_by_network ON visitor_ips (network, day);
            CREATE TABLE IF NOT EXISTS view_beacons (
                day TEXT NOT NULL, outcome TEXT NOT NULL, country TEXT NOT NULL, tz TEXT NOT NULL, lang TEXT NOT NULL, agent TEXT NOT NULL,
                count INTEGER NOT NULL,
                PRIMARY KEY (day, outcome, country, tz, lang, agent)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS feed_fetches (
                day TEXT NOT NULL, lang TEXT NOT NULL, fetcher TEXT NOT NULL, reader TEXT NOT NULL, kind TEXT NOT NULL, agent TEXT NOT NULL,
                subscribers INTEGER, requests INTEGER NOT NULL, last_at INTEGER NOT NULL,
                PRIMARY KEY (day, lang, fetcher)) WITHOUT ROWID;
            """);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using (var info = Command("PRAGMA table_info(visits)"))
        using (var row = info.ExecuteReader())
        {
            while (row.Read())
                columns.Add(row.GetString(1));
        }
        foreach (var (column, type) in new[]
                 {
                     ("source", "TEXT"), ("device", "TEXT"), ("country", "TEXT"), ("revisit", "INTEGER"),
                     ("region", "TEXT"), ("region_code", "TEXT"), ("city", "TEXT"), ("ip_tz", "TEXT"), ("browser_tz", "TEXT"), ("lang", "TEXT"),
                     ("verified", "INTEGER"), ("agent", "TEXT"),
                 })
        {
            if (!columns.Contains(column))
                Execute($"ALTER TABLE visits ADD COLUMN {column} {type}");
        }
        Execute("CREATE INDEX IF NOT EXISTS visits_by_visitor ON visits (visitor, day)");
        Execute("""
            UPDATE visits SET verified = 1
            WHERE verified IS NULL AND browser_tz IS NOT NULL AND browser_tz != 'UTC' AND browser_tz NOT LIKE 'Etc/%'
            """);
    }

    private void ImportTextFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "????-??-??.txt"))
        {
            var day = Path.GetFileNameWithoutExtension(path);
            var midnight = Midnight(Day(day), Kst.Zone).ToUnixTimeSeconds();
            using (var transaction = _db.BeginTransaction())
            {
                using var insert = Command("INSERT OR IGNORE INTO visits (day, visitor, first_at, last_at, views) VALUES ($day, $visitor, $at, $at, 1)",
                    ("$day", day), ("$at", midnight));
                insert.Transaction = transaction;
                var visitor = insert.Parameters.Add("$visitor", SqliteType.Text);
                foreach (var line in File.ReadLines(path))
                {
                    if (!IdPattern().IsMatch(line))
                        continue;
                    visitor.Value = line;
                    insert.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            File.Delete(path);
        }
    }

    private SqliteCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }

    private string Hash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var input = new byte[_salt.Length + bytes.Length];
        _salt.CopyTo(input, 0);
        bytes.CopyTo(input, _salt.Length);
        return Convert.ToHexString(SHA256.HashData(input), 0, 8).ToLowerInvariant();
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];

    private static string Today() => Kst.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly Day(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
    {
        var start = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(start, zone.GetUtcOffset(start));
    }

    private static string KstDate(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, Kst.Zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
