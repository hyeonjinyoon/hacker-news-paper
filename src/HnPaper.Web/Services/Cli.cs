using System.Diagnostics;
using System.Numerics.Tensors;
using HnPaper.Web.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace HnPaper.Web.Services;

public static class Cli
{
    private const int StoryCount = 30;
    private const int DefaultComments = 30;
    private const int PageTextLimit = 120_000;
    private const int BrowserSlots = 6;

    public static async Task<int> RunAsync(string[] args)
    {
        var options = PaperOptions.Resolve(Environment.GetEnvironmentVariable("Paper__DataDirectory"));
        return args[0] switch
        {
            "collect" => await CollectAsync(options, args),
            "collect-items" => await CollectItemsAsync(options, args),
            "collect-thumbs" => await CollectThumbsAsync(options, args),
            "collect-icons" => await CollectIconsAsync(options, args),
            "collect-fill" => await CollectFillAsync(options, args),
            "recollect" => await RecollectAsync(options, args),
            "reuse" => Reuse(options, args),
            "merge-comments" => MergeComments(options, args),
            "read-page" => await ReadPageAsync(args),
            "og" => OgImages(options, args),
            "validate-en" => ValidateEnglish(options, args),
            "semantic-check" => SemanticCheck(options, args),
            "semantic-index" => await SemanticIndexAsync(options, args),
            "semantic-search" => await SemanticSearchAsync(options, args),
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
        var thumbMaker = new ThumbnailMaker(http, options, browser);
        var thumbs = Option(args, "--out") is null
            ? await thumbMaker.MakeAllAsync(edition, CancellationToken.None)
            : (Made: 0, Skipped: 0);
        var icons = Option(args, "--out") is null ? await MakeIconsApartAsync(edition.Date) : "skipped";

        var images = edition.Stories.Count(s => s.Image is not null);
        var descriptions = edition.Stories.Count(s => s.Description is not null);
        Console.WriteLine($"Collected: {edition.Date} · stories {edition.Stories.Count} (images {images}, WebP images {thumbs.Made} (through a browser {thumbMaker.FromBrowser}), {icons}, descriptions {descriptions}, comment files {totals.Count}, sources reopened in a browser {browser.Opened}, images found in HN text links {collector.FromTextLinks}, dropped as [dupe] {collector.Dupes.Count})");
        Console.WriteLine(path);
        return 0;
    }

    private static async Task<int> CollectItemsAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: collect-items 2026-10-04");
            return 2;
        }

        var edition = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        using var http = HnCollector.CreateHttpClient();
        var totals = await new HnCollector(http).CollectItemsAsync(edition, CommentLimit(args),
            id => options.RawItemPath(date, id), CancellationToken.None);
        PaperJson.Write(options.RawPath(date), HnCollector.WithCommentTotals(edition, totals));
        Console.WriteLine($"Collected comments: {date} · stories {totals.Count}/{edition.Stories.Count}");
        return totals.Count == edition.Stories.Count ? 0 : 1;
    }

    private static async Task<int> CollectThumbsAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: collect-thumbs 2026-10-04");
            return 2;
        }

        var edition = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        var withImage = edition.Stories.Where(s => s.Image is not null).ToList();
        var missing = withImage
            .Where(s => !File.Exists(options.ThumbPath(date, s.Id)) || !File.Exists(options.ThumbPath(date, s.Id, ThumbnailMaker.SmallWidth)))
            .ToList();
        using var http = HnCollector.CreateHttpClient();
        await using var browser = new BrowserFetcher();
        var maker = new ThumbnailMaker(http, options, browser);
        var (made, skipped) = await maker.MakeAllAsync(edition with { Stories = missing }, CancellationToken.None);
        var icons = await MakeIconsApartAsync(date);
        Console.WriteLine($"Compressed images: {date} · saved {made} (through a browser {maker.FromBrowser}), already there {withImage.Count - missing.Count}, kept the source URL {skipped} (download or decoding failed), {icons}");
        return 0;
    }

    private static async Task<string> MakeIconsApartAsync(string date)
    {
        var self = Environment.ProcessPath!;
        var info = new ProcessStartInfo(self) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(self) == "dotnet")
            info.ArgumentList.Add(typeof(Cli).Assembly.Location);
        info.ArgumentList.Add("collect-icons");
        info.ArgumentList.Add(date);
        try
        {
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return "stopped after 5 minutes";
            }
            var line = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            return process.ExitCode == 0 && line is not null
                ? line
                : $"failed (exit {process.ExitCode}): {(await error).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()}";
        }
        catch (Exception e)
        {
            return $"failed: {e.Message}";
        }
    }

    private static async Task<int> CollectIconsAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is not null && (!Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date))))
        {
            Console.Error.WriteLine("Give a date that has a raw edition, or no date for every edition. Example: collect-icons 2026-10-04");
            return 2;
        }

        AppContext.SetSwitch("System.Net.Security.UseNetworkFramework", false);

        List<string> dates = date is not null
            ? [date]
            : Directory.EnumerateFiles(options.RawDirectory, "*.json")
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .Where(d => Kst.DatePattern.IsMatch(d))
                .Order(StringComparer.Ordinal)
                .ToList();
        var stories = dates.SelectMany(d => PaperJson.Read<RawEdition>(options.RawPath(d))?.Stories ?? []).Where(s => !s.Excluded);
        using var http = HnCollector.CreateHttpClient();
        var (made, missing) = await new IconMaker(http, options).MakeAllAsync(stories, CancellationToken.None);
        Console.WriteLine($"Site icons: {dates.Count} editions · saved {made}, not found {missing} (looked for again after 30 days)");
        return 0;
    }

    private static async Task<int> CollectFillAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: collect-fill 2026-10-04");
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
        var thumbs = await new ThumbnailMaker(http, options, browser).MakeAllAsync(addedOnly, CancellationToken.None);
        await MakeIconsApartAsync(date);

        var keptIds = filled.Stories.Select(s => s.Id).ToHashSet();
        var removed = edition.Stories.Where(s => !keptIds.Contains(s.Id)).ToList();
        foreach (var story in removed)
            Console.WriteLine($"Dropped: #{story.Rank} {story.Id} {story.Title} ({(story.Excluded ? $"{story.Type}, {story.By}, {story.Points?.ToString() ?? "-"} points" : collector.Dupes.Contains(story.Id) ? "marked [dupe] on HN" : "same source, or same site and title, as a higher-ranked story")})");
        Console.WriteLine($"Filled: {date} · dropped {removed.Count}, added {added.Count} (WebP images {thumbs.Made}, comment files {totals.Count})");
        foreach (var story in added)
            Console.WriteLine($"#{story.Rank} {story.Id} {story.Title}");
        return 0;
    }

    private static async Task<int> RecollectAsync(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: recollect 2026-10-04");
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
        Console.WriteLine($"Recollected{(dryRun ? " (dry run)" : "")}: {date} ({recollected.Day} UTC list) · kept {kept.Count} (same rank {kept.Count(s => oldById[s.Id].Rank == s.Rank)}), removed {removed.Count}, new {added.Count}");
        foreach (var story in removed)
            Console.WriteLine($"Removed: #{story.Rank} {story.Id} {story.Title}");
        foreach (var story in added)
            Console.WriteLine($"New: #{story.Rank} {story.Id} {story.Title}");
        foreach (var story in kept.Where(s => oldById[s.Id].Rank != s.Rank))
            Console.WriteLine($"Rank: #{oldById[story.Id].Rank} → #{story.Rank} {story.Id} {story.Title}");
        foreach (var story in kept.Where(s => oldById[s.Id].Title != s.Title))
            Console.WriteLine($"Title changed: #{story.Rank} {story.Id} {oldById[story.Id].Title} → {story.Title}");
        if (dryRun)
            return 0;

        PaperJson.Write(options.RawPath(date), recollected);
        // 남은 기사의 댓글 수집본은 그대로 둔다. 이미 번역한 댓글과 맞춰 있고, 다시 받으면 순서가 바뀐 댓글을 모두 다시 번역해야 한다.
        var addedOnly = recollected with { Stories = added };
        var totals = await collector.CollectItemsAsync(addedOnly, CommentLimit(args),
            id => options.RawItemPath(date, id), CancellationToken.None);
        PaperJson.Write(options.RawPath(date), HnCollector.WithCommentTotals(recollected, totals));
        var thumbs = await new ThumbnailMaker(http, options, browser).MakeAllAsync(addedOnly, CancellationToken.None);
        await MakeIconsApartAsync(date);
        Console.WriteLine($"Saved: {options.RawPath(date)} (WebP images for new stories {thumbs.Made}, comment files {totals.Count}/{added.Count}, sources reopened in a browser {browser.Opened})");
        return totals.Count == added.Count ? 0 : 1;
    }

    private static int Reuse(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: reuse 2026-10-04");
            return 2;
        }
        if (LangOption(args) is not { } lang)
            return 2;

        var result = TranslationReuse.Apply(options, lang, date);
        Console.WriteLine($"Reused translations: {date} ({lang.EnglishName})");
        Console.WriteLine($"Titles: in this edition {result.Titles.Kept}, carried from past editions {result.Titles.Carried}, to translate {result.Titles.Missing}");
        Console.WriteLine($"Bodies: in this edition {result.Bodies.Kept}, carried from past editions {result.Bodies.Carried}, to write {result.Bodies.Missing}");
        Console.WriteLine(lang.TranslatesComments
            ? $"Comments: in this edition {result.Comments.Kept}, carried from past editions {result.Comments.Carried}, to translate {result.Comments.Missing}"
            : $"Comments: not translated into {lang.EnglishName} (paused), so none carried");
        if (result.NeedTitle.Count > 0)
        {
            Console.WriteLine("Stories whose titles need translating:");
            foreach (var story in result.NeedTitle)
                Console.WriteLine($"#{story.Rank} {story.Id} {story.Title}");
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
            Console.Error.WriteLine($"Give a date and a story id, and first write the new comment translations to data/{lang.Code}/{{date}}/{{id}}.comments.new.json. Example: merge-comments 2026-10-04 49949235{(lang.IsDefault ? "" : $" --lang {lang.Code}")}");
            return 2;
        }

        try
        {
            var counts = TranslationReuse.MergeComments(options, lang, date, id);
            Console.WriteLine($"Merged comments: {id} · new {counts.Carried} + existing {counts.Kept}, missing {counts.Missing}");
            return counts.Missing == 0 ? 0 : 1;
        }
        catch (System.Text.Json.JsonException e)
        {
            Console.Error.WriteLine($"Couldn't read the new comment translation file: {e.Message}");
            return 1;
        }
    }

    private static int OgImages(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: og 2026-10-04");
            return 2;
        }
        if (PaperOptions.RepositoryRoot() is not { } root)
        {
            Console.Error.WriteLine("Couldn't find the repository root, which holds the gradient panels (src/HnPaper.Web/wwwroot).");
            return 2;
        }

        var gradients = new GradientLibrary(Path.Combine(root, "src", "HnPaper.Web", "wwwroot"));
        var store = new EditionStore(options, gradients, NullLogger<EditionStore>.Instance);
        var og = new OgImageMaker(options, gradients);
        foreach (var lang in Lang.All)
        {
            if (!store.IsTranslated(lang, date) || store.Load(lang, date) is not { } edition)
            {
                Console.WriteLine($"Share images: {date} ({lang.EnglishName}) · skipped, no title translation");
                continue;
            }

            var made = 0;
            foreach (var story in edition.All)
            {
                var key = og.Key(story);
                if (File.Exists(options.OgPath(lang, date, story.Raw.Id, key)))
                    continue;
                og.GetOrCreate(story, key);
                made++;
            }
            Console.WriteLine($"Share images: {date} ({lang.EnglishName}) · made {made}, already up to date {edition.All.Count - made}");
        }
        return 0;
    }

    private static int Validate(PaperOptions options, string[] args)
    {
        if (LangOption(args) is not { } lang)
            return 2;
        var date = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : LatestRawDate(options);
        if (date is null || !Kst.DatePattern.IsMatch(date))
        {
            Console.Error.WriteLine("Couldn't find a date to validate. Example: validate 2026-10-04");
            return 2;
        }
        var onlyIds = args.Skip(2).Select(a => long.TryParse(a, out var id) ? id : (long?)null).OfType<long>().ToHashSet();
        var part = Option(args, "--part");
        if (part is not (null or "body" or "comments"))
        {
            Console.Error.WriteLine("--part takes body or comments.");
            return 2;
        }

        var rawPath = options.RawPath(date);
        var titlesPath = options.TitlesPath(lang, date);
        if (!File.Exists(rawPath))
        {
            Console.Error.WriteLine($"Raw edition not found: {rawPath}");
            return 2;
        }
        if (!File.Exists(titlesPath))
        {
            Console.Error.WriteLine($"Title translation not found: {titlesPath}");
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
            Console.Error.WriteLine($"Couldn't read JSON: {e.Message}");
            return 1;
        }

        // 서브에이전트가 자기 몫(--part)만 검사할 때는 1면 번역본 검사를 건너뛴다.
        var (errors, warnings) = part is null ? EditionValidator.Validate(lang, raw, titles) : ([], []);

        var items = raw.Stories.Where(s => !s.Excluded && (onlyIds.Count == 0 || onlyIds.Contains(s.Id))).ToList();
        var bodyLengths = new List<string>();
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
                if (part == "body" && onlyIds.Count > 0 && body?.Body is { } text)
                {
                    var prose = string.Join('\n', text.Split('\n').Where(line => !line.StartsWith("[^", StringComparison.Ordinal)));
                    bodyLengths.Add($"Body {story.Id}: {prose.EnumerateRunes().Count()} chars (footnote lines not counted)");
                }
            }
            catch (System.Text.Json.JsonException e)
            {
                errors.Add($"#{story.Rank} (id {story.Id}) story page: couldn't read JSON: {e.Message}");
            }
        }

        foreach (var warning in warnings)
            Console.WriteLine($"warning: {warning}");
        foreach (var error in errors)
            Console.WriteLine($"error: {error}");
        foreach (var length in bodyLengths)
            Console.WriteLine(length);
        Console.WriteLine(errors.Count == 0
            ? $"Validation passed: {date} ({lang.EnglishName}) · stories {titles.Stories?.Count ?? 0}, story pages {items.Count}, warnings {warnings.Count}"
            : $"Validation failed: {date} ({lang.EnglishName}) · errors {errors.Count}, warnings {warnings.Count}");
        return errors.Count == 0 ? 0 : 1;
    }

    private static int ValidateEnglish(PaperOptions options, string[] args)
    {
        var date = args.Length > 1 ? args[1] : null;
        if (date is null || !Kst.DatePattern.IsMatch(date) || !File.Exists(options.RawPath(date)))
        {
            Console.Error.WriteLine("Give a date that has a raw edition. Example: validate-en 2026-10-04 [id ...]");
            return 2;
        }
        var onlyIds = args.Skip(2).Select(a => long.TryParse(a, out var id) ? id : (long?)null).OfType<long>().ToHashSet();
        var raw = PaperJson.Read<RawEdition>(options.RawPath(date))!;
        var index = EnglishBodies.Index(options);

        var errors = new List<string>();
        var (fresh, noSource) = (0, 0);
        foreach (var story in raw.Stories.Where(s => !s.Excluded && (onlyIds.Count == 0 || onlyIds.Contains(s.Id))))
        {
            var label = $"#{story.Rank} (id {story.Id}) English body";
            if (EnglishBodies.SourceLang(options, date, story.Id) is not { } lang)
            {
                noSource++;
                continue;
            }
            if (File.Exists(options.EnglishBodyPath(date, story.Id)))
                errors.AddRange(EnglishBodies.Check(options, date, story.Id).Select(e => $"{label}: {e}"));
            if (EnglishBodies.Fresh(options, index, date, story.Id) is null)
                errors.Add($"{label}: {(index.ContainsKey(story.Id) ? "older than" : "missing for")} data/{lang.Code}/{date}/{story.Id}.json, translate it to data/en/{date}/{story.Id}.json");
            else
                fresh++;
        }

        foreach (var error in errors)
            Console.WriteLine($"error: {error}");
        Console.WriteLine(errors.Count == 0
            ? $"Validation passed: {date} (English) · up to date {fresh}, no Chinese or Korean body yet {noSource}"
            : $"Validation failed: {date} (English) · errors {errors.Count}, up to date {fresh}");
        return errors.Count == 0 ? 0 : 1;
    }

    private static async Task<int> ReadPageAsync(string[] args)
    {
        var url = args.Length > 1 && Uri.TryCreate(args[1], UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u : null;
        var outPath = Option(args, "--out");
        if (url is null || outPath is null)
        {
            Console.Error.WriteLine("Give an http(s) URL and a file to save the text to. Example: read-page https://example.com/post --out .build/read-page/49949235.txt");
            return 2;
        }

        await using var slot = await TakeBrowserSlotAsync(TimeSpan.FromMinutes(10));
        if (slot is null)
        {
            Console.Error.WriteLine($"Couldn't open in a browser: {url} (other calls have been using all {BrowserSlots} browsers for over 10 minutes)");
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
        Console.WriteLine($"URL: {page.Url}{(page.Status is { } status ? $" (HTTP {status})" : "")}");
        Console.WriteLine($"Title: {page.Title}");
        Console.WriteLine($"Text: {page.Text.Length:N0} characters{(page.Truncated ? $" (truncated at {PageTextLimit:N0} characters)" : "")} → {outPath}");
        if (page.Clicked < clicks.Count)
            Console.WriteLine($"warning: couldn't press --click #{page.Clicked + 1} '{clicks[page.Clicked]}', so the screen before it was saved.");
        if (page.Controls.Count > 0)
        {
            Console.WriteLine("Controls:");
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

    private sealed record CheckSample(string Text, int[] Ids, float[] Embedding);

    private static string EmbeddingModel(string[] args) =>
        Option(args, "--model")
        ?? (Environment.GetEnvironmentVariable("Paper__EmbeddingModel") is { Length: > 0 } env ? env : SemanticIndex.DefaultModel);

    private static int SemanticCheck(PaperOptions options, string[] args)
    {
        var dir = options.ModelDirectory(EmbeddingModel(args));
        using var embedder = TextEmbedder.Load(dir);
        if (embedder is null)
        {
            Console.Error.WriteLine($"Model not found: {dir}");
            Console.Error.WriteLine("Make it with scripts/export-embedding-model.py.");
            return 2;
        }
        var checkPath = Path.Combine(dir, "check.json");
        var samples = File.Exists(checkPath) ? PaperJson.Read<List<CheckSample>>(checkPath) ?? [] : [];
        if (samples.Count == 0)
        {
            Console.Error.WriteLine($"Sample file not found: {checkPath}");
            return 2;
        }

        var errors = 0;
        var minCosine = 1f;
        foreach (var sample in samples)
        {
            var ids = embedder.Tokenize(sample.Text);
            if (!ids.SequenceEqual(sample.Ids))
            {
                errors++;
                var at = ids.Zip(sample.Ids).TakeWhile(p => p.First == p.Second).Count();
                Console.WriteLine($"Error: tokens differ from token {at}: {Shorten(sample.Text)}");
                Console.WriteLine($"  Python: {string.Join(' ', sample.Ids.Skip(Math.Max(0, at - 2)).Take(8))}");
                Console.WriteLine($"  .NET:   {string.Join(' ', ids.Skip(Math.Max(0, at - 2)).Take(8))}");
                continue;
            }
            var vector = embedder.EmbedTokens([ids])[0];
            var cosine = TensorPrimitives.CosineSimilarity(vector, sample.Embedding);
            minCosine = Math.Min(minCosine, cosine);
            if (cosine < 0.999f)
            {
                errors++;
                Console.WriteLine($"Error: vectors differ (cosine {cosine:0.0000}): {Shorten(sample.Text)}");
            }
        }

        embedder.EmbedQuery("워밍업");
        var watch = Stopwatch.StartNew();
        const int queryRuns = 20;
        for (var i = 0; i < queryRuns; i++)
            embedder.EmbedQuery("쿠버네티스 비용 줄이기 " + i);
        var queryMs = watch.Elapsed.TotalMilliseconds / queryRuns;
        var chunk = string.Join('\n', samples.Select(s => s.Text).Where(t => t.Length is > 30 and < 1000).Take(6));
        var chunkTokens = embedder.Tokenize(chunk).Length;
        watch.Restart();
        embedder.EmbedDocuments(Enumerable.Repeat(chunk, 8).ToList());
        var chunkMs = watch.Elapsed.TotalMilliseconds / 8;

        var thresholds = string.Join(", ", new[] { ("en", "space"), ("ko", "우주"), ("zh", "太空") }
            .Select(q => $"{q.Item1} {embedder.Config.MinScoreFor(q.Item2):0.00}/{embedder.Config.MinScoreFor(q.Item2, relevance: true):0.00}"));
        Console.WriteLine($"Model: {dir} ({embedder.Config.Source}, {embedder.Dimensions} dimensions, threshold similar/relevance {thresholds})");
        Console.WriteLine($"Speed: query {queryMs:0}ms, story chunk ({chunkTokens} tokens) {chunkMs:0}ms");
        Console.WriteLine(errors == 0
            ? $"Check passed: the tokens of all {samples.Count} samples match, and the lowest vector cosine similarity is {minCosine:0.0000}."
            : $"Check failed: {errors} errors");
        return errors == 0 ? 0 : 1;
    }

    private static (EditionStore Store, SemanticIndex Index, ILoggerFactory Logs) OpenSemantic(PaperOptions options, string[] args, int threads = 0)
    {
        var logs = LoggerFactory.Create(b => b.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        }));
        var gradients = new GradientLibrary(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        var store = new EditionStore(options, gradients, logs.CreateLogger<EditionStore>());
        var index = new SemanticIndex(options, store, logs.CreateLogger<SemanticIndex>(), EmbeddingModel(args), threads);
        return (store, index, logs);
    }

    private static async Task<int> SemanticIndexAsync(PaperOptions options, string[] args)
    {
        var (_, index, logs) = OpenSemantic(options, args, Environment.ProcessorCount);
        using (logs)
        using (index)
        {
            if (index.Embedder is null)
                return 2;
            var made = await index.SyncAsync(CancellationToken.None);
            Console.WriteLine($"Semantic search vectors ready: made {made} new chunks");
            return 0;
        }
    }

    private static async Task<int> SemanticSearchAsync(PaperOptions options, string[] args)
    {
        var queries = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                i++;
            else if (SearchIndex.Clean(args[i]) is { Length: > 0 } query)
                queries.Add(query);
        }
        if (queries.Count == 0)
        {
            Console.Error.WriteLine("Give one or more queries. Example: semantic-search \"AI 코딩 도구\" \"메모리 안전\" --top 15 [--lang zh]");
            return 2;
        }
        if (LangOption(args) is not { } lang)
            return 2;
        var top = int.TryParse(Option(args, "--top"), out var n) && n > 0 ? n : 20;

        var (store, index, logs) = OpenSemantic(options, args);
        using (logs)
        using (index)
        {
            if (index.Embedder is not { } embedder)
                return 2;
            await index.SyncAsync(CancellationToken.None);

            var search = new SearchIndex(store, index);
            var stories = search.Stories(lang);
            Console.WriteLine($"Model: {index.Model} · {lang.EnglishName} · {stories.Count} stories");
            foreach (var query in queries)
            {
                var minScore = embedder.Config.MinScoreFor(query);
                var rankScore = embedder.Config.MinScoreFor(query, relevance: true);
                var results = search.Search(lang, query, SearchSort.Accuracy, page: 1, pageSize: 100_000);
                var keyword = results.Hits.Where(h => !h.Related).Select(h => h.Story.Raw.Id).ToHashSet();
                var watch = Stopwatch.StartNew();
                var scores = index.Score(query, stories);
                var elapsed = watch.ElapsedMilliseconds;
                var mean = scores.Average(m => m.Score);
                var sd = MathF.Sqrt(scores.Average(m => (m.Score - mean) * (m.Score - mean)));
                Console.WriteLine();
                Console.WriteLine($"'{query}' keyword hits {results.Total} · similar {results.Related} · threshold similar {minScore:0.00} relevance {rankScore:0.00} · scored in {elapsed}ms · mean {mean:0.000} sd {sd:0.000}");
                foreach (var match in scores.OrderByDescending(m => m.Score).Take(top))
                {
                    var kind = keyword.Contains(match.Story.Raw.Id) ? "keyword" : match.Score >= minScore ? "similar" : match.Score >= rankScore ? "ranked " : "   ·   ";
                    Console.WriteLine($"  {match.Score:0.000} z{(match.Score - mean) / sd:0.0} {kind}  {match.Story.Date} {Shorten(match.Story.Title, 70)}");
                }
            }
            return 0;
        }
    }

    private static string Shorten(string text, int max = 40)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= max ? line : line[..max] + "…";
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
            Console.Error.WriteLine($"--lang must be one of {string.Join(", ", Lang.All.Select(l => l.Code))}: {code}");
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
