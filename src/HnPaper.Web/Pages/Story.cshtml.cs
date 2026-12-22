using HnPaper.Web.Models;
using HnPaper.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HnPaper.Web.Pages;

public sealed class StoryModel(EditionStore store, SearchIndex search, PaperOptions options, SiteAnalytics analytics) : PageModel
{
    private const string WelcomeLaunchDay = "2026-12-17";
    private const int RelatedCount = 3;

    public EditionView Edition { get; private set; } = default!;
    public StoryView Story { get; private set; } = default!;
    public ItemView Item { get; private set; } = default!;
    public StoryView? Prev { get; private set; }
    public StoryView? Next { get; private set; }
    public IReadOnlyList<Lang> Alternates { get; private set; } = [];
    public IReadOnlyList<StoryView> Related { get; private set; } = [];
    public string? SourceIcon { get; private set; }
    public bool ShowWelcome { get; private set; }

    public IActionResult OnGet(string date, long id)
    {
        var edition = store.Load(HttpContext.Language(), date);
        if (edition is null)
            return NotFound();

        var index = -1;
        for (var i = 0; i < edition.All.Count; i++)
        {
            if (edition.All[i].Raw.Id == id)
            {
                index = i;
                break;
            }
        }
        if (index < 0)
            return NotFound();

        Edition = edition;
        Story = edition.All[index];
        Prev = index > 0 ? edition.All[index - 1] : null;
        Next = index + 1 < edition.All.Count ? edition.All[index + 1] : null;
        Item = store.LoadItem(edition, Story);
        Alternates = Lang.All.Where(other => other.IsDefault || store.IsTranslated(other, date)).ToList();
        Related = search.Related(edition.Lang, Story, RelatedCount);
        SourceIcon = IconOf(Story);
        ShowWelcome = Request.Query.ContainsKey("welcome") || !analytics.VisitedBefore(HttpContext, WelcomeLaunchDay);
        return Page();
    }

    public string? IconOf(StoryView story) =>
        PaperOptions.IconHost(story.SourceUrl) is { } host && System.IO.File.Exists(options.IconPath(host))
            ? PaperOptions.IconUrl(host)
            : null;
}
