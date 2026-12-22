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
            errors.Add($"date differs from the raw edition ({raw.Date}): {translated.Date}");

        foreach (var dup in stories.GroupBy(s => s.Id).Where(g => g.Count() > 1))
            errors.Add($"id {dup.Key} appears {dup.Count()} times.");

        var rawById = raw.Stories.ToDictionary(s => s.Id);
        var koIds = stories.Select(s => s.Id).ToHashSet();
        foreach (var missing in raw.Stories.Where(s => !s.Excluded && !koIds.Contains(s.Id)))
            errors.Add($"#{missing.Rank} (id {missing.Id}): title translation is missing: {missing.Title}");

        foreach (var story in stories)
        {
            if (!rawById.TryGetValue(story.Id, out var source))
            {
                errors.Add($"id not in the raw edition: {story.Id}");
                continue;
            }
            var label = $"#{source.Rank} (id {story.Id})";

            if (string.IsNullOrWhiteSpace(story.Title))
                errors.Add($"{label}: title is empty.");

            foreach (var prefix in KeptPrefixes)
            {
                if (source.Title.StartsWith(prefix, StringComparison.Ordinal) && !story.Title.StartsWith(prefix, StringComparison.Ordinal))
                    errors.Add($"{label}: keep the original title's \"{prefix}\" prefix as is.");
            }

            var year = TrailingYear().Match(source.Title);
            if (year.Success && !story.Title.Contains(year.Value, StringComparison.Ordinal))
                errors.Add($"{label}: keep the original title's year {year.Value} as is.");

            var body = TrailingNote().Replace(story.Title, "").TrimEnd();
            if (body.EndsWith('.') || body.EndsWith('。'))
                warnings.Add($"{label}: don't end a title with a period: {story.Title}");
            else if (lang.IsDefault && PlainEnding().IsMatch(body))
                warnings.Add($"{label}: don't write a sentence title in the plain style (반말): {story.Title}");

            if (lang.IsDefault && story.Title.Contains('·') && !source.Title.Contains('·'))
                warnings.Add($"{label}: use a comma instead of the middle dot (·) in a title (a pair of shortened country names takes a hyphen: 미-중): {story.Title}");

            if (rules.Foreign is { } foreign && foreign.IsMatch(story.Title) && !foreign.IsMatch(source.Title))
                errors.Add($"{label}: title has letters that are not {lang.EnglishName} (Hangul or kana): {story.Title}");
        }

        return (errors, warnings);
    }

    public static void ValidateItem(Lang lang, RawStory story, RawItem? raw, TranslatedItem? body, TranslatedComments? comments,
        List<string> errors, List<string> warnings, string? part = null)
    {
        var label = $"#{story.Rank} (id {story.Id}) story page";
        if (raw is null)
            warnings.Add($"{label}: raw comments are missing (collect them with collect-items).");
        if (part is null or "body")
            ValidateBody(lang, label, story, raw, body, errors, warnings);
        if (part is null or "comments" && lang.TranslatesComments)
            ValidateComments(lang, label, story, raw, comments, errors, warnings);
    }

    private static void ValidateBody(Lang lang, string label, RawStory story, RawItem? raw, TranslatedItem? item, List<string> errors, List<string> warnings)
    {
        if (item is null)
        {
            errors.Add($"{label}: body file data/{lang.Code}/{{date}}/{story.Id}.json is missing.");
            return;
        }

        if (item.Id != story.Id)
            errors.Add($"{label}: id differs: {item.Id}");
        if (string.IsNullOrWhiteSpace(item.Body))
        {
            errors.Add($"{label}: body is empty.");
        }
        else
        {
            if (LangRules.For(lang).MaxBody is { } maxBody)
            {
                var limit = Math.Max(maxBody, (raw?.Text?.Length ?? 0) * 2);
                if (item.Body.Length > limit)
                    errors.Add($"{label}: body is {item.Body.Length} characters (max {limit}). Summarize an external article instead of translating it in full.");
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
                errors.Add($"{label}: comments file data/{lang.Code}/{{date}}/{story.Id}.comments.json is missing.");
            return;
        }
        if (file.Id != story.Id)
            errors.Add($"{label}: comments file id differs: {file.Id}");

        var sources = raw.Comments.Where(c => !c.Deleted).ToDictionary(c => c.Id, c => c.Text ?? "");
        var translated = new HashSet<long>();
        var english = new List<long>();
        var paragraphs = new List<string>();
        var emphasis = new List<string>();
        var straightQuotes = new List<long>();
        foreach (var comment in file.Comments ?? [])
        {
            if (!expected.Contains(comment.Id))
                errors.Add($"{label}: comment id not in the raw comments: {comment.Id}");
            else if (!translated.Add(comment.Id))
                errors.Add($"{label}: comment {comment.Id} appears twice.");
            if (string.IsNullOrWhiteSpace(comment.Text))
                errors.Add($"{label}: translation of comment {comment.Id} is empty.");
            else
            {
                if (HasEnglishParagraph(comment.Text, script))
                    english.Add(comment.Id);
                if (sources.TryGetValue(comment.Id, out var source)
                    && Paragraphs(source).Count is var want && TranslatedParagraphCount(comment.Text, script) is var got && want != got)
                    paragraphs.Add($"{comment.Id} {want}→{got}");
                if (sources.TryGetValue(comment.Id, out var original)
                    && MarkdownRenderer.CommentEmphasisCount(original) is var wantEmphasis
                    && MarkdownRenderer.CommentEmphasisCount(comment.Text) is var gotEmphasis
                    && gotEmphasis + TitleMarks().Count(comment.Text) < wantEmphasis)
                    emphasis.Add($"{comment.Id} {wantEmphasis}→{gotEmphasis}");
                if (lang == Lang.Zh && HasStraightQuote(comment.Text, script))
                    straightQuotes.Add(comment.Id);
            }
        }
        var missing = expected.Where(id => !translated.Contains(id)).ToList();
        if (missing.Count > 0)
            errors.Add($"{label}: comments not translated: {missing.Count} (e.g. {string.Join(", ", missing.Take(3))}).");
        if (english.Count > 0)
            warnings.Add($"{label}: comments with a paragraph left in English: {english.Count} ({string.Join(", ", english)}). Translate quotes (>) and text inside quotation marks too.");
        if (paragraphs.Count > 0)
            warnings.Add($"{label}: comments whose paragraph count differs from the original: {paragraphs.Count} (original→translation: {string.Join(", ", paragraphs)}). Break paragraphs where the original does.");
        if (emphasis.Count > 0)
            warnings.Add($"{label}: comments with less emphasis than the original: {emphasis.Count} (original→translation: {string.Join(", ", emphasis)}). Next to Hangul or Han characters `_x_` shows its underscores instead of emphasis: write `*x*`, with punctuation outside the asterisks.");
        if (straightQuotes.Count > 0)
            warnings.Add($"{label}: comments with straight quotes (\") in Chinese text: {straightQuotes.Count} ({string.Join(", ", straightQuotes)}). Use full-width “ ”.");
    }

    private static bool HasStraightQuote(string text, Regex script) =>
        Paragraphs(text).Select(p => CodeLike().Replace(QuoteNoise().Replace(p, ""), "")).Any(p => p.Contains('"') && script.IsMatch(p));

    [GeneratedRegex(@"《[^》\n]+》|『[^』\n]+』|「[^」\n]+」|〈[^〉\n]+〉")]
    private static partial Regex TitleMarks();

    [GeneratedRegex(@"\w[\w.]*\([^()\n]*\)|<[^<>\n]*>")]
    private static partial Regex CodeLike();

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

    [GeneratedRegex(@"^\s*(?:>\s?)+")]
    private static partial Regex QuoteMarks();

    [GeneratedRegex(@"[A-Za-z]")]
    private static partial Regex LatinLetter();

    [GeneratedRegex(@"(?:\s*(?:\([^)]*\)|\[[^\]]*\]))+$")]
    private static partial Regex TrailingNote();

    [GeneratedRegex(@"(?:(?<!니)다|(?:는가|냐|나|니|지|(?<!니)까)\?)[?!]?$")]
    private static partial Regex PlainEnding();
}
