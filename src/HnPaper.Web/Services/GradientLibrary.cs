using System.Security.Cryptography;
using HnPaper.Web.Models;
using SkiaSharp;

namespace HnPaper.Web.Services;

/// <summary>
/// wwwroot/img/gradients의 패널 이미지 목록(scripts/generate-gradients.py로 만든다).
/// 한 호의 기사마다 패널을 하나씩, 호 안에서는 겹치지 않고 색이 고르게 섞이게 나눠 준다(Assign).
/// 같은 호의 같은 기사는 1면, 기사 페이지, 기사 공유 이미지에서 늘 같은 패널이 나온다.
/// 폴더에 이미지를 더하면 다음 실행부터 후보에 들어간다.
/// 주소에는 파일 내용으로 만든 버전(?v=)을 붙여, 같은 이름으로 다시 만들어도 브라우저에 캐시된 옛 이미지가 쓰이지 않는다.
/// </summary>
public sealed class GradientLibrary
{
    private const string Folder = "img/gradients";
    // scripts/generate-gradients.py의 SMALL_WIDTH와 같아야 한다.
    private const string SmallFolder = "800";
    private static readonly HashSet<string> Extensions = [".webp", ".jpg", ".jpeg", ".png", ".avif"];

    // Interleave 순서: 이웃한 몇 자리가 색상환에 고르게 흩어져 있다.
    private readonly string[] _files;
    private readonly string[] _versions;
    private readonly string?[] _smallVersions;

    public GradientLibrary(IWebHostEnvironment env)
    {
        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var dir = Path.Combine(webRoot, Folder);
        _files = Directory.Exists(dir)
            ? Interleave(Directory.EnumerateFiles(dir).Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())))
            : [];
        _versions = _files.Select(Version).ToArray();
        _smallVersions = _files.Select(f => Path.Combine(dir, SmallFolder, Path.GetFileName(f))).Select(f => File.Exists(f) ? Version(f) : null).ToArray();
    }

    private static string Version(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))[..8];

    /// <summary>
    /// 앞에서 받은 기사일수록 서로 색이 멀기 때문에,
    /// 1면 사진 칸의 이미지 없는 기사 → 나머지 이미지 없는 기사(기사 페이지에서 보인다) → 이미지가 있는 기사(이미지를 못 불러올 때만 보인다) 순으로 준다.
    /// 시작 자리가 호마다 고르게 흩어져서, 길게 보면 패널마다 나오는 횟수는 같다(지운 계열을 드물게 둔 고르기가 그대로 유지된다).
    /// </summary>
    public void Assign(EditionView edition)
    {
        if (_files.Length == 0)
            return;

        HashSet<StoryView> pictured = [.. edition.Pictured];
        var order = edition.All.Where(s => !s.HasImage).OrderBy(s => !pictured.Contains(s))
            .Concat(edition.All.Where(s => s.HasImage));
        var next = DateOnly.TryParseExact(edition.Date, "yyyy-MM-dd", out var day) ? HashIndex(day.DayNumber) : 0;
        foreach (var story in order)
        {
            story.Panel = next;
            next = (next + 1) % _files.Length;
        }
    }

    public string? UrlFor(StoryView story, bool small = false)
    {
        if (IndexFor(story) is not { } i)
            return null;
        var name = Path.GetFileName(_files[i]);
        return small && _smallVersions[i] is { } version
            ? $"/{Folder}/{SmallFolder}/{name}?v={version}"
            : $"/{Folder}/{name}?v={_versions[i]}";
    }

    /// <summary>고른 패널의 파일 경로. 기사 공유 이미지(OgImageMaker)를 그릴 때 쓴다.</summary>
    public string? PathFor(StoryView story) =>
        IndexFor(story) is { } i ? _files[i] : null;

    // Assign으로 나눠 준 패널. 나눠 받지 않은 기사는 id로만 고른다.
    private int? IndexFor(StoryView story) =>
        _files.Length == 0 ? null : story.Panel ?? HashIndex(story.Raw.Id);

    private int HashIndex(long id) => (int)(Mix(id) % (ulong)_files.Length);

    // 연속된 id·날짜도 고르게 흩어지도록 섞는다.
    private static ulong Mix(long id) => unchecked((ulong)id * 0x9E3779B97F4A7C15UL) >> 17;

    // 평균 색의 색상각 순으로 세운 뒤 황금비 보폭(약 0.382)으로 건너뛰며 늘어놓아, 몇 자리 연속으로 받은 패널이 색상환에 고르게 흩어지게 한다.
    // 팔레트 번호가 아니라 색상각으로 가르는 건 파랑·연하늘·청록처럼 팔레트가 달라도 비슷해 보이는 계열이 있어서다.
    // 2026-12-04 패널 81장과 실제 호 61개로 시험(id로 고르던 이전 방식 대비, 1면 사진 칸에 보이는 패널 기준):
    // 같은 팔레트가 겹친 호 39% → 20%, 색상각 15° 안의 패널 쌍 호당 1.03 → 0.41. 무작위 호 20만 개 시뮬레이션에서 패널마다 나오는 횟수는 ±1.5% 안에서 같았다.
    private static string[] Interleave(IEnumerable<string> files)
    {
        var byHue = files.OrderBy(Hue).ThenBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        var n = byHue.Length;
        var step = Math.Max(1, (int)Math.Round(n * 0.381966));
        while (Gcd(step, n) != 1)
            step++;
        return [.. Enumerable.Range(0, n).Select(i => byHue[(int)((long)i * step % n)])];
    }

    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

    // 읽지 못하는 파일은 0(빨강 쪽)으로 둔다. 1/16로 줄여 읽어도 평균 색은 같다.
    private static float Hue(string path)
    {
        using var codec = SKCodec.Create(path);
        if (codec is null)
            return 0;
        var size = codec.GetScaledDimensions(1 / 16f);
        using var bitmap = SKBitmap.Decode(codec, new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (bitmap is null)
            return 0;
        var pixels = bitmap.Pixels;
        long r = 0, g = 0, b = 0;
        foreach (var c in pixels)
        {
            r += c.Red;
            g += c.Green;
            b += c.Blue;
        }
        var count = Math.Max(1, pixels.Length);
        new SKColor((byte)(r / count), (byte)(g / count), (byte)(b / count)).ToHsv(out var hue, out _, out _);
        return hue;
    }
}
