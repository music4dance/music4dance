using System.Text.RegularExpressions;

using DanceLibrary;

namespace m4dModels;

/// <summary>
/// A v3 filter's sort: a <see cref="SongSort"/> that can also name the dance whose rating or tempo
/// it goes by, which v2 does with its <c>*</c> marker. Written <c>Title_desc</c>,
/// <c>Dances@SLS</c>, <c>Tempo@SLS_desc</c>.
/// </summary>
public sealed partial record QuerySort(string Id, string DanceId = null, bool Descending = false)
{
    private static readonly string[] s_ids =
    [
        Song.TitleField, Song.ArtistField, SongSort.Dances, SongSort.Tempo, SongSort.Length,
        SongSort.Modified, SongSort.Created, SongSort.Edited, SongSort.Energy, SongSort.Mood,
        SongSort.Beat, SongSort.Comments, SongSort.Closest
    ];

    /// <summary>Whether a dance can be named: a rating or a tempo is one of a dance's, too</summary>
    public static bool TakesDance(string id) => id is SongSort.Dances or SongSort.Tempo;

    /// <summary>Null when it isn't one, or names a sort or a dance the site doesn't know</summary>
    public static QuerySort Parse(string text)
    {
        var match = SortRegex().Match(text);
        var id = s_ids.FirstOrDefault(i =>
            string.Equals(i, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
        if (!match.Success || id == null)
        {
            return null;
        }

        // The best match first is the only way round that one goes
        var descending = match.Groups[3].Success && id != SongSort.Closest;
        if (!match.Groups[2].Success)
        {
            return new QuerySort(id, null, descending);
        }

        var dance = Dances.Instance.DanceFromId(match.Groups[2].Value);
        return dance is null or DanceGroup || !TakesDance(id)
            ? null
            : new QuerySort(id, dance.Id, descending);
    }

    public string Description
    {
        get
        {
            var sort = new SongSort(Id + (Descending ? "_desc" : ""));
            return Id == SongSort.Closest
                ? "Sorted by Closest Match."
                : $"Sorted by {sort.FriendlyName}{(DanceId == null ? "" : $" for {Dances.Instance.DanceFromId(DanceId).Name}")} " +
                    $"from {sort.DirectionDescription}.";
        }
    }

    public override string ToString() =>
        $"{Id}{(DanceId == null ? "" : $"@{DanceId}")}{(Descending ? "_desc" : "")}";

    [GeneratedRegex(@"^([a-z]+)(?:@([a-z0-9]+))?(_desc)?\z", RegexOptions.IgnoreCase)]
    private static partial Regex SortRegex();
}
