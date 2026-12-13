using m4dModels;

namespace m4d.ViewModels;

/// <summary>
/// A named starting point for the Upload Catalog form (/Admin/UploadCatalog?preset=...): the
/// separator, headers, user and tags a recurring kind of import needs.
/// </summary>
public sealed record UploadCatalogPreset(
    string Key, string Title, string Description,
    string Separator = null, string Headers = null, string User = null, string Tags = null,
    bool SeasonAndEpisode = false)
{
    public static IReadOnlyList<UploadCatalogPreset> All { get; } =
    [
        new("tsv", "Tab-separated with a header row",
            "A file or table whose first line names the columns (what the prepare-*-upload scripts write)",
            Separator: @"\t", Headers: ""),
        new("title-artist", "Title - Artist lines",
            "One song per line, the title and the artist separated by \" - \"",
            Headers: "TITLE,ARTIST"),
        new("album", "Album",
            "One title per line; fill in the album and artist they all share",
            Separator: @"\t", Headers: "Title"),
        new("dwts", "Dancing with the Stars",
            "One dance per line from an episode's list; fill in the season and episode",
            Separator: @"\t", Headers: "DANCERS,DANCE,TITLE+ARTIST", User: "dwts",
            Tags: new TagList([
                TagGroup.BuildKey("United States", "Other"),
                TagGroup.BuildKey("DWTS", "Other"),
            ]).ToString(),
            SeasonAndEpisode: true),
        new("dwts-season", "Dancing with the Stars season",
            "A whole season from scripts/prepare-dwts-upload.py: its header row names the columns and each row carries its own season and episode tags",
            Separator: @"\t", Headers: "", User: "dwts",
            Tags: new TagList([
                TagGroup.BuildKey("United States", "Other"),
                TagGroup.BuildKey("DWTS", "Other"),
            ]).ToString()),
    ];

    public static UploadCatalogPreset Find(string key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The upload's tags with "Season N" and "Episode N" (both Other) added, for the DWTS preset
    /// </summary>
    public static string AddSeasonAndEpisode(string tags, int? season, int? episode)
    {
        if (season is not > 0 && episode is not > 0)
        {
            return tags;
        }

        var list = new TagList(tags ?? string.Empty);
        if (season is > 0)
        {
            list = list.Add(TagGroup.BuildKey($"Season {season}", "Other"));
        }

        if (episode is > 0)
        {
            list = list.Add(TagGroup.BuildKey($"Episode {episode}", "Other"));
        }

        return list.IsEmpty ? null : list.ToString();
    }
}
