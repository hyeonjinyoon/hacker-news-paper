using HnPaper.Web.Services;

namespace HnPaper.Web.Models;

/// <summary>수집본과 번역본을 합친, 화면에 그릴 기사 하나.</summary>
public sealed class StoryView
{
    public required Lang Lang { get; init; }
    public required string Date { get; init; }
    public required RawStory Raw { get; init; }
    public required string Title { get; init; }
    /// <summary>본문 요약의 첫 소제목 앞 문단들(최대 2개).</summary>
    public IReadOnlyList<string> Intro { get; init; } = [];
    /// <summary>1면에 쓰는 한 문단 요약. 본문 요약의 첫 문단이다.</summary>
    public string? Summary { get; init; }
    /// <summary>중간 페이지 본문 번역본(마크다운). 번역 전이면 null. 검색(SearchIndex)이 콘텐츠로 쓴다.</summary>
    public string? Body { get; init; }

    /// <summary>기사를 누르면 가는 중간 페이지. 원문 링크는 그 페이지에 있다.</summary>
    public string Href => Lang.Path($"/{Date}/{Raw.Id}");
    public string SourceUrl => Raw.Url;
    public string HnUrl => HnItemUrl(Raw.Id);
    public static string HnItemUrl(long id) => $"https://news.ycombinator.com/item?id={id}";
    public bool IsSelfPost => Raw.Url == HnUrl;
    /// <summary>대표 이미지. WebP로 압축해 둔 파일(원본 크기)이 있으면 /thumbs/, 없으면 원본 og 이미지 주소.</summary>
    public string? ImageUrl { get; init; }
    public string? ImageSmallUrl { get; init; }
    public bool HasImage => !string.IsNullOrEmpty(ImageUrl);
    /// <summary>대표 이미지 대신(또는 그 밑에) 까는 그라데이션 패널의 번호. 호를 읽을 때 GradientLibrary.Assign이 정한다.</summary>
    public int? Panel { get; set; }
}

public sealed record Meta(StoryView Story, bool ShowBy = false);

public sealed record EditionInfo(string Date, bool Translated);

/// <summary>
/// 지면 배치까지 끝난 한 호. 기사를 분류하지 않고 HN 순위대로 고정된 자리에 놓는다(EditionBuilder.Plan).
/// </summary>
public sealed class EditionView
{
    public required Lang Lang { get; init; }
    public required string Date { get; init; }
    public required DateTimeOffset CollectedAt { get; init; }
    /// <summary>기사를 가져온 HN 과거 1면의 날짜(UTC). 메인 1면에서 수집한 예전 호는 null.</summary>
    public string? Day { get; init; }
    public required bool Translated { get; init; }
    public required IReadOnlyList<StoryView> All { get; init; }

    public DateTime ChangedAt { get; set; }

    public bool IsComplete(DateTime utcNow) =>
        Translated && (All.All(s => s.Body is not null) || utcNow - ChangedAt >= TimeSpan.FromMinutes(10));

    /// <summary>1위: 1면 톱</summary>
    public StoryView? Hero { get; set; }
    public IReadOnlyList<string> Lead { get; set; } = [];
    /// <summary>2–3위: 톱 아래 보조 기사</summary>
    public List<StoryView> Subs { get; } = [];
    /// <summary>4–5위: 1면 오른쪽 사진 기사</summary>
    public List<StoryView> Side { get; } = [];
    /// <summary>6위: 둘째 띠 왼쪽 사진 기사</summary>
    public StoryView? Photo { get; set; }
    /// <summary>7–12위: 둘째 띠 가운데 헤드라인 목록</summary>
    public List<StoryView> Headlines { get; } = [];
    /// <summary>13–18위: 둘째 띠 오른쪽 목록</summary>
    public List<StoryView> Briefs { get; } = [];
    /// <summary>19–22위: 셋째 띠 사진 칸</summary>
    public List<StoryView> GridA { get; } = [];
    /// <summary>23–26위: 셋째 띠 글 목록</summary>
    public List<StoryView> ListA { get; } = [];
    /// <summary>27–30위: 넷째 띠 사진 칸</summary>
    public List<StoryView> GridB { get; } = [];
    /// <summary>31위부터: 고정 자리를 넘친 기사</summary>
    public List<StoryView> More { get; } = [];

    // 1면에서 대표 이미지나 패널을 그리는 자리. Index.cshtml에서 _HeroVisual·_Thumb를 쓰는 자리와 맞춰야 한다.
    public IEnumerable<StoryView> Pictured =>
        new[] { Hero }.Concat(Subs).Concat(Side).Append(Photo).Concat(GridA).Concat(GridB).OfType<StoryView>();

    public IEnumerable<StoryView> ByPoints =>
        All.Where(s => s.Raw.Points > 0).OrderByDescending(s => s.Raw.Points).Take(10);

    public IEnumerable<StoryView> ByComments =>
        All.Where(s => s.Raw.Comments > 0).OrderByDescending(s => s.Raw.Comments).Take(5);

    public string Href => Lang.Path($"/{Date}");
    public string? FrontUrl => Day is null ? null : $"https://news.ycombinator.com/front?day={Day}";

    public string DateLabel
    {
        get
        {
            var at = TimeZoneInfo.ConvertTime(CollectedAt, Kst.Zone);
            var date = at.ToString(Lang.Text.DateFormat, Lang.Culture);
            return Day is null
                ? string.Format(Lang.Text.AsOf, date, at.ToString(Lang.Text.HourFormat, Lang.Culture))
                : date;
        }
    }
}
