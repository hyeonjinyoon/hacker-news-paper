using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using HnPaper.Web.Services;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.WebEncoders;
using Microsoft.Net.Http.Headers;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

if (args.Length > 0 && args[0] is "collect" or "collect-items" or "collect-thumbs" or "collect-icons" or "collect-fill" or "recollect" or "reuse" or "merge-comments" or "validate" or "read-page" or "og" or "validate-en"
    or "semantic-check" or "semantic-index" or "semantic-search")
    return await Cli.RunAsync(args);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddSingleton(PaperOptions.Resolve(builder.Configuration["Paper:DataDirectory"]));
builder.Services.AddSingleton<EditionStore>();
builder.Services.AddSingleton<GradientLibrary>();
builder.Services.AddSingleton<OgImageMaker>();
builder.Services.AddSingleton<SiteUrl>();
builder.Services.AddSingleton<SearchIndex>();
builder.Services.AddSingleton(sp => new SemanticIndex(
    sp.GetRequiredService<PaperOptions>(),
    sp.GetRequiredService<EditionStore>(),
    sp.GetRequiredService<ILogger<SemanticIndex>>(),
    builder.Configuration["Paper:EmbeddingModel"],
    enabled: builder.Configuration.GetValue("Paper:SemanticSearch", true)));
builder.Services.AddHostedService(sp => sp.GetRequiredService<SemanticIndex>());
builder.Services.AddSingleton<SiteAnalytics>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(SiteAnalytics.BeaconPolicy, SiteAnalytics.BeaconLimit);
});

if (!builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r.AddService(builder.Configuration["Paper:ServiceName"] is { Length: > 0 } name ? name : "hn-paper"))
        .WithMetrics(m => m
            .AddMeter(SiteAnalytics.MeterName, "Microsoft.AspNetCore.Hosting", "System.Runtime")
            .AddOtlpExporter((exporter, reader) =>
            {
                exporter.Endpoint = new Uri(builder.Configuration["Paper:OtlpEndpoint"] is { Length: > 0 } endpoint ? endpoint : "http://127.0.0.1:4319/v1/metrics");
                exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                reader.TemporalityPreference = MetricReaderTemporalityPreference.Delta;
                reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 60_000;
            }));
}

builder.Services.Configure<WebEncoderOptions>(o => o.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.All));

// HTML·CSS를 Brotli/Gzip으로 압축해 보낸다. 페이지에 비밀 정보가 없어 압축해도 안전하다.
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Append("application/rss+xml");
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

var app = builder.Build();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error");

app.UseResponseCompression();

// 정적 파일을 라우팅보다 먼저 처리해야 /favicon.svg 같은 한 단계 경로가 1면의 /{date?}에 잡히지 않는다.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var versioned = ctx.Context.Request.Query.ContainsKey("v");
        ctx.Context.Response.Headers.CacheControl = versioned
            ? "public, max-age=31536000, immutable"
            : "public, max-age=604800";
    },
});
var paper = app.Services.GetRequiredService<PaperOptions>();
Directory.CreateDirectory(paper.ThumbDirectory);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(paper.ThumbDirectory),
    RequestPath = "/thumbs",
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "public, max-age=2592000",
});
var analytics = app.Services.GetRequiredService<SiteAnalytics>();
if (!app.Environment.IsDevelopment())
{
    app.Use((http, next) => analytics.TrackAsync(http, next));
}
// 라우팅보다 먼저 언어 접두어(/cn)를 떼어, 아래의 페이지·og.jpg·/latest가 언어마다 따로 경로를 두지 않아도 되게 한다.
// 방문자 집계보다는 뒤에 둔다(집계는 접두어가 붙은 원래 경로를 적는다).
var editions = app.Services.GetRequiredService<EditionStore>();
app.Use((http, next) => LangRouting.HandleAsync(http, next, editions));
app.UseRouting();
app.UseRateLimiter();
app.MapRazorPages();
app.MapPost("/lang", LangRouting.ChooseAsync);

// 링크 미리보기를 만드는 서비스 가운데 HEAD로 먼저 확인하는 곳이 있어 HEAD도 받는다.
app.MapMethods("/{date}/{id:long}/og.jpg", [HttpMethods.Get, HttpMethods.Head], (string date, long id, string? v, HttpContext http, EditionStore store, OgImageMaker og) =>
{
    var story = store.Load(http.Language(), date)?.All.FirstOrDefault(s => s.Raw.Id == id);
    if (story is null)
        return Results.NotFound();

    var key = og.Key(story);
    http.Response.Headers.CacheControl = v == key ? "public, max-age=31536000, immutable" : "public, max-age=3600";
    return Results.File(og.GetOrCreate(story, key), "image/jpeg");
});

app.MapGet("/latest", (HttpContext http, EditionStore store) =>
{
    http.Response.Headers.CacheControl = "no-store";
    var lang = http.Language();
    var date = store.LatestDate(lang);
    return Results.Json(new { date, complete = date is not null && store.Load(lang, date)?.IsComplete(DateTime.UtcNow) == true });
});

app.MapPost("/b", analytics.BeaconAsync).RequireRateLimiting(SiteAnalytics.BeaconPolicy);
app.MapGet("/me", analytics.Register);
app.MapGet("/go/github", analytics.OpenRepo);

app.MapGet("/sitemap.xml", (HttpContext http, EditionStore store, SiteUrl site) =>
{
    http.Response.Headers.CacheControl = "public, max-age=3600";
    return Results.Text(Sitemap.Build(site.For(http.Request), store, paper), "application/xml; charset=utf-8");
});
app.MapGet("/feed.xml", (HttpContext http, EditionStore store, SiteUrl site, OgImageMaker og) =>
{
    var bytes = Encoding.UTF8.GetBytes(Feed.Build(site.For(http.Request), http.Language(), store, og, DateTime.UtcNow));
    http.Response.Headers.CacheControl = "public, max-age=900";
    return Results.Bytes(bytes, "application/rss+xml; charset=utf-8",
        entityTag: new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(bytes), 0, 8)}\""));
});
app.MapGet("/manifest.webmanifest", (HttpContext http) =>
{
    var lang = http.Language();
    http.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.Json(new
    {
        name = "Hacker Newspaper",
        short_name = "HN paper",
        lang = lang.HtmlLang,
        start_url = lang.Path("/"),
        scope = "/",
        display = "standalone",
        background_color = "#ffffff",
        theme_color = "#ffffff",
        icons = new[] { new { src = "/apple-touch-icon.png", sizes = "180x180", type = "image/png" } },
    }, contentType: "application/manifest+json");
});
app.MapGet("/robots.txt", (HttpContext http, SiteUrl site) =>
{
    http.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.Text($"User-agent: *\nAllow: /\nDisallow: /go/\n\nSitemap: {site.For(http.Request)}/sitemap.xml\n", "text/plain; charset=utf-8");
});

app.Run();
return 0;
