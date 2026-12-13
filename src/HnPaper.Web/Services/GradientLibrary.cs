using System.Security.Cryptography;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

/// <summary>
/// wwwroot/img/gradients의 패널 이미지 목록(scripts/generate-gradients.py로 만든다).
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

    private readonly string[] _files;
    private readonly string[] _versions;
    private readonly string?[] _smallVersions;

    public GradientLibrary(IWebHostEnvironment env) : this(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"))
    {
    }

    public GradientLibrary(string webRoot)
    {
        var dir = Path.Combine(webRoot, Folder);
        _files = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir)
                .Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToArray()
            : [];
        _versions = _files.Select(Version).ToArray();
        _smallVersions = _files.Select(f => Path.Combine(dir, SmallFolder, Path.GetFileName(f))).Select(f => File.Exists(f) ? Version(f) : null).ToArray();
    }

    private static string Version(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))[..8];

    public void Assign(EditionView edition)
    {
        if (_files.Length == 0)
            return;

        var used = new bool[_files.Length];
        var left = _files.Length;
        foreach (var story in edition.All)
        {
            if (left == 0)
            {
                Array.Clear(used);
                left = _files.Length;
            }
            var i = HashIndex(story.Raw.Id);
            while (used[i])
                i = (i + 1) % _files.Length;
            used[i] = true;
            left--;
            story.Panel = i;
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

    private const ulong Seed = 20261211;

    private static ulong Mix(long id)
    {
        unchecked
        {
            var z = (ulong)id + Seed * 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}
