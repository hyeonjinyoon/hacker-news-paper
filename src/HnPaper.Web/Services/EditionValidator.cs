using System.Text.RegularExpressions;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public static partial class EditionValidator
{
    private static readonly string[] KeptPrefixes = ["Show HN:", "Ask HN:", "Tell HN:", "Launch HN:"];

    public static (List<string> Errors, List<string> Warnings) Validate(Lang lang, RawEdition raw, TranslatedEdition translated)
    {
        var rules = LangRules.For(lang);
        var errors = new List<string>();
        var warnings = new List<string>();
        var stories = translated.Stories ?? [];

        if (translated.Date != raw.Date)
            errors.Add($"date가 수집본({raw.Date})과 다릅니다: {translated.Date}");

        foreach (var dup in stories.GroupBy(s => s.Id).Where(g => g.Count() > 1))
            errors.Add($"id {dup.Key}가 {dup.Count()}번 나옵니다.");

        var rawById = raw.Stories.ToDictionary(s => s.Id);
        var koIds = stories.Select(s => s.Id).ToHashSet();
        foreach (var missing in raw.Stories.Where(s => !s.Excluded && !koIds.Contains(s.Id)))
            errors.Add($"{missing.Rank}위(id {missing.Id}) 번역이 없습니다: {missing.Title}");

        foreach (var story in stories)
        {
            if (!rawById.TryGetValue(story.Id, out var source))
            {
                errors.Add($"수집본에 없는 id입니다: {story.Id}");
                continue;
            }
            var label = $"{source.Rank}위(id {story.Id})";

            if (string.IsNullOrWhiteSpace(story.Title))
                errors.Add($"{label}: title이 비었습니다.");

            foreach (var prefix in KeptPrefixes)
            {
                if (source.Title.StartsWith(prefix, StringComparison.Ordinal) && !story.Title.StartsWith(prefix, StringComparison.Ordinal))
                    errors.Add($"{label}: 원제의 \"{prefix}\" 접두어를 그대로 두어야 합니다.");
            }

            var year = TrailingYear().Match(source.Title);
            if (year.Success && !story.Title.Contains(year.Value, StringComparison.Ordinal))
                errors.Add($"{label}: 원제의 연도 표기 {year.Value}를 그대로 두어야 합니다.");

            var body = TrailingNote().Replace(story.Title, "").TrimEnd();
            if (body.EndsWith('.') || body.EndsWith('。'))
                warnings.Add($"{label}: 제목 끝에 마침표를 찍지 않습니다: {story.Title}");
            else if (lang.IsDefault && PlainEnding().IsMatch(body))
                warnings.Add($"{label}: 문장형 제목은 반말로 쓰지 않습니다: {story.Title}");

            if (rules.Foreign is { } foreign && foreign.IsMatch(story.Title) && !foreign.IsMatch(source.Title))
                errors.Add($"{label}: 제목에 {lang.KoreanName}가 아닌 글자(한글·가나)가 있습니다: {story.Title}");
        }

        return (errors, warnings);
    }

    /// <param name="part">"body"나 "comments"면 그쪽만 검사한다. 본문·댓글을 따로 쓰는 서브에이전트가 자기 몫만 확인할 때 쓴다.</param>
    public static void ValidateItem(Lang lang, RawStory story, RawItem? raw, TranslatedItem? body, TranslatedComments? comments,
        List<string> errors, List<string> warnings, string? part = null)
    {
        var label = $"{story.Rank}위(id {story.Id}) 중간 페이지";
        if (raw is null)
            warnings.Add($"{label}: 댓글 수집본이 없습니다(collect-items로 수집).");
        if (part is null or "body")
            ValidateBody(lang, label, story, raw, body, errors, warnings);
        if (part is null or "comments")
            ValidateComments(lang, label, story, raw, comments, errors, warnings);
    }

    private static void ValidateBody(Lang lang, string label, RawStory story, RawItem? raw, TranslatedItem? item, List<string> errors, List<string> warnings)
    {
        if (item is null)
        {
            errors.Add($"{label}: 본문 번역본(data/{lang.Code}/{{날짜}}/{story.Id}.json)이 없습니다.");
            return;
        }

        if (item.Id != story.Id)
            errors.Add($"{label}: id가 다릅니다: {item.Id}");
        if (string.IsNullOrWhiteSpace(item.Body))
        {
            errors.Add($"{label}: body가 비었습니다.");
        }
        else
        {
            // HN 본문 글은 전문 번역이라 원문 길이에 맞춰 늘려 준다.
            if (LangRules.For(lang).MaxBody is { } maxBody)
            {
                var limit = Math.Max(maxBody, (raw?.Text?.Length ?? 0) * 2);
                if (item.Body.Length > limit)
                    errors.Add($"{label}: body가 {item.Body.Length}자입니다(최대 {limit}자). 외부 기사는 전문 번역이 아니라 요약을 씁니다.");
            }

            SummaryLint.Check(lang, label, story, raw, item.Body, errors, warnings);
        }
    }

    private static void ValidateComments(Lang lang, string label, RawStory story, RawItem? raw, TranslatedComments? file, List<string> errors, List<string> warnings)
    {
        if (raw is null)
            return;
        var script = LangRules.For(lang).Script;
        var expected = raw.Comments.Where(c => !c.Deleted).Select(c => c.Id).ToHashSet();
        if (file is null)
        {
            if (expected.Count > 0)
                errors.Add($"{label}: 댓글 번역본(data/{lang.Code}/{{날짜}}/{story.Id}.comments.json)이 없습니다.");
            return;
        }
        if (file.Id != story.Id)
            errors.Add($"{label}: 댓글 번역본 id가 다릅니다: {file.Id}");

        var sources = raw.Comments.Where(c => !c.Deleted).ToDictionary(c => c.Id, c => c.Text ?? "");
        var translated = new HashSet<long>();
        var english = new List<long>();
        var paragraphs = new List<string>();
        foreach (var comment in file.Comments ?? [])
        {
            if (!expected.Contains(comment.Id))
                errors.Add($"{label}: 수집본에 없는 댓글 id입니다: {comment.Id}");
            else if (!translated.Add(comment.Id))
                errors.Add($"{label}: 댓글 {comment.Id}가 두 번 나옵니다.");
            if (string.IsNullOrWhiteSpace(comment.Text))
                errors.Add($"{label}: 댓글 {comment.Id} 번역이 비었습니다.");
            else
            {
                if (HasEnglishParagraph(comment.Text, script))
                    english.Add(comment.Id);
                if (sources.TryGetValue(comment.Id, out var source)
                    && Paragraphs(source).Count is var want && TranslatedParagraphCount(comment.Text, script) is var got && want != got)
                    paragraphs.Add($"{comment.Id} {want}→{got}");
            }
        }
        var missing = expected.Where(id => !translated.Contains(id)).ToList();
        if (missing.Count > 0)
            errors.Add($"{label}: 댓글 {missing.Count}개가 번역되지 않았습니다(예: {string.Join(", ", missing.Take(3))}).");
        if (english.Count > 0)
            warnings.Add($"{label}: 댓글 {english.Count}개에 영어 그대로 남은 문단이 있습니다. 인용(>)과 따옴표 안의 글도 번역합니다({string.Join(", ", english)}).");
        if (paragraphs.Count > 0)
            warnings.Add($"{label}: 댓글 {paragraphs.Count}개의 문단 수가 원문과 다릅니다. 원문처럼 문단을 나눕니다(원문→번역: {string.Join(", ", paragraphs)}).");
    }

    /// <summary>
    /// 영어 표현 자체를 다루는 인용은 원문을 남겨도 되므로, 같은 문단이나 바로 다음 문단에 괄호로 번역을 붙였으면 통과한다.
    /// </summary>
    private static bool HasEnglishParagraph(string text, Regex script)
    {
        var paragraphs = Paragraphs(text);
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var plain = QuoteNoise().Replace(paragraphs[i], "");
            if (script.IsMatch(plain) || LatinLetter().Count(plain) < 20)
                continue;
            if (i + 1 < paragraphs.Count && IsParenthesizedTranslation(paragraphs[i], paragraphs[i + 1], script))
                continue;
            return true;
        }
        return false;
    }

    // 번역의 문단 수. 영어 원문을 남기고 바로 다음 문단에 붙인 괄호 번역은 원문 문단에 딸린 것으로 보고 세지 않는다.
    private static int TranslatedParagraphCount(string text, Regex script)
    {
        var paragraphs = Paragraphs(text);
        return paragraphs.Where((p, i) => i == 0 || !IsParenthesizedTranslation(paragraphs[i - 1], p, script)).Count();
    }

    // URL만 있는 문단 뒤의 괄호 문단은 원문에도 따로 있는 문단이므로 번역으로 보지 않는다.
    private static bool IsParenthesizedTranslation(string previous, string paragraph, Regex script)
    {
        var plain = QuoteNoise().Replace(previous, "");
        return (paragraph.StartsWith('(') || paragraph.StartsWith('（')) && script.IsMatch(paragraph)
            && !script.IsMatch(plain) && LatinLetter().Count(plain) >= 20;
    }

    // 빈 줄로 나눈 문단. 줄 앞의 인용 표시(>)는 떼고, 코드 블록은 뺀다.
    private static List<string> Paragraphs(string text)
    {
        var paragraphs = new List<string>();
        var lines = new List<string>();
        var inFence = false;
        foreach (var line in text.Split('\n').Append(""))
        {
            var content = QuoteMarks().Replace(line, "").Trim();
            var fence = content.StartsWith("```", StringComparison.Ordinal);
            if (fence)
                inFence = !inFence;
            if (content.Length > 0 && !fence && !inFence)
            {
                lines.Add(content);
                continue;
            }
            if (lines.Count > 0)
                paragraphs.Add(string.Join(' ', lines));
            lines.Clear();
        }
        return paragraphs;
    }

    [GeneratedRegex(@"\((?:19|20)\d{2}\)")]
    private static partial Regex TrailingYear();

    [GeneratedRegex(@"https?://\S+|`[^`]*`")]
    private static partial Regex QuoteNoise();

    // 줄 앞의 인용 표시(> 여러 겹 포함)
    [GeneratedRegex(@"^\s*(?:>\s?)+")]
    private static partial Regex QuoteMarks();

    [GeneratedRegex(@"[A-Za-z]")]
    private static partial Regex LatinLetter();

    // 제목 끝에 덧붙은 (2016), [영상] 같은 괄호
    [GeneratedRegex(@"(?:\s*(?:\([^)]*\)|\[[^\]]*\]))+$")]
    private static partial Regex TrailingNote();

    // 반말 문장 끝: ~한다/~했다(~니다 제외), ~는가?/~냐?/~나?/~니?/~지?/~까?(~니까? 제외). 해요체(~요/~죠)는 허용한다.
    [GeneratedRegex(@"(?:(?<!니)다|(?:는가|냐|나|니|지|(?<!니)까)\?)[?!]?$")]
    private static partial Regex PlainEnding();
}
