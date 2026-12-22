using System.Text.RegularExpressions;

namespace HnPaper.Web.Services;

/// <summary>
/// 소제목과 Unreadable 문장은 .claude/agents/hn-paper-article.md(중국어)와 hn-paper-article-translate.md(한국어)에 적힌 것과 글자 그대로 맞춰야 한다.
/// </summary>
public sealed partial record LangRules(
    string WhyHeading, string PointsHeading, string AuthorHeading, string ReactionHeading, string Unreadable,
    int MinOneLiner, int MaxOneLiner, int MaxIntro, int MaxIntroSentence, int? SoftMaxSummary, int? MaxSummary, string? SummaryTarget,
    int MaxBullet, int MaxReactionSentence, int MaxFootnote, int? MaxBody,
    Regex Script, Regex Distinct, Regex? Foreign, Regex BodyForeign, string BodyForeignName, Regex? WrongStyle, string StyleName)
{
    public string[] HeadingOrder { get; } = [WhyHeading, PointsHeading, AuthorHeading, ReactionHeading];

    public static LangRules For(Lang lang) => lang.Code switch
    {
        "zh" => Zh,
        _ => Ko,
    };

    // 맥미니의 ~/.local/hn-paper-watch/unread.sh(매일 07:00 텔레그램 알림)가 한국어 기사 페이지에서 Unreadable 문장을 찾으므로 바꾸면 거기도 고친다.
    private static readonly LangRules Ko = new(
        "왜 중요한가", "핵심 내용", "작성자 설명", "HN 반응", "원문을 읽지 못했습니다",
        MinOneLiner: 15, MaxOneLiner: 80, MaxIntro: 190, MaxIntroSentence: 80, SoftMaxSummary: null, MaxSummary: null, SummaryTarget: null,
        MaxBullet: 125, MaxReactionSentence: 125, MaxFootnote: 200, MaxBody: null,
        Script: Hangul(), Distinct: Hangul(), Foreign: null, BodyForeign: Han(), BodyForeignName: "Han (한자)",
        WrongStyle: KoreanPlainEnding(), StyleName: "the formal polite style (합니다체)");

    private static readonly LangRules Zh = new(
        "为什么重要", "核心内容", "作者说明", "HN 讨论", "未能读取原文",
        MinOneLiner: 10, MaxOneLiner: 50, MaxIntro: 120, MaxIntroSentence: 55, SoftMaxSummary: 1000, MaxSummary: 1300, SummaryTarget: "500~1000",
        MaxBullet: 75, MaxReactionSentence: 60, MaxFootnote: 150, MaxBody: 2300,
        Script: Han(), Distinct: Han(), Foreign: HangulOrKana(), BodyForeign: HangulOrKana(), BodyForeignName: "Hangul or kana",
        WrongStyle: null, StyleName: "");

    [GeneratedRegex(@"[가-힣]")]
    private static partial Regex Hangul();

    [GeneratedRegex(@"[一-鿿]")]
    private static partial Regex Han();

    [GeneratedRegex(@"[가-힣ぁ-ゖァ-ヺ]")]
    private static partial Regex HangulOrKana();

    [GeneratedRegex(@"(?:(?<!니)다|[요죠])[.!?]?$")]
    private static partial Regex KoreanPlainEnding();
}
