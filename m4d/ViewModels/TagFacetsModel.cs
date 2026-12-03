namespace m4d.ViewModels;

/// <summary>
/// A named set of search index facet fields that the Tag List offers to show (Tag/Facets).
/// </summary>
public sealed record TagFacetSet(string Key, string Title, string Fields)
{
    /// <summary>How many values the index reports for each facet field</summary>
    public const int Count = 100;

    public static IReadOnlyList<TagFacetSet> All { get; } =
    [
        new("dances", "Dances", "DanceTags"),
        new("song-tags", "Song tags", "GenreTags,StyleTags,OtherTags"),
        new("dance-tags", "Dance tags",
            "dance_ALL/StyleTags,dance_ALL/TempoTags,dance_ALL/OtherTags"),
    ];

    public static TagFacetSet Find(string key) =>
        All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
}

public sealed record TagFacetsModel(TagFacetSet Set, IReadOnlyList<TagFacetsModel.Category> Categories)
{
    public sealed record Category(string Field, IReadOnlyList<(string Value, long Count)> Values);
}
