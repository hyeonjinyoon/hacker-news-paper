using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HnPaper.Web.Models;
using SkiaSharp;

namespace HnPaper.Web.Services;

public sealed class OgImageMaker(PaperOptions options, GradientLibrary gradients)
{
    /// <summary>그리는 규칙을 바꾸면 올린다. key에 들어가므로 저장해 둔 옛 이미지 대신 새로 그린다.</summary>
    private const string Version = "v3";
    private const int KeyLength = 12;
    public const int Width = 1200;
    public const int Height = 630;
    private const int Quality = 90;

    private static readonly SKColor Fg = SKColor.Parse("#111111");
    private static readonly SKColor Sub = SKColor.Parse("#5a5a5a");
    private static readonly SKColor Muted = SKColor.Parse("#767676");
    private static readonly SKColor Line = SKColor.Parse("#e5e5e5");
    private static readonly SKColor Placeholder = SKColor.Parse("#f4f4f4");

    private static readonly SKTypeface ExtraBold = LoadFont("Pretendard-ExtraBold.otf", SKFontStyleWeight.ExtraBold);
    private static readonly SKTypeface Bold = LoadFont("Pretendard-Bold.otf", SKFontStyleWeight.Bold);
    private static readonly SKTypeface SemiBold = LoadFont("Pretendard-SemiBold.otf", SKFontStyleWeight.SemiBold);
    // Pretendard에 없는 글자(한자, 가나, 이모지 등)를 대신 그릴 시스템 글꼴. 같은 한자도 언어마다 글자 모양이 달라
    // (直·骨·今 등) 지면 언어에 맞는 글꼴을 고른다.
    private static readonly ConcurrentDictionary<(SKTypeface, string, int), SKTypeface> Fallbacks = new();

    private static readonly int[] TitleSizes = [64, 60, 56, 52, 48, 44, 40];
    private const float TitleLineHeight = 1.32f;
    private static readonly System.Buffers.SearchValues<char> WordBreaks = System.Buffers.SearchValues.Create("·/-–—");
    private static readonly System.Buffers.SearchValues<char> NoLineStart = System.Buffers.SearchValues.Create("、。，．！？：；）」』】》〉”’…ーぁぃぅぇぉっゃゅょァィゥェォッャュョ");
    private static readonly System.Buffers.SearchValues<char> LineEndForbidden = System.Buffers.SearchValues.Create("（「『【《〈“‘");

    public string Key(StoryView story)
    {
        var image = ImagePath(story);
        var stamp = image is null ? 0 : File.GetLastWriteTimeUtc(image).Ticks;
        var text = string.Join('\n', Version, story.Date, story.Raw.Rank, story.Title, story.Summary, story.Raw.Site,
            story.Raw.Points, story.Raw.Comments, image is null ? "" : Path.GetFileName(image), stamp);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..KeyLength];
    }

    public string GetOrCreate(StoryView story, string key)
    {
        var path = options.OgPath(story.Lang, story.Date, story.Raw.Id, key);
        if (File.Exists(path))
            return path;

        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var bytes = Render(story, ImagePath(story));

        // 다 쓴 뒤에 이름을 바꿔, 같은 이미지를 동시에 요청해도 반쯤 쓴 파일을 주지 않게 한다.
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);

        // 한국어 이름({id}-og-{key}.jpg)의 와일드카드에 다른 언어 이미지({id}-og-zh-{key}.jpg)도 걸리므로, 이름 길이로 이 언어 것만 고른다.
        var prefix = PaperOptions.OgFilePrefix(story.Lang, story.Raw.Id);
        foreach (var old in Directory.EnumerateFiles(dir, $"{prefix}*.jpg"))
        {
            if (old != path && Path.GetFileName(old).Length == prefix.Length + KeyLength + ".jpg".Length)
                File.Delete(old);
        }
        return path;
    }

    private string? ImagePath(StoryView story)
    {
        var thumb = options.ThumbPath(story.Date, story.Raw.Id);
        return story.HasImage && File.Exists(thumb) ? thumb : gradients.PathFor(story);
    }

    private static byte[] Render(StoryView story, string? imagePath)
    {
        const float left = 64, right = Width - 64, top = 168, bottom = 566, masthead = 100;

        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);

        var text = story.Lang.Text;
        var lang = story.Lang;
        Draw(canvas, "Hacker Newspaper", left, masthead, new TextStyle(ExtraBold, 46, Fg, lang, -0.045f));
        var rankStyle = new TextStyle(Bold, 24, Fg, lang);
        var rank = string.Format(text.Rank, story.Raw.Rank);
        var rankWidth = Measure(rank, rankStyle);
        Draw(canvas, rank, right - rankWidth, masthead, rankStyle);
        var dateStyle = new TextStyle(SemiBold, 22, Muted, lang);
        var date = DateOnly.ParseExact(story.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString(text.ShortDateEdition, CultureInfo.InvariantCulture);
        Draw(canvas, date, right - rankWidth - 12 - Measure(date, dateStyle), masthead, dateStyle);
        Fill(canvas, SKRect.Create(left, 124, right - left, 5), Fg);

        var image = SKRect.Create(right - 432, top, 432, 243);
        DrawCover(canvas, imagePath, image);
        var siteStyle = new TextStyle(Bold, 25, Fg, lang, -0.01f);
        Draw(canvas, Ellipsize(story.Raw.Site, siteStyle, image.Width), image.Left, image.Bottom + 48, siteStyle);
        var meta = new List<string>();
        if (story.Raw.Points is { } points)
            meta.Add($"▲ {points}");
        if (story.Raw.Comments is > 0 and var comments)
            meta.Add(string.Format(text.Comments, comments));
        if (meta.Count > 0)
            Draw(canvas, string.Join("   ", meta), image.Left, image.Bottom + 86, new TextStyle(SemiBold, 23, Muted, lang));

        Fill(canvas, SKRect.Create(image.Left - 24, top, 1, bottom - top), Line);

        var column = image.Left - 48 - left;
        var (lines, style) = FitTitle(story.Title, lang, column, bottom - top);
        var baseline = top + style.Size * 0.8f;
        foreach (var line in lines)
        {
            Draw(canvas, line, left, baseline, style);
            baseline += style.Size * TitleLineHeight;
        }

        if (story.Summary is { } summary)
        {
            var summaryStyle = new TextStyle(SemiBold, 27, Sub, lang, -0.02f);
            var lineHeight = summaryStyle.Size * 1.6f;
            var summaryTop = top + (lines.Count - 1) * style.Size * TitleLineHeight + style.Size + 36;
            var room = (int)((bottom - summaryTop - summaryStyle.Size) / lineHeight) + 1;
            if (room >= 2)
            {
                var summaryLines = Wrap(summary, summaryStyle, column);
                if (summaryLines.Count > room)
                {
                    summaryLines = summaryLines.Take(room).ToList();
                    summaryLines[^1] = Ellipsize(summaryLines[^1] + "…", summaryStyle, column);
                }
                baseline = summaryTop + summaryStyle.Size * 0.8f;
                foreach (var line in summaryLines)
                {
                    Draw(canvas, line, left, baseline, summaryStyle);
                    baseline += lineHeight;
                }
            }
        }

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, Quality);
        return data.ToArray();
    }

    private static (List<string> Lines, TextStyle Style) FitTitle(string title, Lang lang, float width, float height)
    {
        foreach (var size in TitleSizes)
        {
            var style = new TextStyle(Bold, size, Fg, lang, -0.03f);
            var lines = Wrap(title, style, width);
            if ((lines.Count - 1) * size * TitleLineHeight + size <= height)
                return (lang.IsDefault ? lines : Balance(title, style, width, lines), style);
        }

        var smallest = new TextStyle(Bold, TitleSizes[^1], Fg, lang, -0.03f);
        var maxLines = (int)((height - smallest.Size) / (smallest.Size * TitleLineHeight)) + 1;
        var kept = Wrap(title, smallest, width).Take(maxLines).ToList();
        kept[^1] = Ellipsize(kept[^1] + "…", smallest, width);
        return (kept, smallest);
    }

    private static List<string> Wrap(string text, TextStyle style, float width)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var (word, spaced) in style.Lang.IsDefault ? text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => (w, true)) : Units(text))
        {
            var candidate = line.Length == 0 ? word : spaced ? $"{line} {word}" : line + word;
            if (Measure(candidate, style) <= width)
            {
                line = candidate;
                continue;
            }
            if (line.Length > 0)
                lines.Add(line);
            line = word;
            while (Measure(line, style) > width)
            {
                var cut = FittingLength(line, style, width);
                var mark = line.AsSpan(0, cut - 1).LastIndexOfAny(WordBreaks);
                if (mark >= 0)
                    cut = mark + 1;
                lines.Add(line[..cut]);
                line = line[cut..];
            }
        }
        if (line.Length > 0)
            lines.Add(line);
        return lines;
    }

    private static IEnumerable<(string Text, bool Spaced)> Units(string text)
    {
        var unit = new StringBuilder();
        bool spaced = false, pendingSpace = false, lastWide = false, lastOpening = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (unit.Length > 0)
                    yield return (unit.ToString(), spaced);
                unit.Clear();
                pendingSpace = true;
                continue;
            }

            var wide = IsWide(rune);
            var first = rune.IsBmp ? (char)rune.Value : '\0';
            if (unit.Length == 0)
            {
                spaced = pendingSpace;
                pendingSpace = false;
            }
            else if ((lastWide || wide) && !lastOpening && !NoLineStart.Contains(first))
            {
                yield return (unit.ToString(), spaced);
                unit.Clear();
                spaced = false;
            }
            unit.Append(rune.ToString());
            lastWide = wide;
            lastOpening = LineEndForbidden.Contains(first);
        }
        if (unit.Length > 0)
            yield return (unit.ToString(), spaced);
    }

    // 한자, 가나, 전각 문장 부호. 이 글자들은 Pretendard에 있어도(「」、。 등) 폭이 좁은 한국어용 모양이라 지면 언어의 시스템 글꼴로 그린다.
    private static bool IsWide(Rune rune) =>
        rune.Value is >= 0x2E80 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF or >= 0x20000;

    private static List<string> Balance(string text, TextStyle style, float width, List<string> lines)
    {
        if (lines.Count < 2)
            return lines;
        var (low, high) = (width / 2, width);
        for (var i = 0; i < 8; i++)
        {
            var middle = (low + high) / 2;
            var candidate = Wrap(text, style, middle);
            if (candidate.Count == lines.Count)
                (lines, high) = (candidate, middle);
            else
                low = middle;
        }
        return lines;
    }

    private static string Ellipsize(string text, TextStyle style, float width)
    {
        if (Measure(text, style) <= width)
            return text;
        var body = text.TrimEnd('…');
        var cut = FittingLength(body, style, width - Measure("…", style));
        return body[..cut].TrimEnd() + "…";
    }

    private static int FittingLength(string text, TextStyle style, float width)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var next = length + rune.Utf16SequenceLength;
            if (length > 0 && Measure(text[..next], style) > width)
                break;
            length = next;
        }
        return length;
    }

    private sealed record TextStyle(SKTypeface Typeface, float Size, SKColor Color, Lang Lang, float Tracking = 0);

    private static float Measure(string text, TextStyle style) => Draw(null, text, 0, 0, style);

    private static float Draw(SKCanvas? canvas, string text, float x, float y, TextStyle style)
    {
        using var paint = new SKPaint { Color = style.Color, IsAntialias = true };
        var primary = NewFont(style.Typeface, style.Size);
        var fonts = new Dictionary<SKTypeface, SKFont> { [style.Typeface] = primary };
        try
        {
            var start = x;
            foreach (var rune in text.EnumerateRunes())
            {
                var typeface = rune.Value == ' ' || primary.ContainsGlyph(rune.Value) && (style.Lang.IsDefault || !IsWide(rune))
                    ? style.Typeface
                    : Fallbacks.GetOrAdd((style.Typeface, style.Lang.HtmlLang, rune.Value), key =>
                        SKFontManager.Default.MatchCharacter(null, key.Item1.FontStyle, [key.Item2], key.Item3) ?? key.Item1);
                if (!fonts.TryGetValue(typeface, out var font))
                    fonts[typeface] = font = NewFont(typeface, style.Size);
                var glyph = rune.ToString();
                canvas?.DrawText(glyph, x, y, SKTextAlign.Left, font, paint);
                x += font.MeasureText(glyph) + style.Tracking * style.Size;
            }
            return x - start;
        }
        finally
        {
            foreach (var font in fonts.Values)
                font.Dispose();
        }
    }

    private static SKFont NewFont(SKTypeface typeface, float size) =>
        new(typeface, size) { Subpixel = true, Edging = SKFontEdging.Antialias };

    private static void DrawCover(SKCanvas canvas, string? path, SKRect box)
    {
        Fill(canvas, box, Placeholder);
        if (path is null)
            return;

        SKImage? image;
        try
        {
            image = SKImage.FromEncodedData(File.ReadAllBytes(path));
        }
        catch (IOException)
        {
            return;
        }
        if (image is null)
            return;

        using (image)
        {
            var scale = Math.Max(box.Width / image.Width, box.Height / image.Height);
            var width = box.Width / scale;
            var height = box.Height / scale;
            var source = SKRect.Create((image.Width - width) / 2, (image.Height - height) / 2, width, height);
            canvas.DrawImage(image, source, box, new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
    }

    private static void Fill(SKCanvas canvas, SKRect rect, SKColor color)
    {
        using var paint = new SKPaint { Color = color };
        canvas.DrawRect(rect, paint);
    }

    private static SKTypeface LoadFont(string file, SKFontStyleWeight weight)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fonts", file);
        return (File.Exists(path) ? SKFontManager.Default.CreateTypeface(path) : null)
            ?? SKFontManager.Default.MatchFamily(null, new SKFontStyle(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright))
            ?? SKTypeface.Default;
    }
}
