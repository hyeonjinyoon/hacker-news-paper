using HnPaper.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HnPaper.Web.Pages;

public sealed class SearchModel(SearchIndex index, SiteAnalytics analytics) : PageModel
{
    public const int PageSize = 20;

    public string Query { get; private set; } = "";
    public SearchSort Sort { get; private set; }
    public bool CanRelevance { get; private set; }
    public SearchResults Results { get; private set; } = SearchResults.Empty;

    private SearchSort DefaultSort => CanRelevance ? SearchSort.Relevance : SearchSort.Accuracy;

    public IActionResult OnGet(string? q, string? sort, int p = 1)
    {
        if (analytics.IsOwnerKey(q))
        {
            Response.Headers.CacheControl = "no-store";
            return Redirect("/me?key=" + Uri.EscapeDataString(q!.Trim()));
        }

        Query = SearchIndex.Clean(q);
        CanRelevance = index.SemanticReady;
        Sort = sort switch
        {
            "accuracy" => SearchSort.Accuracy,
            "recent" => SearchSort.Recent,
            _ => DefaultSort,
        };
        if (Query.Length > 0)
        {
            Results = index.Search(HttpContext.Language(), Query, Sort, p, PageSize);
            if (p <= 1 && Sort == DefaultSort)
                HttpContext.Items[SiteAnalytics.SearchItem] = (Query, Results.Total);
        }
        return Page();
    }

    public static string? SortValue(SearchSort sort) => sort switch
    {
        SearchSort.Accuracy => "accuracy",
        SearchSort.Recent => "recent",
        _ => null,
    };

    /// <summary>같은 검색어로 다른 쪽이나 다른 정렬을 보는 주소.</summary>
    public string Link(int page, SearchSort? sort = null)
    {
        var url = HttpContext.Language().Path("/search") + "?q=" + Uri.EscapeDataString(Query);
        if (SortValue(sort ?? Sort) is { } value)
            url += "&sort=" + value;
        if (page > 1)
            url += "&p=" + page;
        return url;
    }
}
