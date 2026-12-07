using System.Text.RegularExpressions;

namespace HnPaper.Web.Services;

/// <summary>
/// 소제목과 Unreadable 문장은 .claude/agents/hn-paper-article.md(중국어)와 hn-paper-article-translate.md(한국어·일본어)에 적힌 것과 글자 그대로 맞춰야 한다.
/// 본문 전체 분량의 한도(SoftMaxSummary, MaxSummary, MaxBody)는 중국어에만 둔다. 한국어·일본어 본문은 중국어 본문을 옮긴 글이라
/// 분량이 중국어 본문에서 정해지고, 한도를 따로 두면 옮기는 쪽이 내용을 줄이거나 중국어 본문을 한도보다 짧게 써야 한다.
/// </summary>
public sealed partial record LangRules(
    string WhyHeading, string PointsHeading, string AuthorHeading, string ReactionHeading, string Unreadable,
    int MinOneLiner, int MaxOneLiner, int MaxIntro, int? SoftMaxSummary, int? MaxSummary, string? SummaryTarget,
    int MaxBullet, int MaxReactionSentence, int MaxFootnote, int? MaxBody,
    Regex Script, Regex Distinct, Regex? Foreign, Regex BodyForeign, string BodyForeignName, Regex? WrongStyle, string StyleName)
{
    public string[] HeadingOrder { get; } = [WhyHeading, PointsHeading, AuthorHeading, ReactionHeading];

    public static LangRules For(Lang lang) => lang.Code switch
    {
        "ja" => Ja,
        "zh" => Zh,
        _ => Ko,
    };

    // 맥미니의 ~/.local/hn-paper-watch/unread.sh(매일 07:00 텔레그램 알림)가 한국어 기사 페이지에서 Unreadable 문장을 찾으므로 바꾸면 거기도 고친다.
    private static readonly LangRules Ko = new(
        "왜 중요한가", "핵심 내용", "작성자 설명", "HN 반응", "원문을 읽지 못했습니다",
        MinOneLiner: 15, MaxOneLiner: 80, MaxIntro: 220, SoftMaxSummary: null, MaxSummary: null, SummaryTarget: null,
        MaxBullet: 125, MaxReactionSentence: 125, MaxFootnote: 200, MaxBody: null,
        Script: Hangul(), Distinct: Hangul(), Foreign: null, BodyForeign: Han(), BodyForeignName: "한자",
        WrongStyle: KoreanPlainEnding(), StyleName: "합니다체");

    private static readonly LangRules Ja = new(
        "なぜ重要か", "要点", "投稿者の説明", "HNの反応", "原文を読めませんでした",
        MinOneLiner: 15, MaxOneLiner: 100, MaxIntro: 280, SoftMaxSummary: null, MaxSummary: null, SummaryTarget: null,
        MaxBullet: 125, MaxReactionSentence: 125, MaxFootnote: 250, MaxBody: null,
        Script: KanaOrHan(), Distinct: Kana(), Foreign: Hangul(), BodyForeign: HangulOrSimplified(), BodyForeignName: "한글·간체자",
        WrongStyle: JapanesePlainEnding(), StyleName: "です・ます体");

    private static readonly LangRules Zh = new(
        "为什么重要", "核心内容", "作者说明", "HN 讨论", "未能读取原文",
        MinOneLiner: 10, MaxOneLiner: 60, MaxIntro: 170, SoftMaxSummary: 1000, MaxSummary: 1300, SummaryTarget: "350~900자",
        MaxBullet: 75, MaxReactionSentence: 60, MaxFootnote: 150, MaxBody: 2300,
        Script: Han(), Distinct: Han(), Foreign: HangulOrKana(), BodyForeign: HangulOrKana(), BodyForeignName: "한글·가나",
        WrongStyle: null, StyleName: "");

    [GeneratedRegex(@"[가-힣]")]
    private static partial Regex Hangul();

    [GeneratedRegex(@"[ぁ-ゖァ-ヺ]")]
    private static partial Regex Kana();

    [GeneratedRegex(@"[ぁ-ゖァ-ヺ一-鿿]")]
    private static partial Regex KanaOrHan();

    [GeneratedRegex(@"[一-鿿]")]
    private static partial Regex Han();

    [GeneratedRegex(@"[가-힣ぁ-ゖァ-ヺ]")]
    private static partial Regex HangulOrKana();

    // 没·写·双·将·与·据처럼 일본 신자체와 모양이 같은 간체자는 넣으면 안 된다.
    [GeneratedRegex(@"[가-힣这们为说对时发开关过还样现实应问题认业产务动员级统设软络让给进种经间长门东车见马书买读讲话语请难变价吗个该无并编码库户态击仅订阅证试调则报构标项储钥]")]
    private static partial Regex HangulOrSimplified();

    [GeneratedRegex(@"(?:(?<!니)다|[요죠])[.!?]?$")]
    private static partial Regex KoreanPlainEnding();

    [GeneratedRegex(@"(?:だ|である|(?<!まし|でし)た|ない|る|(?<!でしょ|ましょ)う)[。．.！!？?]*$")]
    private static partial Regex JapanesePlainEnding();
}
