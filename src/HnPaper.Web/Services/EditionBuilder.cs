using System.Globalization;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public static class EditionBuilder
{
    private static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    public static EditionView Build(Lang lang, RawEdition raw, TranslatedEdition? translated, IReadOnlyDictionary<long, string>? bodies = null,
        IReadOnlySet<long>? compressed = null, IReadOnlySet<long>? icons = null)
    {
        var titles = new Dictionary<long, TranslatedStory>();
        foreach (var story in translated?.Stories ?? [])
            titles.TryAdd(story.Id, story);

        // 싣지 않는 글은 수집 단계에서 빼지만, 그 전에 수집한 호에 남은 것도 지면에 싣지 않는다.
        var stories = raw.Stories
            .Where(s => !s.Excluded)
            .OrderBy(s => s.Rank)
            .Select(r =>
            {
                if (!IsWebUrl(r.Url))
                    r = r with { Url = StoryView.HnItemUrl(r.Id) };
                titles.TryGetValue(r.Id, out var k);
                string? body = null;
                bodies?.TryGetValue(r.Id, out body);
                var intro = MarkdownRenderer.IntroParagraphs(body, 2);
                var local = compressed?.Contains(r.Id) == true;
                var image = icons?.Contains(r.Id) == true || !IsWebUrl(r.Image) ? null : r.Image;
                return new StoryView
                {
                    Lang = lang,
                    Date = raw.Date,
                    Raw = r,
                    ImageUrl = local ? ThumbUrl(raw.Date, r.Id) : image,
                    ImageSmallUrl = local ? ThumbUrl(raw.Date, r.Id, ThumbnailMaker.SmallWidth) : image,
                    Title = Nonblank(k?.Title) ?? r.Title,
                    Intro = intro,
                    Body = body,
                    Summary = intro.FirstOrDefault() ?? Nonblank(k?.Summary) ?? (translated is null ? Nonblank(r.Description) : null),
                };
            })
            .ToList();

        var view = new EditionView
        {
            Lang = lang,
            Date = raw.Date,
            CollectedAt = raw.CollectedAt,
            Day = raw.Day,
            Translated = translated is not null,
            All = stories,
        };
        Plan(view);

        var lead = translated?.Lead?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        view.Lead = view.Hero?.Intro is { Count: > 0 } intro ? intro
            : lead is { Count: > 0 } ? lead
            : view.Hero?.Summary is { } summary ? [summary]
            : [];
        return view;
    }

    private static void Plan(EditionView view)
    {
        var queue = new Queue<StoryView>(view.All);

        List<StoryView> Take(int count)
        {
            var taken = new List<StoryView>(count);
            while (taken.Count < count && queue.Count > 0)
                taken.Add(queue.Dequeue());
            return taken;
        }

        view.Hero = Take(1).FirstOrDefault();
        view.Subs.AddRange(Take(2));
        view.Side.AddRange(Take(2));
        view.Photo = Take(1).FirstOrDefault();
        view.Headlines.AddRange(Take(6));
        view.Briefs.AddRange(Take(6));
        view.GridA.AddRange(Take(4));
        view.ListA.AddRange(Take(4));
        view.GridB.AddRange(Take(4));
        view.More.AddRange(queue);
    }

    public static ItemView BuildItem(StoryView story, RawItem? raw, TranslatedItem? body, TranslatedComments? translatedComments)
    {
        var translations = new Dictionary<long, string>();
        foreach (var comment in translatedComments?.Comments ?? [])
        {
            if (!string.IsNullOrWhiteSpace(comment.Text))
                translations.TryAdd(comment.Id, comment.Text);
        }

        var comments = new List<CommentView>();
        foreach (var c in raw?.Comments ?? [])
        {
            string? translated = null;
            if (c.Text is not null)
                translations.TryGetValue(c.Id, out translated);
            comments.Add(new CommentView
            {
                Id = c.Id,
                Depth = c.Depth,
                By = c.By,
                Time = c.Time,
                Deleted = c.Deleted,
                Text = translated ?? c.Text,
            });
        }

        var fallback = story.IsSelfPost
            ? Nonblank(raw?.Text) ?? Nonblank(story.Raw.Text)
            : Nonblank(story.Raw.Description);

        return new ItemView
        {
            Collected = raw is not null,
            Translated = body is not null,
            CommentsTranslated = translatedComments is not null,
            IsSelfPost = story.IsSelfPost,
            Body = Nonblank(body?.Body) ?? fallback,
            TotalComments = raw?.TotalComments ?? story.Raw.Comments ?? 0,
            Comments = comments,
        };
    }

    /// <summary>"3시간 전" 표기. 브라우저에서는 _Layout의 스크립트가 같은 규칙으로 보는 사람의 현재 시각 기준으로 다시 계산한다.</summary>
    internal static string RelativeAge(Lang lang, DateTimeOffset at, long unixTime)
    {
        var span = at - DateTimeOffset.FromUnixTimeSeconds(unixTime);
        if (span.TotalHours < 1)
            return string.Format(lang.Text.MinutesAgo, Math.Max(1, (int)span.TotalMinutes));
        if (span.TotalDays < 1)
            return string.Format(lang.Text.HoursAgo, (int)span.TotalHours);
        return string.Format(lang.Text.DaysAgo, (int)span.TotalDays);
    }

    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    internal static string ExactTime(Lang lang, long unixTime)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(unixTime);
        var pacific = TimeZoneInfo.ConvertTime(utc, Pacific);
        string Line(DateTimeOffset at, string zone) =>
            $"{zone}  {at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} ({at.ToString("ddd", lang.Culture)}) {at.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
        return string.Join('\n',
            Line(TimeZoneInfo.ConvertTime(utc, lang.Zone), lang.ZoneName),
            Line(pacific, Pacific.IsDaylightSavingTime(pacific) ? "PDT" : "PST"),
            Line(utc, "UTC"));
    }

    private static string? Nonblank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ThumbUrl(string date, long id, int? width = null) => $"/thumbs/{date}/{PaperOptions.ThumbFileName(id, width)}";
}
