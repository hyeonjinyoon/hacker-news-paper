using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public static class Cli
{
    private const int StoryCount = 30;
    private const int DefaultComments = 30;
    // hn-paper-article.md가 "30,000자에서 잘림"과 함께 이 숫자를 적어 두었다. 바꾸면 그쪽도 고친다.
    private const int PageTextLimit = 30_000;
    private const int BrowserSlots = 6;

    public static async Task<int> RunAsync(string[] args)
    {
        var options = PaperOptions.Resolve(Environment.GetEnvironmentVariable("Paper__DataDirectory"));
        return args[0] switch
        {
            "collect" => await CollectAsync(options, args),
            "collect-items" => await CollectItemsAsync(options, args),
            "collect-thumbs" => await CollectThumbsAsync(options, args),
            "collect-fill" => await CollectFillAsync(options, args),
            "recollect" => await RecollectAsync(options, args),
            "reuse" => Reuse(options, args),
            "merge-comments" => MergeComments(options, args),
            "read-page" => await ReadPageAsync(args),
            _ => Validate(options, args),
        };
    }

    private static async Task<int> CollectAsync(PaperOptions options, string[] args)
    {
        using var http = HnCollector.CreateHttpClient();
        await using var browser = new BrowserFetcher();
        var collector = new HnCollector(http, browser);
        var edition = await collector.CollectAsync(StoryCount, CancellationToken.None);

        var path = Option(args, "--out") is { } outPath ? Path.GetFullPath(outPath) : options.RawPath(edition.Date);
        PaperJson.Write(path, edition);

        var itemsDir = Path.Combine(Path.GetDirectoryName(path)!, edition.Date);
        var totals = await collector.CollectItemsAsync(edition, CommentLimit(args),
            id => Path.Combine(itemsDir, id + ".json"), CancellationToken.None);
        edition = HnCollector.WithCommentTotals(edition, totals);
        PaperJson.Write(path, edition);

        // 시험 수집(--out)일 때는 data/img를 건드리지 않는다.
        var thumbs = Option(args, "--out") is null
            ? await new ThumbnailMaker(http, options).MakeAllAsync(edition, CancellationToken.None)
            : (Made: 0, Skipped: 0);

        var images = edition.Stories.Count(s => s.Image is not null);
        var descriptions = edition.Stories.Count(s => s.Description is not null);
        Console.WriteLine($"수집 완료: {edition.Date} · {edition.Stories.Count}개 (이미지 {images}, WebP 이미지 {thumbs.Made}, 설명 {descriptions}, 기사별 댓글 파일 {totals.Count}, 브라우저로 다시 연 원문 {browser.Opened}, HN 본문 링크에서 찾은 이미지 {collector.FromTextLinks}, [dupe]로 뺀 글 {collector.Dupes.Count})");
        Console.WriteLine(path);
        return 0;
    }

    private static async Task<int> CollectItemsAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("수집본이 있는 날짜를 주세요. 예: collect-items 2026-10-04");
            return 2;
        }

        var edition = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        using var http = HnCollector.CreateHttpClient();
        var totals = await new HnCollector(http).CollectItemsAsync(edition, CommentLimit(args),
            id => options.RawItemPath(date, id), CancellationToken.None);
        PaperJson.Write(options.RawPath(date), HnCollector.WithCommentTotals(edition, totals));
        Console.WriteLine($"기사별 댓글 수집 완료: {date} · {totals.Count}/{edition.Stories.Count}개");
        return totals.Count == edition.Stories.Count ? 0 : 1;
    }

    private static async Task<int> CollectThumbsAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("수집본이 있는 날짜를 주세요. 예: collect-thumbs 2026-10-04");
            return 2;
        }

        var edition = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        using var http = HnCollector.CreateHttpClient();
        var (made, skipped) = await new ThumbnailMaker(http, options).MakeAllAsync(edition, CancellationToken.None);
        Console.WriteLine($"대표 이미지 압축 완료: {date} · {made}개 저장, {skipped}개는 원본 주소 사용(내려받기·디코딩 실패)");
        return 0;
    }

    private static async Task<int> CollectFillAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("수집본이 있는 날짜를 주세요. 예: collect-fill 2026-10-04");
            return 2;
        }

        var edition = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        using var http = HnCollector.CreateHttpClient();
        await using var browser = new BrowserFetcher();
        var collector = new HnCollector(http, browser);
        var (filled, added) = await collector.FillAsync(edition, StoryCount, CancellationToken.None);
        PaperJson.Write(options.RawPath(date), filled);

        // 새로 넣은 기사만 댓글과 대표 이미지를 모은다. 이미 번역한 기사의 댓글 수집본은 건드리지 않는다.
        var addedOnly = edition with { Stories = added };
        var totals = await collector.CollectItemsAsync(addedOnly, CommentLimit(args),
            id => options.RawItemPath(date, id), CancellationToken.None);
        PaperJson.Write(options.RawPath(date), HnCollector.WithCommentTotals(filled, totals));
        var thumbs = await new ThumbnailMaker(http, options).MakeAllAsync(addedOnly, CancellationToken.None);

        var keptIds = filled.Stories.Select(s => s.Id).ToHashSet();
        var removed = edition.Stories.Where(s => !keptIds.Contains(s.Id)).ToList();
        foreach (var story in removed)
            Console.WriteLine($"뺌: {story.Rank}위 {story.Id} {story.Title} ({(story.Excluded ? $"{story.Type}, {story.By}, {story.Points?.ToString() ?? "-"}포인트" : collector.Dupes.Contains(story.Id) ? "HN [dupe] 표시" : "앞 순위 글과 같은 원문이나 같은 사이트·제목")})");
        Console.WriteLine($"보충 완료: {date} · {removed.Count}개 뺌, {added.Count}개 추가 (WebP 이미지 {thumbs.Made}, 기사별 댓글 파일 {totals.Count})");
        foreach (var story in added)
            Console.WriteLine($"{story.Rank}위 {story.Id} {story.Title}");
        return 0;
    }

    private static async Task<int> RecollectAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("수집본이 있는 날짜를 주세요. 예: recollect 2026-10-04");
            return 2;
        }

        var edition = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        var dryRun = args.Contains("--dry-run");
        using var http = HnCollector.CreateHttpClient();
        await using var browser = new BrowserFetcher();
        var collector = new HnCollector(http, dryRun ? null : browser);
        var (recollected, added) = await collector.RecollectAsync(edition, StoryCount, CancellationToken.None);

        var oldById = edition.Stories.ToDictionary(s => s.Id);
        var newIds = recollected.Stories.Select(s => s.Id).ToHashSet();
        var removed = edition.Stories.Where(s => !newIds.Contains(s.Id)).ToList();
        var kept = recollected.Stories.Where(s => oldById.ContainsKey(s.Id)).ToList();
        Console.WriteLine($"다시 수집{(dryRun ? "(미리보기)" : "")}: {date} ({recollected.Day} UTC 목록) · 그대로 {kept.Count}개(같은 순위 {kept.Count(s => oldById[s.Id].Rank == s.Rank)}), 빠짐 {removed.Count}개, 새로 {added.Count}개");
        foreach (var story in removed)
            Console.WriteLine($"빠짐: {story.Rank}위 {story.Id} {story.Title}");
        foreach (var story in added)
            Console.WriteLine($"새로: {story.Rank}위 {story.Id} {story.Title}");
        foreach (var story in kept.Where(s => oldById[s.Id].Rank != s.Rank))
            Console.WriteLine($"순위: {oldById[story.Id].Rank}위 → {story.Rank}위 {story.Id} {story.Title}");
        foreach (var story in kept.Where(s => oldById[s.Id].Title != s.Title))
            Console.WriteLine($"제목 바뀜: {story.Rank}위 {story.Id} {oldById[story.Id].Title} → {story.Title}");
        if (dryRun)
            return 0;

        PaperJson.Write(options.RawPath(date), recollected);
        // 남은 기사의 댓글 수집본은 그대로 둔다. 이미 번역한 댓글과 맞춰 있고, 다시 받으면 순서가 바뀐 댓글을 모두 다시 번역해야 한다.
        var addedOnly = recollected with { Stories = added };
        var totals = await collector.CollectItemsAsync(addedOnly, CommentLimit(args),
            id => options.RawItemPath(date, id), CancellationToken.None);
        PaperJson.Write(options.RawPath(date), HnCollector.WithCommentTotals(recollected, totals));
        var thumbs = await new ThumbnailMaker(http, options).MakeAllAsync(addedOnly, CancellationToken.None);
        Console.WriteLine($"저장: {options.RawPath(date)} (새 기사의 WebP 이미지 {thumbs.Made}, 기사별 댓글 파일 {totals.Count}/{added.Count}, 브라우저로 다시 연 원문 {browser.Opened})");
        return totals.Count == added.Count ? 0 : 1;
    }

    private static int Reuse(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("수집본이 있는 날짜를 주세요. 예: reuse 2026-10-04");
            return 2;
        }
        if (LangOption(args) is not { } lang)
            return 2;

        var result = TranslationReuse.Apply(options, lang, date);
        Console.WriteLine($"번역 재사용: {date} ({lang.KoreanName})");
        Console.WriteLine($"제목: 이 호 {result.Titles.Kept}개, 지난 호에서 가져옴 {result.Titles.Carried}개, 새로 번역 {result.Titles.Missing}개");
        Console.WriteLine($"본문: 이 호 {result.Bodies.Kept}개, 지난 호에서 가져옴 {result.Bodies.Carried}개, 새로 작성 {result.Bodies.Missing}개");
        Console.WriteLine($"댓글: 이 호 {result.Comments.Kept}개, 지난 호에서 가져옴 {result.Comments.Carried}개, 새로 번역 {result.Comments.Missing}개");
        if (result.NeedTitle.Count > 0)
        {
            Console.WriteLine("제목을 새로 번역할 기사:");
            foreach (var story in result.NeedTitle)
                Console.WriteLine($"{story.Rank}위 {story.Id} {story.Title}");
        }
        return 0;
    }

    private static int MergeComments(PaperOptions options, string[] args)
    {
        if (LangOption(args) is not { } lang)
            return 2;
        var date = args.Length > 1 ? args[1] : null;
        long id = 0;
        if (date is null || !Kst.DatePattern.IsMatch(date) || args.Length < 3 || !long.TryParse(args[2], out id)
            || !File.Exists(options.RawItemPath(date, id)) || !File.Exists(options.NewCommentsPath(lang, date, id)))
        {
            Console.Error.WriteLine($"날짜와 기사 id를 주고, 새로 번역한 댓글을 data/{lang.Code}/{{날짜}}/{{id}}.comments.new.json에 먼저 쓰세요. 예: merge-comments 2026-10-04 49949235{(lang.IsDefault ? "" : $" --lang {lang.Code}")}");
            return 2;
        }

        try
        {
            var counts = TranslationReuse.MergeComments(options, lang, date, id);
            Console.WriteLine($"댓글 병합: {id} · 새 번역 {counts.Carried}개 + 기존 {counts.Kept}개, 빠진 댓글 {counts.Missing}개");
            return counts.Missing == 0 ? 0 : 1;
        }
        catch (System.Text.Json.JsonException e)
        {
            Console.Error.WriteLine($"새 댓글 번역 파일을 읽지 못했습니다: {e.Message}");
            return 1;
        }
    }

    private static int Validate(PaperOptions options, string[] args)
    {
        if (LangOption(args) is not { } lang)
            return 2;
        var date = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : LatestRawDate(options);
        if (date is null || !Kst.DatePattern.IsMatch(date))
        {
            Console.Error.WriteLine("검사할 날짜를 찾지 못했습니다. 예: validate 2026-10-04");
            return 2;
        }
        var onlyIds = args.Skip(2).Select(a => long.TryParse(a, out var id) ? id : (long?)null).OfType<long>().ToHashSet();
        var part = Option(args, "--part");
        if (part is not (null or "body" or "comments"))
        {
            Console.Error.WriteLine("--part는 body 또는 comments만 쓸 수 있습니다.");
            return 2;
        }

        var rawPath = options.RawPath(date);
        var titlesPath = options.TitlesPath(lang, date);
        if (!File.Exists(rawPath))
        {
            Console.Error.WriteLine($"수집본이 없습니다: {rawPath}");
            return 2;
        }
        if (!File.Exists(titlesPath))
        {
            Console.Error.WriteLine($"번역본이 없습니다: {titlesPath}");
            return 1;
        }

        RawEdition raw;
        TranslatedEdition titles;
        try
        {
            raw = PaperJson.Read<RawEdition>(rawPath)!;
            titles = PaperJson.Read<TranslatedEdition>(titlesPath)!;
        }
        catch (System.Text.Json.JsonException e)
        {
            Console.Error.WriteLine($"JSON을 읽지 못했습니다: {e.Message}");
            return 1;
        }

        // 서브에이전트가 자기 몫(--part)만 검사할 때는 1면 번역본 검사를 건너뛴다.
        var (errors, warnings) = part is null ? EditionValidator.Validate(lang, raw, titles) : ([], []);

        var items = raw.Stories.Where(s => !s.Excluded && (onlyIds.Count == 0 || onlyIds.Contains(s.Id))).ToList();
        foreach (var story in items)
        {
            var rawItemPath = options.RawItemPath(date, story.Id);
            var bodyPath = options.BodyPath(lang, date, story.Id);
            try
            {
                var rawItem = File.Exists(rawItemPath) ? PaperJson.Read<RawItem>(rawItemPath) : null;
                var body = File.Exists(bodyPath) ? PaperJson.Read<TranslatedItem>(bodyPath) : null;
                var commentsPath = options.CommentsPath(lang, date, story.Id);
                var comments = File.Exists(commentsPath) ? PaperJson.Read<TranslatedComments>(commentsPath) : null;
                EditionValidator.ValidateItem(lang, story, rawItem, body, comments, errors, warnings, part);
            }
            catch (System.Text.Json.JsonException e)
            {
                errors.Add($"{story.Rank}위(id {story.Id}) 중간 페이지 JSON을 읽지 못했습니다: {e.Message}");
            }
        }

        foreach (var warning in warnings)
            Console.WriteLine($"경고: {warning}");
        foreach (var error in errors)
            Console.WriteLine($"오류: {error}");
        Console.WriteLine(errors.Count == 0
            ? $"검사 통과: {date} ({lang.KoreanName}) · 기사 {titles.Stories?.Count ?? 0}개, 중간 페이지 {items.Count}개, 경고 {warnings.Count}개"
            : $"검사 실패: {date} ({lang.KoreanName}) · 오류 {errors.Count}개, 경고 {warnings.Count}개");
        return errors.Count == 0 ? 0 : 1;
    }

    private static async Task<int> ReadPageAsync(string[] args)
    {
        var url = args.Length > 1 && Uri.TryCreate(args[1], UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u : null;
        var outPath = Option(args, "--out");
        if (url is null || outPath is null)
        {
            Console.Error.WriteLine("http(s) 주소와 글을 저장할 파일을 주세요. 예: read-page https://example.com/post --out .build/read-page/49949235.txt");
            return 2;
        }

        await using var slot = await TakeBrowserSlotAsync(TimeSpan.FromMinutes(10));
        if (slot is null)
        {
            Console.Error.WriteLine($"브라우저로 열지 못함: {url} (다른 호출이 브라우저 {BrowserSlots}개를 10분 넘게 쓰고 있습니다)");
            return 1;
        }
        await using var browser = new BrowserFetcher();
        var clicks = args.Select((a, i) => a == "--click" && i + 1 < args.Length ? args[i + 1] : null).OfType<string>().ToList();
        if (await browser.ReadTextAsync(url, clicks, PageTextLimit, CancellationToken.None) is not { } page)
            return 1;

        // dotnet run은 프로젝트 폴더(src/HnPaper.Web)에서 실행되므로, 에이전트가 저장소 루트 기준으로 준 상대 경로를 루트에서 푼다.
        outPath = Path.GetFullPath(outPath, PaperOptions.RepositoryRoot() ?? Directory.GetCurrentDirectory());
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, page.Text);
        Console.WriteLine($"주소: {page.Url}{(page.Status is { } status ? $" (HTTP {status})" : "")}");
        Console.WriteLine($"제목: {page.Title}");
        Console.WriteLine($"본문: {page.Text.Length:N0}자{(page.Truncated ? $" ({PageTextLimit:N0}자에서 잘림)" : "")} → {outPath}");
        if (page.Clicked < clicks.Count)
            Console.WriteLine($"경고: {page.Clicked + 1}번째 --click '{clicks[page.Clicked]}'을(를) 누르지 못해 그 앞 화면을 저장했습니다.");
        if (page.Controls.Count > 0)
        {
            Console.WriteLine("누를 수 있는 것:");
            foreach (var control in page.Controls)
                Console.WriteLine($"- {control}");
        }
        return 0;
    }

    private static async Task<FileStream?> TakeBrowserSlotAsync(TimeSpan timeout)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-paper-read-page");
        Directory.CreateDirectory(dir);
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            for (var i = 0; i < BrowserSlots; i++)
            {
                try
                {
                    // FileShare.None은 유닉스에서 flock(LOCK_EX)이 되어 다른 프로세스와도 배타적이다.
                    return new FileStream(Path.Combine(dir, $"slot-{i}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                }
            }
            await Task.Delay(500);
        }
        return null;
    }

    private static int CommentLimit(string[] args) =>
        Option(args, "--comments") is { } value && int.TryParse(value, out var n) && n >= 0 ? n : DefaultComments;

    private static Lang? LangOption(string[] args)
    {
        if (Option(args, "--lang") is not { } code)
            return args.Contains("--lang") ? Unknown("") : Lang.Ko;
        return Lang.Find(code) ?? Unknown(code);

        static Lang? Unknown(string code)
        {
            Console.Error.WriteLine($"--lang은 {string.Join(", ", Lang.All.Select(l => l.Code))} 가운데 하나여야 합니다: {code}");
            return null;
        }
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i > 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string? LatestRawDate(PaperOptions options) =>
        Directory.Exists(options.RawDirectory)
            ? Directory.EnumerateFiles(options.RawDirectory, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Where(d => Kst.DatePattern.IsMatch(d))
                .OrderDescending(StringComparer.Ordinal)
                .FirstOrDefault()
            : null;
}
