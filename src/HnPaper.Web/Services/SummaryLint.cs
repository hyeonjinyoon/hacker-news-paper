using System.Text.RegularExpressions;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public static partial class SummaryLint
{
    private const int MinCommentsForReaction = 5;
    // 댓글이 많아도 HN 반응의 하한은 2보다 올리지 않는다. OtherThreads가 없는 예전 수집본으로 쓴 본문(2026-12-04호까지 1,950편 모두 2개)이 오류가 된다.
    private const int ManyComments = 50;
    private const int VeryManyComments = 200;
    private const int MaxReactionSentences = 2;
    private const int MaxFootnotes = 5;
    private const int MaxIntroFootnotes = 1;
    private const int MinOwnLetters = 10;
    private const int MaxForeignLetters = 20;

    public static void Check(Lang lang, string label, RawStory story, RawItem? raw, string body, List<string> errors, List<string> warnings)
    {
        var rules = LangRules.For(lang);
        var isSelfPost = story.Url.StartsWith("https://news.ycombinator.com/item?id=", StringComparison.Ordinal);
        var doc = Parse(body);

        if (rules.Distinct.Count(body) < MinOwnLetters)
            errors.Add($"{label}: body is not written in {lang.EnglishName}.");
        else if (rules.BodyForeign.Count(body) is > 0 and var foreign)
        {
            var message = $"{label}: {rules.BodyForeignName} characters in the body: {foreign}. If they were left over from translating, rewrite them in {lang.EnglishName} (e.g. {Clip(body[Math.Max(0, rules.BodyForeign.Match(body).Index - 10)..].ReplaceLineEndings(" "))}).";
            if (foreign > MaxForeignLetters)
                errors.Add(message);
            else
                warnings.Add(message);
        }

        if (doc.OneLiner is null)
            errors.Add($"{label}: the first line of the body must be a **bold one-line summary**.");
        else if (doc.OneLiner.Length < rules.MinOneLiner || doc.OneLiner.Length > rules.MaxOneLiner)
            errors.Add($"{label}: one-line summary is {doc.OneLiner.Length} characters ({rules.MinOneLiner}~{rules.MaxOneLiner}).");
        else if (Sentences(doc.OneLiner).Count > 1)
            warnings.Add($"{label}: one-line summary has {Sentences(doc.OneLiner).Count} sentences. Make it one sentence with one claim, and move the rest to the bullets.");

        if (!isSelfPost && !body.Contains(rules.Unreadable, StringComparison.Ordinal))
        {
            if (doc.IntroLength == 0)
                errors.Add($"{label}: no intro paragraph after the one-line summary.");
            else if (doc.IntroLength > rules.MaxIntro)
                errors.Add($"{label}: intro paragraph is {doc.IntroLength} characters (max {rules.MaxIntro}, 2–3 short sentences).");
            var longIntro = doc.IntroSentences.Where(s => s.Length > rules.MaxIntroSentence).ToList();
            if (longIntro.Count > 0)
                warnings.Add($"{label}: intro sentences longer than {rules.MaxIntroSentence} characters: {longIntro.Count}. Split each into sentences of one point (e.g. {Clip(longIntro[0])}).");
            if (doc.IntroFootnotes > MaxIntroFootnotes)
                warnings.Add($"{label}: footnote markers in the intro paragraph: {doc.IntroFootnotes} (max {MaxIntroFootnotes}). Say the term in plain words there and footnote it in the bullet that uses it.");
            RequireSection(doc, label, rules.WhyHeading, 1, 3, errors);
            RequireSection(doc, label, rules.PointsHeading, 3, 6, errors);
            // 각주까지 세면 긴 기사에서 에이전트가 필요한 각주를 뺀다(2026-12-04호 1위: 본문 1,190자에 각주 4개를 달자 1,785자).
            var length = FootnoteRef().Replace(FootnoteLine().Replace(body, ""), "").TrimEnd().Length;
            if (length > rules.MaxSummary)
                errors.Add($"{label}: summary is {length} characters (max {rules.MaxSummary}, target {rules.SummaryTarget}, footnotes not counted).");
            else if (length > rules.SoftMaxSummary)
                warnings.Add($"{label}: summary is {length} characters (target {rules.SummaryTarget}, footnotes not counted).");
        }

        var comments = raw?.Comments.Count(c => !c.Deleted) ?? 0;
        if (comments >= MinCommentsForReaction)
        {
            var total = Math.Max(raw!.TotalComments, comments);
            RequireSection(doc, label, rules.ReactionHeading,
                total >= ManyComments ? 2 : 1,
                total >= VeryManyComments ? 4 : total >= ManyComments ? 3 : 2, errors);
        }

        var order = rules.HeadingOrder;
        var known = doc.Sections.Select(s => s.Heading).Where(h => order.Contains(h)).ToList();
        if (!known.SequenceEqual(known.OrderBy(h => Array.IndexOf(order, h))))
            errors.Add($"{label}: subheadings go in this order: {string.Join(" → ", order)}.");
        foreach (var unknown in doc.Sections.Select(s => s.Heading).Where(h => !order.Contains(h)))
            warnings.Add($"{label}: subheading not in the template: ### {unknown} (allowed: {string.Join(", ", order)})");

        var longBullets = doc.Sections.Where(s => s.Heading != rules.ReactionHeading).SelectMany(s => s.Bullets).Where(b => b.Length > rules.MaxBullet).ToList();
        if (longBullets.Count > 0)
            warnings.Add($"{label}: bullets longer than {rules.MaxBullet} characters: {longBullets.Count} (e.g. {Clip(longBullets[0])}).");
        if (doc.Sections.FirstOrDefault(s => s.Heading == rules.ReactionHeading) is { } reaction)
        {
            var bullets = reaction.Bullets.Select(Sentences).ToList();
            var crowded = bullets.Count(sentences => sentences.Count > MaxReactionSentences);
            if (crowded > 0)
                warnings.Add($"{label}: bullets under ### {rules.ReactionHeading} with more than {MaxReactionSentences} sentences: {crowded} (one sentence for the claim and one for the rebuttal per point).");
            var longSentences = bullets.SelectMany(sentences => sentences).Where(s => s.Length > rules.MaxReactionSentence).ToList();
            if (longSentences.Count > 0)
                warnings.Add($"{label}: sentences under ### {rules.ReactionHeading} longer than {rules.MaxReactionSentence} characters: {longSentences.Count}. Split a claim and its rebuttal into two sentences (e.g. {Clip(longSentences[0])}).");
        }

        if (rules.WrongStyle is { } wrongStyle)
        {
            var plain = doc.Sentences.Where(s => wrongStyle.IsMatch(s)).ToList();
            if (plain.Count > 0)
                errors.Add($"{label}: sentences not in {rules.StyleName}: {plain.Count} (e.g. {string.Join(" / ", plain.Take(2).Select(Clip))}).");
        }

        if (doc.BoldLines > 0)
            errors.Add($"{label}: lines outside the one-line summary that use bold (**): {doc.BoldLines}. Use bold only in the one-line summary.");

        // 8. 각주: 내용이 없는 표시는 화면에 "[^1]" 글자 그대로 나오고, 표시가 없는 내용은 렌더러가 말없이 버린다.
        var undefined = doc.FootnoteRefs.Where(r => !doc.Footnotes.ContainsKey(r)).Distinct().ToList();
        if (undefined.Count > 0)
            errors.Add($"{label}: footnote markers without a definition at the end of the body: {string.Join(", ", undefined.Select(r => $"[^{r}]"))}");
        var unused = doc.Footnotes.Keys.Where(k => !doc.FootnoteRefs.Contains(k)).ToList();
        if (unused.Count > 0)
            errors.Add($"{label}: footnote definitions without a marker in the body: {string.Join(", ", unused.Select(k => $"[^{k}]:"))}");
        // 한 줄 요약은 1면에 글자 그대로 실리고, HN 본문 글에서는 각주 내용과 따로 그려져 표시가 풀리지 않는다.
        if (doc.OneLinerHasFootnote)
            errors.Add($"{label}: don't put a footnote on the one-line summary.");
        if (doc.Footnotes.Count > MaxFootnotes)
            warnings.Add($"{label}: footnotes: {doc.Footnotes.Count} (max {MaxFootnotes}).");
        var longFootnotes = doc.Footnotes.Values.Where(f => f.Length > rules.MaxFootnote).ToList();
        if (longFootnotes.Count > 0)
            warnings.Add($"{label}: footnotes longer than {rules.MaxFootnote} characters: {longFootnotes.Count} (e.g. {Clip(longFootnotes[0])}).");

        if (lang.IsDefault && body.Count(c => c == '·') is > 0 and var dots)
            warnings.Add($"{label}: middle dots (·): {dots}. List words with a comma and a space, and join a pair of shortened country names with a hyphen (미-중) (e.g. {Clip(body[Math.Max(0, body.IndexOf('·') - 10)..].ReplaceLineEndings(" "))}).");
    }

    private static void RequireSection(Doc doc, string label, string heading, int min, int max, List<string> errors)
    {
        var section = doc.Sections.FirstOrDefault(s => s.Heading == heading);
        if (section is null)
            errors.Add($"{label}: ### {heading} subheading is missing.");
        else if (section.Bullets.Count < min || section.Bullets.Count > max)
            errors.Add($"{label}: ### {heading} bullets: {section.Bullets.Count} ({min}~{max}).");
    }

    private sealed record Section(string Heading, List<string> Bullets);

    private sealed record Doc(string? OneLiner, int IntroLength, List<string> IntroSentences, int IntroFootnotes, List<Section> Sections, List<string> Sentences, int BoldLines,
        Dictionary<string, string> Footnotes, List<string> FootnoteRefs, bool OneLinerHasFootnote);

    private static Doc Parse(string body)
    {
        string? oneLiner = null;
        var introLength = 0;
        var introSentences = new List<string>();
        var introFootnotes = 0;
        var sections = new List<Section>();
        var sentences = new List<string>();
        var boldLines = 0;
        var footnotes = new Dictionary<string, string>();
        var footnoteRefs = new List<string>();
        var oneLinerHasFootnote = false;
        var inCode = false;
        var sawFirst = false;

        foreach (var rawLine in body.Replace("\r", "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode || line.Length == 0)
                continue;

            var definition = FootnoteDefinition().Match(line);
            if (definition.Success)
            {
                var note = definition.Groups[2].Value.Trim();
                footnotes[definition.Groups[1].Value] = note;
                AddSentences(StripMarks(note), sentences);
                continue;
            }
            var refs = FootnoteRef().Matches(line).Select(m => m.Groups[1].Value).ToList();
            footnoteRefs.AddRange(refs);

            if (!sawFirst)
            {
                sawFirst = true;
                oneLinerHasFootnote = refs.Count > 0;
                var bold = OneLinerPattern().Match(line);
                if (bold.Success)
                {
                    oneLiner = bold.Groups[1].Value.Trim();
                    AddSentences(oneLiner, sentences);
                    continue;
                }
            }
            if (line.Contains("**", StringComparison.Ordinal))
                boldLines++;

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                sections.Add(new Section(line[4..].Trim(), []));
                continue;
            }
            if (line.StartsWith('>'))
                continue;

            var bullet = BulletPattern().Match(line);
            var text = bullet.Success ? bullet.Groups[1].Value.Trim() : line;
            if (bullet.Success && sections.Count > 0)
                sections[^1].Bullets.Add(StripMarks(text));
            else if (sections.Count == 0)
            {
                introLength += StripMarks(text).Length;
                introSentences.AddRange(Sentences(StripMarks(text)));
                introFootnotes += refs.Count;
            }
            AddSentences(StripMarks(text), sentences);
        }

        return new Doc(oneLiner, introLength, introSentences, introFootnotes, sections, sentences, boldLines, footnotes, footnoteRefs, oneLinerHasFootnote);
    }

    private static void AddSentences(string text, List<string> sentences)
    {
        foreach (var sentence in Sentences(text))
        {
            var trimmed = TrailingQuotes().Replace(sentence, "");
            if (trimmed.Length > 0)
                sentences.Add(trimmed);
        }
    }

    private static List<string> Sentences(string text) =>
        SentenceSplit().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

    private static string StripMarks(string text) => FootnoteRef().Replace(text, "").Replace("**", "").Replace("`", "");

    private static string Clip(string text) => text.Length <= 40 ? text : text[..40] + "…";

    [GeneratedRegex(@"^\*\*(.+)\*\*$")]
    private static partial Regex OneLinerPattern();

    [GeneratedRegex(@"^(?:[-*]|\d+\.)\s+(.*)$")]
    private static partial Regex BulletPattern();

    [GeneratedRegex(@"^\[\^([^\]\s]+)\]:\s*(.*)$")]
    private static partial Regex FootnoteDefinition();

    [GeneratedRegex(@"\[\^([^\]\s]+)\]")]
    private static partial Regex FootnoteRef();

    [GeneratedRegex(@"^[ \t]*\[\^[^\]\s]+\]:.*\r?\n?", RegexOptions.Multiline)]
    private static partial Regex FootnoteLine();

    [GeneratedRegex(@"(?<=[.!?])\s+|(?<=[。！？])(?![」』）)\]”’""])\s*")]
    private static partial Regex SentenceSplit();

    [GeneratedRegex(@"[""'”’)\]」』）]+$")]
    private static partial Regex TrailingQuotes();
}
