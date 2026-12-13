namespace m4d.ViewModels;

/// <summary>Server model for the site-wide search page (/search)</summary>
/// <param name="Search">The search text as the visitor typed it</param>
/// <param name="Artist">
/// The artist-index name the search matches exactly, so the page can link to that artist; null
/// when there's no such artist, the artist index is off or not built yet, or the visitor is a
/// crawler.
/// </param>
public record SiteSearchModel(string Search, string Artist);
