namespace HnPaper.Web.Models;

public sealed record TranslatedEdition(string Date, IReadOnlyList<string>? Lead, IReadOnlyList<TranslatedStory>? Stories);

public sealed record TranslatedStory(long Id, string Title, string? Summary = null);
