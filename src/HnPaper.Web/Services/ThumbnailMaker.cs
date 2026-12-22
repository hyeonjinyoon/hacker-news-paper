using HnPaper.Web.Models;
using SkiaSharp;

namespace HnPaper.Web.Services;

/// <summary>
/// 원문 사이트의 og 이미지를 내려받아 WebP로 압축해 data/img/{date}/에 두 파일로 저장한다.
/// 사이트는 이 파일이 있으면 원문 서버 대신 직접 제공한다(용량·대기 시간이 준다).
/// 압축하지 못한 이미지(SVG, AVIF 등 디코딩할 수 없는 형식, WebP 한계 16383px을 넘는 이미지)는 건너뛰고, 사이트는 원본 주소를 그대로 쓴다.
/// </summary>
public sealed class ThumbnailMaker(HttpClient http, PaperOptions options, BrowserFetcher? browser = null)
{
    public const int SmallWidth = 800;
    /// <summary>파일 이름에 붙는 형식 버전. 크기·품질 규칙을 바꾸면 올려서 브라우저·CDN에 캐시된 옛 이미지를 피한다.</summary>
    public const string Version = "v6";
    // 사진은 84로 충분하지만, 글자·선이 많은 PNG·GIF(슬라이드, 로고, 화면 캡처)는 압축 티가 잘 나서 92로 둔다.
    private const int PhotoQuality = 84;
    private const int GraphicQuality = 92;
    private const int SmallQualityDrop = 10;
    private const int MaxDownloadBytes = 20 * 1024 * 1024;
    private const int MaxWebpSide = 16383;
    private const double TransparentShare = 0.01;
    private static readonly SKColor[] Backings = [new(0xF4, 0xF4, 0xF4), new(0x1E, 0x1E, 0x1E)];
    private const int WideLogoLength = 600;
    private int _fromBrowser;

    public int FromBrowser => _fromBrowser;

    public async Task<(int Made, int Skipped)> MakeAllAsync(RawEdition edition, CancellationToken ct)
    {
        int made = 0, skipped = 0;
        await Parallel.ForEachAsync(edition.Stories.Where(s => s.Image is not null),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (story, token) =>
            {
                if (await MakeAsync(edition.Date, story, token))
                    Interlocked.Increment(ref made);
                else
                    Interlocked.Increment(ref skipped);
            });
        return (made, skipped);
    }

    private async Task<bool> MakeAsync(string date, RawStory story, CancellationToken ct)
    {
        if (await DownloadAsync(story.Image!, ct) is { } downloaded && Make(date, story.Id, downloaded))
            return true;
        if (browser is not null && Uri.TryCreate(story.Image, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && await browser.FetchBytesAsync(uri, MaxDownloadBytes, ct) is { } opened && Make(date, story.Id, opened))
        {
            Interlocked.Increment(ref _fromBrowser);
            return true;
        }
        return ReadOlderVersion(date, story.Id) is { } older && Make(date, story.Id, older);
    }

    private bool Make(string date, long id, byte[] bytes)
    {
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null)
                return false;
            using var decoded = SKBitmap.Decode(codec);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
                return false;

            var icon = LooksLikeIcon(decoded.Width, decoded.Height) && Math.Max(decoded.Width, decoded.Height) < WideLogoLength;
            var backing = codec.Info.AlphaType == SKAlphaType.Opaque || icon ? null : PickBacking(decoded);
            using var baked = backing is { } color ? Bake(decoded, color) : null;
            var original = baked ?? decoded;
            var quality = baked is not null || codec.EncodedFormat is SKEncodedImageFormat.Png or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Bmp
                ? GraphicQuality
                : PhotoQuality;

            using var image = SKImage.FromBitmap(original);
            using var encoded = image.Encode(SKEncodedImageFormat.Webp, quality);
            if (encoded is null)
                return false;

            // 원본이 이미 WebP인데 다시 압축해도 작아지지 않으면 화질만 잃으므로 원본을 그대로 둔다.
            var full = baked is null && codec.EncodedFormat == SKEncodedImageFormat.Webp && encoded.Size >= bytes.Length
                ? bytes
                : encoded.ToArray();
            var small = Shrink(original, SmallWidth, quality - SmallQualityDrop) ?? full;

            Directory.CreateDirectory(Path.GetDirectoryName(options.ThumbPath(date, id))!);
            Write(options.ThumbPath(date, id), full);
            Write(options.ThumbPath(date, id, SmallWidth), small);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static (int Width, int Height)? ReadSize(string path)
    {
        try
        {
            using var codec = SKCodec.Create(path);
            return codec is { Info.Width: > 0, Info.Height: > 0 } ? (codec.Info.Width, codec.Info.Height) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool LooksLikeIcon(int width, int height)
    {
        var (shorter, longer) = (Math.Min(width, height), Math.Max(width, height));
        return shorter < 200 || (longer <= 512 && longer * 10 <= shorter * 11);
    }

    private static byte[]? Shrink(SKBitmap original, int boxWidth, int quality)
    {
        var (cropWidth, cropHeight) = original.Width * 9 > original.Height * 16
            ? (Math.Max(1, (int)Math.Round(original.Height * 16 / 9.0)), original.Height)
            : (original.Width, Math.Max(1, (int)Math.Round(original.Width * 9 / 16.0)));
        var width = Math.Min(boxWidth, cropWidth);
        var height = Math.Max(1, (int)Math.Round(cropHeight * width / (double)cropWidth));
        if (width == original.Width && height == original.Height)
            return null;

        using var crop = new SKBitmap();
        if (!original.ExtractSubset(crop, SKRectI.Create((original.Width - cropWidth) / 2, (original.Height - cropHeight) / 2, cropWidth, cropHeight)))
            return null;
        using var resized = crop.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKCubicResampler.CatmullRom));
        if (resized is null)
            return null;
        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Webp, quality);
        return data?.ToArray();
    }

    private static SKColor? PickBacking(SKBitmap bitmap)
    {
        var scale = Math.Min(1.0, 256.0 / Math.Max(bitmap.Width, bitmap.Height));
        var info = bitmap.Info.WithSize(Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale)));
        using var sample = bitmap.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (sample is null)
            return null;

        var backingLuminance = Array.ConvertAll(Backings, Luminance);
        var legible = new int[Backings.Length];
        var transparent = 0;
        foreach (var pixel in sample.Pixels)
        {
            if (pixel.Alpha < 250)
                transparent++;
            if (pixel.Alpha < 128)
                continue;
            var luminance = Luminance(pixel);
            for (var i = 0; i < Backings.Length; i++)
            {
                var (light, dark) = luminance > backingLuminance[i] ? (luminance, backingLuminance[i]) : (backingLuminance[i], luminance);
                if ((light + 0.05) / (dark + 0.05) >= 3)
                    legible[i]++;
            }
        }
        if (transparent < sample.Width * sample.Height * TransparentShare)
            return null;
        return legible[1] > legible[0] ? Backings[1] : Backings[0];
    }

    internal static double Luminance(SKColor color)
    {
        static double Linear(byte channel)
        {
            var c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.Red) + 0.7152 * Linear(color.Green) + 0.0722 * Linear(color.Blue);
    }

    private static SKBitmap Bake(SKBitmap original, SKColor backing)
    {
        var fit = Math.Max(original.Width / 0.8, original.Height / 0.6 * 16 / 9);
        var width = Math.Min(MaxWebpSide, (int)Math.Ceiling(fit));
        var height = width * 9 / 16;
        var scale = Math.Min(1.0, width / fit);
        var drawWidth = Math.Max(1, (int)Math.Round(original.Width * scale));
        var drawHeight = Math.Max(1, (int)Math.Round(original.Height * scale));

        var baked = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(baked);
        canvas.Clear(backing);
        using var image = SKImage.FromBitmap(original);
        var dest = SKRectI.Create((width - drawWidth) / 2, (height - drawHeight) / 2, drawWidth, drawHeight);
        canvas.DrawImage(image, dest, new SKSamplingOptions(SKCubicResampler.CatmullRom));
        return baked;
    }

    /// <summary>다 쓴 뒤에 이름을 바꿔, 사이트가 반쯤 쓴 파일을 읽지 않게 한다.</summary>
    private static void Write(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    private byte[]? ReadOlderVersion(string date, long id)
    {
        var current = options.ThumbPath(date, id);
        var dir = Path.GetDirectoryName(current)!;
        if (!Directory.Exists(dir))
            return null;
        var older = Directory.EnumerateFiles(dir, $"{id}-v*.webp")
            .Where(f => Path.GetFileName(f) != Path.GetFileName(current))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return older is null ? null : File.ReadAllBytes(older);
    }

    private async Task<byte[]?> DownloadAsync(string url, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxDownloadBytes)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxDownloadBytes)
                    return null;
            }
            return buffer.ToArray();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
