using HnPaper.Web.Models;
using HnPaper.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HnPaper.Web.Pages;

public sealed class StoryModel(EditionStore store) : PageModel
{
    public EditionView Edition { get; private set; } = default!;
    public StoryView Story { get; private set; } = default!;
    public ItemView Item { get; private set; } = default!;
    public StoryView? Prev { get; private set; }
    public StoryView? Next { get; private set; }
    public IReadOnlyList<Lang> Alternates { get; private set; } = [];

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
        return Page();
    }
}
