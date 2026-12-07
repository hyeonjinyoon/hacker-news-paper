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
    private const int MinOwnLetters = 10;
    private const int MaxForeignLetters = 20;

    public static void Check(Lang lang, string label, RawStory story, RawItem? raw, string body, List<string> errors, List<string> warnings)
    {
        var rules = LangRules.For(lang);
        var isSelfPost = story.Url.StartsWith("https://news.ycombinator.com/item?id=", StringComparison.Ordinal);
        var doc = Parse(body);

        // 0. 그 언어로 썼는지
        if (rules.Distinct.Count(body) < MinOwnLetters)
            errors.Add($"{label}: 본문이 {lang.KoreanName}로 쓰이지 않았습니다.");
        else if (rules.BodyForeign.Count(body) is > 0 and var foreign)
        {
            var message = $"{label}: 본문에 {rules.BodyForeignName}가 {foreign}자 있습니다. 옮기다 남은 글자면 {lang.KoreanName}로 고칩니다(예: {Clip(body[Math.Max(0, rules.BodyForeign.Match(body).Index - 10)..].ReplaceLineEndings(" "))}).";
            if (foreign > MaxForeignLetters)
                errors.Add(message);
            else
                warnings.Add(message);
        }

        // 1. 굵은 한 줄 요약(1면 요약으로도 쓰인다)
        if (doc.OneLiner is null)
            errors.Add($"{label}: 본문 첫 줄은 **굵은 한 줄 요약**이어야 합니다.");
        else if (doc.OneLiner.Length < rules.MinOneLiner || doc.OneLiner.Length > rules.MaxOneLiner)
            errors.Add($"{label}: 한 줄 요약이 {doc.OneLiner.Length}자입니다({rules.MinOneLiner}~{rules.MaxOneLiner}자).");

        // 2. 외부 기사 요약의 틀과 분량
        if (!isSelfPost && !body.Contains(rules.Unreadable, StringComparison.Ordinal))
        {
            if (doc.IntroLength == 0)
                errors.Add($"{label}: 한 줄 요약 다음에 도입 문단이 없습니다.");
            else if (doc.IntroLength > rules.MaxIntro)
                errors.Add($"{label}: 도입 문단이 {doc.IntroLength}자입니다(최대 {rules.MaxIntro}자, 2문장 안팎).");
            RequireSection(doc, label, rules.WhyHeading, 1, 3, errors);
            RequireSection(doc, label, rules.PointsHeading, 3, 5, errors);
            // 각주까지 세면 긴 기사에서 에이전트가 필요한 각주를 뺀다(2026-12-04호 1위: 본문 1,190자에 각주 4개를 달자 1,785자).
            var length = FootnoteRef().Replace(FootnoteLine().Replace(body, ""), "").TrimEnd().Length;
            // 한국어·일본어는 한도가 null이라 두 비교가 모두 거짓이다(LangRules).
            if (length > rules.MaxSummary)
                errors.Add($"{label}: 요약이 {length}자입니다(최대 {rules.MaxSummary}자, 목표 {rules.SummaryTarget}, 각주는 세지 않음).");
            else if (length > rules.SoftMaxSummary)
                warnings.Add($"{label}: 요약이 {length}자입니다(목표 {rules.SummaryTarget}, 각주는 세지 않음).");
        }

        // 3. HN 반응: 댓글이 어느 정도 있으면 반드시 넣는다.
        var comments = raw?.Comments.Count(c => !c.Deleted) ?? 0;
        if (comments >= MinCommentsForReaction)
        {
            var total = Math.Max(raw!.TotalComments, comments);
            RequireSection(doc, label, rules.ReactionHeading,
                total >= ManyComments ? 2 : 1,
                total >= VeryManyComments ? 4 : total >= ManyComments ? 3 : 2, errors);
        }

        // 4. 소제목은 정해진 것만, 정해진 순서로
        var order = rules.HeadingOrder;
        var known = doc.Sections.Select(s => s.Heading).Where(h => order.Contains(h)).ToList();
        if (!known.SequenceEqual(known.OrderBy(h => Array.IndexOf(order, h))))
            errors.Add($"{label}: 소제목 순서는 {string.Join(" → ", order)}입니다.");
        foreach (var unknown in doc.Sections.Select(s => s.Heading).Where(h => !order.Contains(h)))
            warnings.Add($"{label}: 틀에 없는 소제목입니다: ### {unknown} (쓸 수 있는 소제목: {string.Join(", ", order)})");

        // 5. 글머리표는 한 문장으로 짧게
        var longBullets = doc.Sections.Where(s => s.Heading != rules.ReactionHeading).SelectMany(s => s.Bullets).Where(b => b.Length > rules.MaxBullet).ToList();
        if (longBullets.Count > 0)
            warnings.Add($"{label}: {rules.MaxBullet}자가 넘는 글머리표가 {longBullets.Count}개 있습니다(예: {Clip(longBullets[0])}).");
        if (doc.Sections.FirstOrDefault(s => s.Heading == rules.ReactionHeading) is { } reaction)
        {
            var bullets = reaction.Bullets.Select(Sentences).ToList();
            var crowded = bullets.Count(sentences => sentences.Count > MaxReactionSentences);
            if (crowded > 0)
                warnings.Add($"{label}: ### {rules.ReactionHeading}에 문장이 {MaxReactionSentences}개를 넘는 글머리표가 {crowded}개 있습니다(쟁점 하나에 주장 한 문장, 반론 한 문장까지).");
            var longSentences = bullets.SelectMany(sentences => sentences).Where(s => s.Length > rules.MaxReactionSentence).ToList();
            if (longSentences.Count > 0)
                warnings.Add($"{label}: ### {rules.ReactionHeading}에 {rules.MaxReactionSentence}자가 넘는 문장이 {longSentences.Count}개 있습니다. 주장과 반론을 한 문장에 묶지 말고 두 문장으로 나눕니다(예: {Clip(longSentences[0])}).");
        }

        // 6. 문체
        if (rules.WrongStyle is { } wrongStyle)
        {
            var plain = doc.Sentences.Where(s => wrongStyle.IsMatch(s)).ToList();
            if (plain.Count > 0)
                errors.Add($"{label}: {rules.StyleName}가 아닌 문장이 {plain.Count}개 있습니다(예: {string.Join(" / ", plain.Take(2).Select(Clip))}).");
        }

        // 7. 굵게는 한 줄 요약에만
        if (doc.BoldLines > 0)
            errors.Add($"{label}: 한 줄 요약 밖에 굵게(**)를 쓴 줄이 {doc.BoldLines}개 있습니다. 굵게는 한 줄 요약에만 씁니다.");

        // 8. 각주: 내용이 없는 표시는 화면에 "[^1]" 글자 그대로 나오고, 표시가 없는 내용은 렌더러가 말없이 버린다.
        var undefined = doc.FootnoteRefs.Where(r => !doc.Footnotes.ContainsKey(r)).Distinct().ToList();
        if (undefined.Count > 0)
            errors.Add($"{label}: 본문 끝에 내용이 없는 각주 표시가 있습니다: {string.Join(", ", undefined.Select(r => $"[^{r}]"))}");
        var unused = doc.Footnotes.Keys.Where(k => !doc.FootnoteRefs.Contains(k)).ToList();
        if (unused.Count > 0)
            errors.Add($"{label}: 본문에 표시가 없는 각주 내용이 있습니다: {string.Join(", ", unused.Select(k => $"[^{k}]:"))}");
        // 한 줄 요약은 1면에 글자 그대로 실리고, HN 본문 글에서는 각주 내용과 따로 그려져 표시가 풀리지 않는다.
        if (doc.OneLinerHasFootnote)
            errors.Add($"{label}: 한 줄 요약에는 각주를 달지 않습니다.");
        if (doc.Footnotes.Count > MaxFootnotes)
            warnings.Add($"{label}: 각주가 {doc.Footnotes.Count}개입니다(최대 {MaxFootnotes}개).");
        var longFootnotes = doc.Footnotes.Values.Where(f => f.Length > rules.MaxFootnote).ToList();
        if (longFootnotes.Count > 0)
            warnings.Add($"{label}: {rules.MaxFootnote}자가 넘는 각주가 {longFootnotes.Count}개 있습니다(예: {Clip(longFootnotes[0])}).");
    }

    private static void RequireSection(Doc doc, string label, string heading, int min, int max, List<string> errors)
    {
        var section = doc.Sections.FirstOrDefault(s => s.Heading == heading);
        if (section is null)
            errors.Add($"{label}: ### {heading} 소제목이 없습니다.");
        else if (section.Bullets.Count < min || section.Bullets.Count > max)
            errors.Add($"{label}: ### {heading} 글머리표가 {section.Bullets.Count}개입니다({min}~{max}개).");
    }

    private sealed record Section(string Heading, List<string> Bullets);

    private sealed record Doc(string? OneLiner, int IntroLength, List<Section> Sections, List<string> Sentences, int BoldLines,
        Dictionary<string, string> Footnotes, List<string> FootnoteRefs, bool OneLinerHasFootnote);

    /// <summary>스킬이 쓰는 단순한 마크다운(굵은 첫 줄, 문단, ### 소제목, - 글머리표, 코드 블록, 인용)을 줄 단위로 읽는다.</summary>
    private static Doc Parse(string body)
    {
        string? oneLiner = null;
        var introLength = 0;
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
                continue;   // 인용은 남의 말이라 문체 검사에서 뺀다

            var bullet = BulletPattern().Match(line);
            var text = bullet.Success ? bullet.Groups[1].Value.Trim() : line;
            if (bullet.Success && sections.Count > 0)
                sections[^1].Bullets.Add(StripMarks(text));
            else if (sections.Count == 0)
                introLength += StripMarks(text).Length;
            AddSentences(StripMarks(text), sentences);
        }

        return new Doc(oneLiner, introLength, sections, sentences, boldLines, footnotes, footnoteRefs, oneLinerHasFootnote);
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
