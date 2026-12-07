using HnPaper.Web.Models;
using HnPaper.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HnPaper.Web.Pages;

public sealed class EditionsModel(EditionStore store) : PageModel
{
    public IReadOnlyList<(EditionInfo Info, string? Headline)> Items { get; private set; } = [];

    public IReadOnlyList<Lang> Alternates { get; private set; } = [];

    public void OnGet()
    {
        var lang = HttpContext.Language();
        Items = store.List(lang).Select(e => (e, store.Load(lang, e.Date)?.Hero?.Title)).ToList();
        Alternates = Lang.All.Where(store.HasTranslations).ToList();
    }
}
