using System.Globalization;
using HnPaper.Web.Models;
using HnPaper.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HnPaper.Web.Pages;

public sealed class EditionsModel(EditionStore store) : PageModel
{
    public IReadOnlyList<(EditionInfo Info, string? Headline)> Items { get; private set; } = [];
    public IReadOnlyList<string> Months { get; private set; } = [];
    public string? Month { get; private set; }
    public string CanonicalPath => PathFor(Months, Month);
    public IReadOnlyList<Lang> Alternates { get; private set; } = [];

    public string PathFor(string month) => PathFor(Months, month);

    private static string PathFor(IReadOnlyList<string> months, string? month) =>
        month is null || month == months.FirstOrDefault() ? "/editions" : $"/editions/{month}";

    public static DateOnly FirstDay(string month) =>
        DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public IActionResult OnGet(string? month)
    {
        var lang = HttpContext.Language();
        var editions = store.List(lang);
        Months = EditionStore.Months(editions);
        if (month is not null && !Months.Contains(month))
        {
            return lang.IsDefault || !EditionStore.Months(store.List(Lang.Ko)).Contains(month)
                ? NotFound()
                : Redirect(lang.Path("/editions"));
        }
        Month = month ?? Months.FirstOrDefault();
        if (Month is null)
            return Page();

        Items = editions
            .Where(e => e.Date.StartsWith(Month, StringComparison.Ordinal))
            .Select(e => (e, store.Load(lang, e.Date)?.Hero?.Title))
            .ToList();
        var canonical = CanonicalPath;
        Alternates = Lang.All
            .Where(other => EditionStore.Months(store.List(other)) is var months
                && months.Contains(Month) && PathFor(months, Month) == canonical)
            .ToList();
        return Page();
    }
}
