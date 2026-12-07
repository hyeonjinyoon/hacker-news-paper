namespace HnPaper.Web.Services;

public sealed record UiText
{
    public required string SiteDescription { get; init; }
    public required string OgImageAlt { get; init; }
    public required string Language { get; init; }
    public required string QuoteOpen { get; init; }
    public required string QuoteClose { get; init; }
    public required string ListSeparator { get; init; }

    public required string Shortcuts { get; init; }
    public required string Sections { get; init; }
    // 상단 메뉴는 로고와 아이콘 사이 한 줄(1001px 화면에서 약 490px), 휴대폰에서는 뒤의 네 개가 343px에 들어가야 한다.
    // 일본어는 섹션 제목(Popular, MostCommented, PastEditions)을 그대로 쓰면 넘쳐서 메뉴에만 짧은 말을 쓴다.
    public required string NavTop { get; init; }
    public required string NavPopular { get; init; }
    public required string NavComments { get; init; }
    public required string NavRanking { get; init; }
    public required string NavPastEditions { get; init; }
    public required string Popular { get; init; }
    public required string MostCommented { get; init; }
    public required string PastEditions { get; init; }
    public required string SearchStories { get; init; }
    public required string OpenHackerNews { get; init; }
    public required string About { get; init; }
    public required string Copyright { get; init; }
    public required string SourceCode { get; init; }
    public required string VisitorsTitle { get; init; }
    public required string Visitors { get; init; }
    public required string Today { get; init; }
    public required string ThisWeek { get; init; }

    public required string DateFormat { get; init; }
    public required string HourFormat { get; init; }
    public required string AsOf { get; init; }
    public required string ShortDateEdition { get; init; }
    public required string MinutesAgo { get; init; }
    public required string HoursAgo { get; init; }
    public required string DaysAgo { get; init; }
    public required string Edition { get; init; }
    public required string Rank { get; init; }
    public required string Comments { get; init; }
    public required string Discuss { get; init; }

    public required string NoEditions { get; init; }
    public required string EditionNotTranslated { get; init; }
    public required string OtherStories { get; init; }
    public required string FrontPageRanking { get; init; }
    public required string ToTop { get; init; }
    public required string EditionNav { get; init; }
    public required string PrevEdition { get; init; }
    public required string NextEdition { get; init; }
    public required string AllEditions { get; init; }

    public required string Breadcrumb { get; init; }
    public required string ReadOriginal { get; init; }
    public required string ReadOriginalOnHn { get; init; }
    public required string ViewHnPost { get; init; }
    public required string Summary { get; init; }
    public required string Body { get; init; }
    public required string StoryNotTranslated { get; init; }
    public required string SeeOriginalSite { get; init; }
    public required string Footnotes { get; init; }
    public required string Footnote { get; init; }
    public required string CloseFootnote { get; init; }
    public required string OriginalLink { get; init; }
    public required string CommentCount { get; init; }
    public required string ViewHnComments { get; init; }
    public required string CommentsShown { get; init; }
    public required string NoComments { get; init; }
    public required string CommentsNotCollected { get; init; }
    public required string CommentsNotTranslated { get; init; }
    public required string DeletedComment { get; init; }
    public required string MoreComments { get; init; }
    public required string Expand { get; init; }
    public required string Collapse { get; init; }
    public required string ViewOnHn { get; init; }
    public required string StoryNav { get; init; }
    public required string PrevStory { get; init; }
    public required string NextStory { get; init; }
    public required string ToFrontPage { get; init; }
    public required string OtherStoriesInEdition { get; init; }

    public required string Search { get; init; }
    public required string SearchPlaceholder { get; init; }
    public required string SearchQuery { get; init; }
    public required string SearchResults { get; init; }
    public required string ResultCount { get; init; }
    public required string Sort { get; init; }
    public required string ByRelevance { get; init; }
    public required string ByDate { get; init; }
    public required string CorrectedBefore { get; init; }
    public required string CorrectedMiddle { get; init; }
    public required string CorrectedAfter { get; init; }
    public required string NoResults { get; init; }
    public required string ResultPages { get; init; }
    public required string PrevPage { get; init; }
    public required string NextPage { get; init; }
    public required string SearchAllHn { get; init; }

    public required string EditionCount { get; init; }
    public required string NotTranslatedBadge { get; init; }
    public required string Error { get; init; }
    public required string ErrorMessage { get; init; }
    public required string BackToFrontPage { get; init; }

    public string Quote(string text) => QuoteOpen + text + QuoteClose;

    public static readonly UiText Ko = new()
    {
        SiteDescription = "전날 Hacker News 1면 상위 30개 글을 매일 아침 한국어로 옮기는 신문형 페이지",
        OgImageAlt = "Hacker Newspaper — 전날 Hacker News 1면 상위 30개 글을 매일 아침 한국어로",
        Language = "언어",
        QuoteOpen = "‘",
        QuoteClose = "’",
        ListSeparator = ", ",

        Shortcuts = "바로가기",
        Sections = "섹션",
        NavTop = "주요뉴스",
        NavPopular = "많이 본 뉴스",
        NavComments = "댓글 많은 뉴스",
        NavRanking = "전체 순위",
        NavPastEditions = "지난 호",
        Popular = "많이 본 뉴스",
        MostCommented = "댓글 많은 뉴스",
        PastEditions = "지난 호",
        SearchStories = "기사 검색",
        OpenHackerNews = "Hacker News 열기",
        About = "매일 아침 전날 Hacker News(news.ycombinator.com) 1면에 오른 상위 30개 글의 제목을 한국어로 옮기고 짧게 요약합니다. 포인트와 댓글 수는 수집 시점의 값입니다.",
        Copyright = "각 글의 저작권은 원 출처에 있습니다.",
        SourceCode = "소스코드 GitHub ↗",
        VisitorsTitle = "순 방문자 수(한국 시간). 주간은 오늘을 포함한 최근 7일",
        Visitors = "방문자",
        Today = "오늘",
        ThisWeek = "주간",

        DateFormat = "yyyy년 M월 d일 dddd",
        HourFormat = "tt h시",
        AsOf = "{0} · {1} 기준",
        ShortDateEdition = "M월 d일 호",
        MinutesAgo = "{0}분 전",
        HoursAgo = "{0}시간 전",
        DaysAgo = "{0}일 전",
        Edition = "{0} 호",
        Rank = "{0}위",
        Comments = "댓글 {0}",
        Discuss = "토론하기",

        NoEditions = "아직 발행된 호가 없습니다.",
        EditionNotTranslated = "이 호는 아직 번역 전입니다. 원문 제목으로 표시합니다.",
        OtherStories = "그 밖의 뉴스",
        FrontPageRanking = "1면 전체 순위",
        ToTop = "맨 위로",
        EditionNav = "호 이동",
        PrevEdition = "← {0} 호",
        NextEdition = "{0} 호 →",
        AllEditions = "지난 호 전체",

        Breadcrumb = "위치",
        ReadOriginal = "원문 보기",
        ReadOriginalOnHn = "Hacker News 원문 보기",
        ViewHnPost = "Hacker News 글 보기",
        Summary = "요약",
        Body = "본문",
        // 맥미니의 ~/.local/hn-paper-watch/unread.sh(매일 07:00 텔레그램 알림)가 한국어 기사 페이지에서 "아직 번역 전입니다"를 찾으므로 바꾸면 거기도 고친다.
        StoryNotTranslated = "아직 번역 전입니다. 원문 소개를 그대로 보여 드립니다.",
        SeeOriginalSite = "원문 사이트에서 내용을 확인해 주세요.",
        Footnotes = "각주",
        Footnote = "각주 {0}",
        CloseFootnote = "각주 닫기",
        OriginalLink = "원문 링크",
        CommentCount = "댓글 {0}개",
        ViewHnComments = "Hacker News 댓글 보기",
        CommentsShown = "{0}개 표시",
        NoComments = "아직 댓글이 없습니다.",
        CommentsNotCollected = "댓글을 아직 수집하지 않았습니다.",
        CommentsNotTranslated = "댓글은 아직 번역 전이라 원문으로 보여 드립니다.",
        DeletedComment = "삭제된 댓글입니다.",
        MoreComments = "[{0}개 더]",
        Expand = "펼치기",
        Collapse = "접기",
        ViewOnHn = "Hacker News에서 보기 ↗",
        StoryNav = "기사 이동",
        PrevStory = "← 이전 기사 · {0}",
        NextStory = "다음 기사 · {0} →",
        ToFrontPage = "1면으로",
        OtherStoriesInEdition = "이 호의 다른 기사",

        Search = "검색",
        SearchPlaceholder = "기사 제목이나 내용으로 검색",
        SearchQuery = "검색어",
        SearchResults = "검색 결과",
        ResultCount = "{0}건",
        Sort = "정렬",
        ByRelevance = "정확도순",
        ByDate = "최신순",
        CorrectedBefore = "",
        CorrectedMiddle = " 대신 ",
        CorrectedAfter = " 검색 결과입니다.",
        NoResults = "‘{0}’에 맞는 기사가 없습니다. 다른 낱말이나 영어 원제로 찾아보세요.",
        ResultPages = "검색 결과 쪽",
        PrevPage = "← 이전",
        NextPage = "다음 →",
        SearchAllHn = "Hacker News 전체에서 ‘{0}’ 찾기 ↗",

        EditionCount = "{0}개 호",
        NotTranslatedBadge = "번역 전",
        Error = "오류",
        ErrorMessage = "페이지를 표시하는 중 오류가 났습니다.",
        BackToFrontPage = "1면으로 돌아가기",
    };

    public static readonly UiText Ja = new()
    {
        SiteDescription = "前日のHacker Newsトップページ上位30件を、毎朝日本語で届ける新聞スタイルのページ",
        OgImageAlt = "Hacker Newspaper — 前日のHacker Newsトップページ上位30件を毎朝日本語で",
        Language = "言語",
        QuoteOpen = "「",
        QuoteClose = "」",
        ListSeparator = "、",

        Shortcuts = "ショートカット",
        Sections = "セクション",
        NavTop = "トップ",
        NavPopular = "人気",
        NavComments = "コメント多数",
        NavRanking = "ランキング",
        NavPastEditions = "過去の号",
        Popular = "人気のニュース",
        MostCommented = "コメントの多いニュース",
        PastEditions = "バックナンバー",
        SearchStories = "記事を検索",
        OpenHackerNews = "Hacker Newsを開く",
        About = "毎朝、前日のHacker News（news.ycombinator.com）トップページに載った上位30件のタイトルを日本語に訳し、短く要約しています。ポイントとコメント数は収集時点のものです。",
        Copyright = "各記事の著作権は原著作者に帰属します。",
        SourceCode = "ソースコード GitHub ↗",
        VisitorsTitle = "ユニーク訪問者数（韓国時間）。週間は今日を含む直近7日間",
        Visitors = "訪問者",
        Today = "今日",
        ThisWeek = "週間",

        DateFormat = "yyyy年M月d日 dddd",
        HourFormat = "tt h時",
        AsOf = "{0} · {1}時点",
        ShortDateEdition = "M月d日号",
        MinutesAgo = "{0}分前",
        HoursAgo = "{0}時間前",
        DaysAgo = "{0}日前",
        Edition = "{0}号",
        Rank = "{0}位",
        Comments = "コメント {0}",
        Discuss = "議論する",

        NoEditions = "まだ発行された号がありません。",
        EditionNotTranslated = "この号はまだ翻訳されていません。原題のまま表示しています。",
        OtherStories = "その他のニュース",
        FrontPageRanking = "トップページ全ランキング",
        ToTop = "ページ上部へ",
        EditionNav = "号の移動",
        PrevEdition = "← {0}号",
        NextEdition = "{0}号 →",
        AllEditions = "バックナンバー一覧",

        Breadcrumb = "現在位置",
        ReadOriginal = "原文を読む",
        ReadOriginalOnHn = "Hacker Newsで原文を読む",
        ViewHnPost = "Hacker Newsの投稿を見る",
        Summary = "要約",
        Body = "本文",
        StoryNotTranslated = "まだ翻訳されていません。原文の紹介をそのまま表示しています。",
        SeeOriginalSite = "内容は原文サイトでご確認ください。",
        Footnotes = "脚注",
        Footnote = "脚注 {0}",
        CloseFootnote = "脚注を閉じる",
        OriginalLink = "原文リンク",
        CommentCount = "コメント {0}件",
        ViewHnComments = "Hacker Newsのコメントを見る",
        CommentsShown = "{0}件を表示",
        NoComments = "まだコメントはありません。",
        CommentsNotCollected = "コメントはまだ収集されていません。",
        CommentsNotTranslated = "コメントはまだ翻訳されていないため、原文のまま表示しています。",
        DeletedComment = "削除されたコメントです。",
        MoreComments = "[他{0}件]",
        Expand = "展開する",
        Collapse = "折りたたむ",
        ViewOnHn = "Hacker Newsで見る ↗",
        StoryNav = "記事の移動",
        PrevStory = "← 前の記事 · {0}",
        NextStory = "次の記事 · {0} →",
        ToFrontPage = "1面へ",
        OtherStoriesInEdition = "この号のほかの記事",

        Search = "検索",
        SearchPlaceholder = "記事のタイトルや内容で検索",
        SearchQuery = "検索語",
        SearchResults = "検索結果",
        ResultCount = "{0}件",
        Sort = "並べ替え",
        ByRelevance = "関連度順",
        ByDate = "新着順",
        CorrectedBefore = "",
        CorrectedMiddle = "の代わりに",
        CorrectedAfter = "で検索した結果です。",
        NoResults = "「{0}」に一致する記事はありません。別の言葉や英語の原題で検索してみてください。",
        ResultPages = "検索結果のページ",
        PrevPage = "← 前へ",
        NextPage = "次へ →",
        SearchAllHn = "Hacker News全体で「{0}」を検索 ↗",

        EditionCount = "全{0}号",
        NotTranslatedBadge = "未翻訳",
        Error = "エラー",
        ErrorMessage = "ページの表示中にエラーが発生しました。",
        BackToFrontPage = "1面に戻る",
    };

    public static readonly UiText Zh = new()
    {
        SiteDescription = "每天早晨把前一天 Hacker News 首页排名前 30 的文章整理成中文的报纸式页面",
        OgImageAlt = "Hacker Newspaper — 每天早晨用中文读前一天 Hacker News 首页前 30 篇文章",
        Language = "语言",
        QuoteOpen = "“",
        QuoteClose = "”",
        ListSeparator = "、",

        Shortcuts = "快捷链接",
        Sections = "栏目",
        NavTop = "要闻",
        NavPopular = "热门",
        NavComments = "热议",
        NavRanking = "完整排名",
        NavPastEditions = "往期",
        Popular = "热门新闻",
        MostCommented = "热议新闻",
        PastEditions = "往期",
        SearchStories = "搜索文章",
        OpenHackerNews = "打开 Hacker News",
        About = "每天早晨，我们把前一天登上 Hacker News（news.ycombinator.com）首页的前 30 篇文章的标题译成中文，并附上简短摘要。分数和评论数为采集时的数值。",
        Copyright = "各篇文章的版权归原出处所有。",
        SourceCode = "源代码 GitHub ↗",
        VisitorsTitle = "独立访客数（韩国时间）。本周为包含今天在内的最近 7 天",
        Visitors = "访客",
        Today = "今日",
        ThisWeek = "本周",

        DateFormat = "yyyy年M月d日 dddd",
        HourFormat = "tt h点",
        AsOf = "{0} · 截至{1}",
        ShortDateEdition = "M月d日刊",
        MinutesAgo = "{0} 分钟前",
        HoursAgo = "{0} 小时前",
        DaysAgo = "{0} 天前",
        Edition = "{0} 期",
        Rank = "第 {0} 名",
        Comments = "评论 {0}",
        Discuss = "参与讨论",

        NoEditions = "尚未发行任何一期。",
        EditionNotTranslated = "本期尚未翻译，暂以原文标题显示。",
        OtherStories = "其他新闻",
        FrontPageRanking = "首页完整排名",
        ToTop = "回到顶部",
        EditionNav = "期数导航",
        PrevEdition = "← {0} 期",
        NextEdition = "{0} 期 →",
        AllEditions = "全部往期",

        Breadcrumb = "当前位置",
        ReadOriginal = "查看原文",
        ReadOriginalOnHn = "在 Hacker News 查看原文",
        ViewHnPost = "查看 Hacker News 帖子",
        Summary = "摘要",
        Body = "正文",
        StoryNotTranslated = "尚未翻译，暂时显示原文简介。",
        SeeOriginalSite = "请前往原文网站查看内容。",
        Footnotes = "脚注",
        Footnote = "脚注 {0}",
        CloseFootnote = "关闭脚注",
        OriginalLink = "原文链接",
        CommentCount = "{0} 条评论",
        ViewHnComments = "查看 Hacker News 评论",
        CommentsShown = "显示 {0} 条",
        NoComments = "暂无评论。",
        CommentsNotCollected = "尚未采集评论。",
        CommentsNotTranslated = "评论尚未翻译，暂以原文显示。",
        DeletedComment = "该评论已删除。",
        MoreComments = "[另有 {0} 条]",
        Expand = "展开",
        Collapse = "收起",
        ViewOnHn = "在 Hacker News 查看 ↗",
        StoryNav = "文章导航",
        PrevStory = "← 上一篇 · {0}",
        NextStory = "下一篇 · {0} →",
        ToFrontPage = "返回头版",
        OtherStoriesInEdition = "本期其他文章",

        Search = "搜索",
        SearchPlaceholder = "按文章标题或内容搜索",
        SearchQuery = "搜索词",
        SearchResults = "搜索结果",
        ResultCount = "{0} 条",
        Sort = "排序",
        ByRelevance = "按相关度",
        ByDate = "按时间",
        CorrectedBefore = "已将",
        CorrectedMiddle = "更正为",
        CorrectedAfter = "进行搜索。",
        NoResults = "没有找到与“{0}”相关的文章。请换个词，或用英文原标题试试。",
        ResultPages = "搜索结果分页",
        PrevPage = "← 上一页",
        NextPage = "下一页 →",
        SearchAllHn = "在整个 Hacker News 中搜索“{0}” ↗",

        EditionCount = "共 {0} 期",
        NotTranslatedBadge = "未翻译",
        Error = "错误",
        ErrorMessage = "显示页面时出错了。",
        BackToFrontPage = "返回头版",
    };
}
