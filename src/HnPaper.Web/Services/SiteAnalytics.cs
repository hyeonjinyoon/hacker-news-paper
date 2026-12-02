using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace HnPaper.Web.Services;

public sealed partial class SiteAnalytics : IDisposable
{
    public const string MeterName = "HnPaper.Web";
    public const string TitleItem = "analytics.title";
    public const string SearchItem = "analytics.search";

    private const int WeekDays = 7;
    private const string CookieName = "hnp_vid";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(400);

    private readonly byte[] _salt;
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();
    private long _version;
    private (string Today, long Version, int Daily, int Weekly) _counts = ("", -1, 0, 0);

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _visitors;
    private readonly Counter<long> _pageViews;
    private readonly Counter<long> _crawls;
    private readonly Counter<long> _searches;
    private readonly Counter<long> _notFound;
    private readonly Counter<long> _clicks;
    private readonly Counter<long> _depth;
    private readonly Counter<long> _env;

    public SiteAnalytics(PaperOptions options, IConfiguration configuration)
    {
        var directory = configuration["Paper:AnalyticsDirectory"] is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.Combine(options.DataDirectory, "visits");
        Directory.CreateDirectory(directory);

        var saltPath = Path.Combine(directory, ".salt");
        if (!File.Exists(saltPath))
        {
            File.WriteAllBytes(saltPath, RandomNumberGenerator.GetBytes(32));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(saltPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _salt = File.ReadAllBytes(saltPath);

        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "visits.db") }.ToString());
        _db.Open();
        CreateSchema();
        ImportTextFiles(directory);

        _visitors = _meter.CreateCounter<long>("hnpaper.visitors", "{visitor}", "그날 처음 온 방문자(순 방문자)");
        _pageViews = _meter.CreateCounter<long>("hnpaper.page.views", "{view}", "사람이 연 페이지");
        _crawls = _meter.CreateCounter<long>("hnpaper.crawler.requests", "{request}", "검색엔진·봇 요청");
        _searches = _meter.CreateCounter<long>("hnpaper.search.queries", "{query}", "사이트 안 검색");
        _notFound = _meter.CreateCounter<long>("hnpaper.not_found", "{request}", "404 응답");
        _clicks = _meter.CreateCounter<long>("hnpaper.outbound.clicks", "{click}", "바깥 링크 클릭");
        _depth = _meter.CreateCounter<long>("hnpaper.read.depth", "{page}", "기사 페이지를 떠날 때까지 내려 본 정도(%)");
        _env = _meter.CreateCounter<long>("hnpaper.visitors.env", "{visitor}", "방문자의 브라우저 시간대·언어(하루 한 번)");
        _meter.CreateObservableGauge("hnpaper.visitors.today", () => (long)VisitorCounts().Today, "{visitor}", "오늘 순 방문자");
        _meter.CreateObservableGauge("hnpaper.visitors.week", () => (long)VisitorCounts().Week, "{visitor}", "최근 7일 순 방문자");
    }

    public void Dispose()
    {
        _meter.Dispose();
        _db.Dispose();
    }

    [GeneratedRegex(@"bot|crawl|spider|slurp|archiver|externalhit|externalagent|preview|embed|scrap|fetch|monitor|uptime|lighthouse|headless|phantom|python|curl|wget|http-?client|okhttp|java/|axios|feed|rss|inspectiontool|google-|yeti|daum/|daumoa", RegexOptions.IgnoreCase)]
    private static partial Regex NotAPerson();

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex IdPattern();

    public async Task TrackAsync(HttpContext http, RequestDelegate next)
    {
        var address = PublicAddress(http);
        if (address is null || http.Request.Path.StartsWithSegments("/b"))
        {
            await next(http);
            return;
        }

        var agent = http.Request.Headers.UserAgent.ToString();
        var person = IsPerson(agent);
        var id = person && HttpMethods.IsGet(http.Request.Method) ? Identify(http, address, agent) : null;
        if (id is not null)
        {
            http.Response.OnStarting(() =>
            {
                if (IsPage(http.Response))
                    http.Response.Cookies.Append(CookieName, id, new CookieOptions
                    {
                        MaxAge = CookieLifetime,
                        HttpOnly = true,
                        Secure = true,
                        SameSite = SameSiteMode.Lax,
                        IsEssential = true,
                    });
                return Task.CompletedTask;
            });
        }

        await next(http);

        var path = http.Request.Path.Value ?? "/";
        var status = http.Response.StatusCode;
        try
        {
            if (!person)
                RecordCrawl(CrawlerName(agent), status, PageType(path));
            if (status == StatusCodes.Status404NotFound)
                RecordNotFound(path, bot: !person);
            if (id is not null && IsPage(http.Response))
            {
                RecordView(http, id, path, agent);
                if (http.Items[SearchItem] is (string query, int results))
                    RecordSearch(query, results);
            }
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
        if (PublicAddress(http) is null || !IsPerson(http.Request.Headers.UserAgent.ToString()))
            return StatusCodes.Status204NoContent;
        if (http.Request.ContentLength is > 2048)
            return StatusCodes.Status400BadRequest;

        Beacon? beacon;
        try
        {
            beacon = await JsonSerializer.DeserializeAsync<Beacon>(http.Request.Body, BeaconJson);
        }
        catch (JsonException)
        {
            return StatusCodes.Status400BadRequest;
        }
        if (beacon?.Path is not { } path || path.Length > 200 || PageType(path) is "other")
            return StatusCodes.Status400BadRequest;

        try
        {
            switch (beacon.T)
            {
                case "click" when beacon.Kind is "original" or "hn" or "external"
                                  && beacon.Host is { Length: > 0 and <= 100 } host && HostPattern().IsMatch(host):
                    RecordClick(path, beacon.Kind, host.ToLowerInvariant());
                    return StatusCodes.Status204NoContent;
                case "depth" when beacon.Depth is 0 or 25 or 50 or 75 or 100 && PageType(path) == "story":
                    RecordDepth(path, beacon.Depth.Value);
                    return StatusCodes.Status204NoContent;
                case "env" when beacon.Tz is { Length: > 0 and <= 40 } tz && TimeZonePattern().IsMatch(tz)
                                && beacon.Lang is { Length: > 0 and <= 35 } lang && LanguagePattern().IsMatch(lang)
                                && http.Request.Cookies[CookieName] is { } visitor && IdPattern().IsMatch(visitor):
                    RecordEnvironment(visitor, tz, lang);
                    return StatusCodes.Status204NoContent;
                default:
                    return StatusCodes.Status400BadRequest;
            }
        }
        catch (SqliteException)
        {
            return StatusCodes.Status503ServiceUnavailable;
        }
    }

    private sealed record Beacon(string? T, string? Path, string? Kind, string? Host, int? Depth, string? Tz, string? Lang);
    private static readonly JsonSerializerOptions BeaconJson = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^[A-Za-z0-9.-]+$")]
    private static partial Regex HostPattern();
    [GeneratedRegex(@"^[A-Za-z]+(/[A-Za-z0-9_+-]+){0,2}$")]
    private static partial Regex TimeZonePattern();
    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*$")]
    private static partial Regex LanguagePattern();

    private static bool IsPerson(string agent) =>
        agent.Contains("Mozilla/", StringComparison.Ordinal) && !NotAPerson().IsMatch(agent);

    private string Identify(HttpContext http, string address, string agent)
    {
        if (http.Request.Cookies[CookieName] is { } cookie && IdPattern().IsMatch(cookie))
            return cookie;
        return Hash(address + "\n" + agent);
    }

    private static bool IsPage(HttpResponse response) =>
        response.StatusCode == StatusCodes.Status200OK
        && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;

    private static string? PublicAddress(HttpContext http)
    {
        var remote = http.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote))
            return null;
        return http.Request.Headers["CF-Connecting-IP"].ToString() is { Length: > 0 } forwarded ? forwarded : null;
    }

    [GeneratedRegex(@"^/\d{4}-\d{2}-\d{2}/?$")]
    private static partial Regex EditionPath();
    [GeneratedRegex(@"^/\d{4}-\d{2}-\d{2}/\d+/?$")]
    private static partial Regex StoryPath();
    [GeneratedRegex(@"^/\d{4}-\d{2}-\d{2}/\d+/og\.jpg$")]
    private static partial Regex OgPath();

    private static string PageType(string path) => path switch
    {
        "/" => "front",
        "/search" => "search",
        "/editions" => "editions",
        "/sitemap.xml" => "sitemap",
        "/robots.txt" => "robots",
        _ when EditionPath().IsMatch(path) => "edition",
        _ when StoryPath().IsMatch(path) => "story",
        _ when OgPath().IsMatch(path) => "og-image",
        _ => "other",
    };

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

    private static string Source(HttpRequest request, string agent)
    {
        if (request.Query["utm_source"].ToString().ToLowerInvariant() is { Length: > 0 } utm && UtmPattern().IsMatch(utm))
            return utm;
        if (!Uri.TryCreate(request.Headers.Referer.ToString(), UriKind.Absolute, out var referer))
            return agent.Contains("KAKAOTALK", StringComparison.OrdinalIgnoreCase) ? "kakaotalk" : "direct";
        var host = referer.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];
        if (host == request.Host.Host.ToLowerInvariant() || host.EndsWith("uvucorp.com", StringComparison.Ordinal))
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

    private static string Country(HttpRequest request) =>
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

    private void RecordView(HttpContext http, string id, string path, string agent)
    {
        var request = http.Request;
        var device = Device(agent);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var today = Today();
        var location = IpLocation(request);
        bool firstToday;
        var returning = false;
        string source;
        string country;
        lock (_gate)
        {
            using (var upsert = Command("""
                INSERT INTO visits (day, visitor, first_at, last_at, views, source, device, country, revisit, region, region_code, city, ip_tz)
                VALUES ($day, $visitor, $now, $now, 1, $source, $device, $country,
                        EXISTS (SELECT 1 FROM visits WHERE visitor = $visitor AND day < $day), $region, $regionCode, $city, $ipTz)
                ON CONFLICT (day, visitor) DO UPDATE SET last_at = excluded.last_at, views = views + 1
                RETURNING views, revisit, source, country
                """, ("$day", today), ("$visitor", id), ("$now", now), ("$source", Source(request, agent)), ("$device", device),
                ("$country", Country(request)), ("$region", location.Region), ("$regionCode", location.RegionCode),
                ("$city", location.City), ("$ipTz", location.TimeZone)))
            using (var row = upsert.ExecuteReader())
            {
                row.Read();
                firstToday = row.GetInt64(0) == 1;
                returning = !row.IsDBNull(1) && row.GetInt64(1) == 1;
                source = row.IsDBNull(2) ? "unknown" : row.GetString(2);
                country = row.IsDBNull(3) ? "unknown" : row.GetString(3);
            }
            Execute("""
                INSERT INTO page_views (day, path, visitor, views) VALUES ($day, $path, $visitor, 1)
                ON CONFLICT (day, path, visitor) DO UPDATE SET views = views + 1
                """, ("$day", today), ("$path", Trim(path, 200)), ("$visitor", id));
            if (firstToday)
                _version++;
        }

        var title = http.Items[TitleItem] as string ?? "";
        _pageViews.Add(1, new("page.type", PageType(path)), new("page.path", Trim(path, 200)), new("page.title", title), new("device", device));
        if (firstToday)
            _visitors.Add(1, new TagList
            {
                { "source", source }, { "device", device }, { "country", country }, { "visitor.type", returning ? "returning" : "new" },
                { "region", location.Region }, { "region.code", location.RegionCode }, { "city", location.City },
            });
    }

    private void RecordCrawl(string crawler, int status, string pageType)
    {
        lock (_gate)
            Execute("""
                INSERT INTO crawls (day, crawler, status, page_type, requests) VALUES ($day, $crawler, $status, $type, 1)
                ON CONFLICT (day, crawler, status, page_type) DO UPDATE SET requests = requests + 1
                """, ("$day", Today()), ("$crawler", crawler), ("$status", status), ("$type", pageType));
        _crawls.Add(1, new("crawler.name", crawler), new("http.response.status_code", status), new("page.type", pageType));
    }

    private void RecordNotFound(string path, bool bot)
    {
        var trimmed = Trim(path, 200);
        lock (_gate)
            Execute("""
                INSERT INTO not_found (day, path, bot, hits) VALUES ($day, $path, $bot, 1)
                ON CONFLICT (day, path, bot) DO UPDATE SET hits = hits + 1
                """, ("$day", Today()), ("$path", trimmed), ("$bot", bot ? 1 : 0));
        _notFound.Add(1, new("url.path", trimmed), new("client.kind", bot ? "bot" : "person"));
    }

    private void RecordSearch(string query, int results)
    {
        lock (_gate)
            Execute("""
                INSERT INTO searches (day, query, results, count) VALUES ($day, $query, $results, 1)
                ON CONFLICT (day, query) DO UPDATE SET results = excluded.results, count = count + 1
                """, ("$day", Today()), ("$query", query), ("$results", results));
        _searches.Add(1, new("search.query", query), new("search.results", results));
    }

    private void RecordClick(string path, string kind, string host)
    {
        lock (_gate)
            Execute("""
                INSERT INTO clicks (day, path, kind, host, count) VALUES ($day, $path, $kind, $host, 1)
                ON CONFLICT (day, path, kind, host) DO UPDATE SET count = count + 1
                """, ("$day", Today()), ("$path", path), ("$kind", kind), ("$host", host));
        _clicks.Add(1, new("link.kind", kind), new("link.host", host), new("page.path", path));
    }

    private void RecordDepth(string path, int depth)
    {
        lock (_gate)
            Execute("""
                INSERT INTO read_depth (day, path, depth, count) VALUES ($day, $path, $depth, 1)
                ON CONFLICT (day, path, depth) DO UPDATE SET count = count + 1
                """, ("$day", Today()), ("$path", path), ("$depth", depth));
        _depth.Add(1, new("page.path", path), new("read.depth", depth));
    }

    private void RecordEnvironment(string visitor, string tz, string lang)
    {
        string ipCountry;
        lock (_gate)
        {
            using var update = Command("""
                UPDATE visits SET browser_tz = $tz, lang = $lang WHERE day = $day AND visitor = $visitor AND browser_tz IS NULL
                RETURNING country
                """, ("$tz", tz), ("$lang", lang), ("$day", Today()), ("$visitor", visitor));
            var result = update.ExecuteScalar();
            if (result is null)
                return;
            ipCountry = result as string is { Length: > 0 } code ? code : "unknown";
        }
        var tzCountry = TimeZoneCountries.GetValueOrDefault(tz, "unknown");
        var match = ipCountry == "unknown" || tzCountry == "unknown" ? "unknown" : ipCountry == tzCountry ? "same" : "different";
        _env.Add(1, new TagList
        {
            { "ip.country", ipCountry }, { "tz.country", tzCountry }, { "browser.timezone", tz },
            { "language", lang.Split('-')[0].ToLowerInvariant() }, { "location.match", match },
        });
    }

    public (int Today, int Week) VisitorCounts()
    {
        var today = Today();
        lock (_gate)
        {
            if (_counts.Today != today || _counts.Version != _version)
            {
                using var count = Command("""
                    SELECT (SELECT COUNT(*) FROM visits WHERE day = $today),
                           (SELECT COUNT(DISTINCT visitor) FROM visits WHERE day BETWEEN $from AND $today)
                    """, ("$today", today), ("$from", Day(today).AddDays(-(WeekDays - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                using var row = count.ExecuteReader();
                row.Read();
                _counts = (today, _version, row.GetInt32(0), row.GetInt32(1));
            }
            return (_counts.Daily, _counts.Weekly);
        }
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
            CREATE TABLE IF NOT EXISTS read_depth (
                day TEXT NOT NULL, path TEXT NOT NULL, depth INTEGER NOT NULL, count INTEGER NOT NULL,
                PRIMARY KEY (day, path, depth)) WITHOUT ROWID;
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
                 })
        {
            if (!columns.Contains(column))
                Execute($"ALTER TABLE visits ADD COLUMN {column} {type}");
        }
        Execute("CREATE INDEX IF NOT EXISTS visits_by_visitor ON visits (visitor, day)");
    }

    private void ImportTextFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "????-??-??.txt"))
        {
            var day = Path.GetFileNameWithoutExtension(path);
            var start = Day(day).ToDateTime(TimeOnly.MinValue);
            var midnight = new DateTimeOffset(start, Kst.Zone.GetUtcOffset(start)).ToUnixTimeSeconds();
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
}
