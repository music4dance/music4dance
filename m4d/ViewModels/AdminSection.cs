namespace m4d.ViewModels;

/// <summary>
/// The sections of the admin area, for the Razor breadcrumbs (Home > Admin > Section > Page).
/// The pages in each section, and these keys and titles, live in
/// ClientApp/src/config/adminNav.ts; AdminNavigationTests fails if the two drift apart.
/// </summary>
public sealed record AdminSection(string Key, string Title)
{
    public static readonly AdminSection Users = new("users", "Users & Activity");
    public static readonly AdminSection Songs = new("songs", "Songs & Tags");
    public static readonly AdminSection Playlists = new("playlists", "Playlists & Music Services");
    public static readonly AdminSection PartnerApi = new("partner-api", "Partner API");
    public static readonly AdminSection Site = new("site", "Site & Data");
    public static readonly AdminSection Diagnostics = new("diagnostics", "Diagnostics");

    public static IReadOnlyList<AdminSection> All { get; } =
        [Users, Songs, Playlists, PartnerApi, Site, Diagnostics];

    public string Link => $"/Admin#{Key}";
}
