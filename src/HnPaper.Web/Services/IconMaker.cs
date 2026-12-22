using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HnPaper.Web.Models;
using SkiaSharp;

namespace HnPaper.Web.Services;

public sealed partial class IconMaker(HttpClient http, PaperOptions options)
{
    private const int Size = 64;
    private const int MinSide = 16;
    private const int MaxHtmlBytes = 512 * 1024;
    private const int MaxIconBytes = 1024 * 1024;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromDays(30);
    private static readonly SKColor[] PageBackgrounds = [SKColors.White, new(0x12, 0x12, 0x12)];

    public async Task<(int Made, int Missing)> MakeAllAsync(IEnumerable<RawStory> stories, CancellationToken ct)
    {
        var pages = new Dictionary<string, Uri>();
        foreach (var story in stories)
        {
            var url = PaperOptions.IconHost(story.Url) is null ? StoryView.HnItemUrl(story.Id) : story.Url;
            if (PaperOptions.IconHost(url) is { } host && !pages.ContainsKey(host) && Needed(host))
                pages[host] = new Uri(url);
        }

        Directory.CreateDirectory(options.IconDirectory);
        int made = 0, missing = 0;
        await Parallel.ForEachAsync(pages, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (page, token) =>
            {
                if (await MakeAsync(page.Key, page.Value, token))
                    Interlocked.Increment(ref made);
                else
                    Interlocked.Increment(ref missing);
            });
        return (made, missing);
    }

    private bool Needed(string host)
    {
        if (File.Exists(options.IconPath(host)))
            return false;
        var miss = options.IconMissPath(host);
        return !File.Exists(miss) || DateTime.UtcNow - File.GetLastWriteTimeUtc(miss) > RetryAfter;
    }

    private async Task<bool> MakeAsync(string host, Uri page, CancellationToken ct)
    {
        var candidates = new List<Uri>();
        if (await FetchHtmlAsync(page, ct) is { } fetched)
            candidates.AddRange(IconLinks(fetched.Html, fetched.Url));
        candidates.Add(new Uri(page, "/favicon.ico"));

        foreach (var candidate in candidates.Distinct())
        {
            if (await DownloadAsync(candidate, ct) is { } bytes && Render(bytes) is { } png)
            {
                Write(options.IconPath(host), png);
                File.Delete(options.IconMissPath(host));
                return true;
            }
        }
        File.WriteAllBytes(options.IconMissPath(host), []);
        return false;
    }

    private static IEnumerable<Uri> IconLinks(string html, Uri baseUri)
    {
        var found = new List<(int Rank, int Order, Uri Url)>();
        foreach (Match tag in LinkTag().Matches(html))
        {
            string rel = "", href = "", sizes = "", type = "";
            foreach (Match attr in Attribute().Matches(tag.Value))
            {
                var value = WebUtility.HtmlDecode(attr.Groups[2].Success ? attr.Groups[2].Value
                    : attr.Groups[3].Success ? attr.Groups[3].Value : attr.Groups[4].Value).Trim();
                switch (attr.Groups[1].Value.ToLowerInvariant())
                {
                    case "rel": rel = value.ToLowerInvariant(); break;
                    case "href": href = value; break;
                    case "sizes": sizes = value.ToLowerInvariant(); break;
                    case "type": type = value.ToLowerInvariant(); break;
                }
            }

            var tokens = rel.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var apple = tokens.Any(t => t.StartsWith("apple-touch-icon", StringComparison.Ordinal));
            if (!apple && !tokens.Contains("icon"))
                continue;
            if (href.Length == 0 || type.Contains("svg") || !Uri.TryCreate(baseUri, href, out var url)
                || url.Scheme is not ("http" or "https") || url.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                continue;

            var side = sizes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split('x') is [var w, _] && int.TryParse(w, out var n) ? n : 0)
                .DefaultIfEmpty(0)
                .Max();
            var rank = apple ? 3 : side >= 48 ? 0 : side >= 32 ? 1 : side == 0 ? 2 : 4;
            found.Add((rank, rank == 0 ? side : -side, url));
        }
        return found.OrderBy(f => f.Rank).ThenBy(f => f.Order).Select(f => f.Url);
    }

    private static byte[]? Render(byte[] bytes)
    {
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null)
                return null;
            using var decoded = SKBitmap.Decode(codec);
            if (decoded is null || decoded.Width < MinSide || decoded.Height < MinSide || Blank(decoded))
                return null;

            var longer = Math.Max(decoded.Width, decoded.Height);
            var side = Math.Min(Size, longer);
            var width = Math.Max(1, (int)Math.Round(decoded.Width * side / (double)longer));
            var height = Math.Max(1, (int)Math.Round(decoded.Height * side / (double)longer));
            using var image = SKImage.FromBitmap(decoded);
            using var square = Draw(image, side, width, height, null, 0);
            using var backed = PickBacking(square) is { } backing ? Draw(image, side, width, height, backing, side / 8) : null;
            using var output = SKImage.FromBitmap(backed ?? square);
            using var png = output.Encode(SKEncodedImageFormat.Png, 100);
            return png?.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool Blank(SKBitmap bitmap) => bitmap.Pixels.All(p => p.Alpha < 16);

    private static SKBitmap Draw(SKImage image, int side, int width, int height, SKColor? backing, int inset)
    {
        var scale = (side - 2f * inset) / side;
        var (w, h) = (width * scale, height * scale);
        var bitmap = new SKBitmap(new SKImageInfo(side, side, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(backing ?? SKColors.Transparent);
        canvas.DrawImage(image, SKRect.Create((side - w) / 2f, (side - h) / 2f, w, h),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return bitmap;
    }

    private static SKColor? PickBacking(SKBitmap bitmap)
    {
        var page = Array.ConvertAll(PageBackgrounds, ThumbnailMaker.Luminance);
        var legible = new int[page.Length];
        var solid = 0;
        foreach (var pixel in bitmap.Pixels)
        {
            if (pixel.Alpha < 200)
                continue;
            solid++;
            var luminance = ThumbnailMaker.Luminance(pixel);
            for (var i = 0; i < page.Length; i++)
            {
                var (light, dark) = luminance > page[i] ? (luminance, page[i]) : (page[i], luminance);
                if ((light + 0.05) / (dark + 0.05) >= 2)
                    legible[i]++;
            }
        }
        var hidden = Array.ConvertAll(legible, n => n < solid * 0.1);
        return hidden[1] && !hidden[0] ? PageBackgrounds[0]
            : hidden[0] && !hidden[1] ? PageBackgrounds[1]
            : null;
    }

    private async Task<(string Html, Uri Url)?> FetchHtmlAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.Contains("html") != true)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[MaxHtmlBytes];
            int total = 0, read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token)) > 0)
                total += read;
            return (Encoding.UTF8.GetString(buffer, 0, total), response.RequestMessage?.RequestUri ?? uri);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<byte[]?> DownloadAsync(Uri url, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxIconBytes)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxIconBytes)
                    return null;
            }
            return buffer.ToArray();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static void Write(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"([\w:-]+)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))")]
    private static partial Regex Attribute();
}
