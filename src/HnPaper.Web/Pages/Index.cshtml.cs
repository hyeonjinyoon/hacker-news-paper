using HnPaper.Web.Models;
using HnPaper.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HnPaper.Web.Pages;

public sealed class IndexModel(EditionStore store) : PageModel
{
    public EditionView? Edition { get; private set; }
    public string? PrevDate { get; private set; }
    public string? NextDate { get; private set; }
    public bool IsLatest { get; private set; }
    public string CanonicalPath => IsLatest ? "/" : $"/{Edition?.Date}";
    public IReadOnlyList<Lang> Alternates { get; private set; } = [];
    private string? _latest;

    public string PathFor(string date) => date == _latest ? "/" : $"/{date}";

    public IActionResult OnGet(string? date)
    {
        var lang = HttpContext.Language();
        var latest = _latest = store.LatestDate(lang);
        IsLatest = date is null || date == latest;
        date ??= latest;
        if (date is null)
            return Page();

        Edition = store.Load(lang, date);
        if (Edition is null)
            return NotFound();

        var editions = store.List(lang);
        for (var i = 0; i < editions.Count; i++)
        {
            if (editions[i].Date != date)
                continue;
            NextDate = i > 0 ? editions[i - 1].Date : null;
            PrevDate = i + 1 < editions.Count ? editions[i + 1].Date : null;
            break;
        }

        var canonical = CanonicalPath;
        Alternates = Lang.All
            .Where(other => (other.IsDefault || store.IsTranslated(other, date))
                && (date == store.LatestDate(other) ? "/" : $"/{date}") == canonical)
            .ToList();
        return Page();
    }
}
