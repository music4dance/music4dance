using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace m4dModels;

public enum PlayListType
{
    Undefined,
    Music4Dance,
    SongsFromSpotify,
    SpotifyFromSearch
}

public enum BulkCreateFlavor
{
    TopN,
    Holiday,
    Halloween
}

public class PlayList
{
    public string User { get; set; }
    public PlayListType Type { get; set; }
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public string Data1 { get; set; }
    public string Data2 { get; set; }
    public DateTime Created { get; set; }
    public DateTime? Updated { get; set; }
    public bool Deleted { get; set; }

    /// <summary>
    /// When the update batch first found a SongsFromSpotify playlist missing on Spotify (404);
    /// null once it loads again. See <see cref="MissingPlaylistPolicy"/>.
    /// </summary>
    public DateTime? NotFoundSince { get; set; }

    public string Data1Name => GetData1Name(Type);

    public static string GetData1Name(PlayListType type)
    {
        return type switch
        {
            PlayListType.SongsFromSpotify => "Tags",
            PlayListType.SpotifyFromSearch => "Search",
            _ => "Data1",
        };
    }

    public string Data2Name => GetData2Name(Type);

    public static string GetData2Name(PlayListType type)
    {
        return type switch
        {
            PlayListType.SongsFromSpotify => "SongIds",
            _ => "Data2",
        };
    }

    /* SongsFromSpotify: The following members are valid when Type == SongsFromSpotify */

    [NotMapped]
    public string Tags
    {
        get => Data1;
        set => Data1 = value;
    }

    [NotMapped]
    public string SongIds
    {
        get => Data2;
        set => Data2 = value;
    }

    /// <summary>
    /// Tags is "{dance tags}|||{song tags}": the dance tags become dance ratings, the song tags are
    /// added to every song the playlist imports.
    /// </summary>
    public (string DanceTags, string SongTags) SplitTags()
    {
        var tags = (Tags ?? string.Empty).Split(["|||"], 2, StringSplitOptions.None);
        return (tags[0], tags.Length > 1 ? tags[1] : string.Empty);
    }

    // Spotify's generated mixes (genre, mood and seasonal mixes, radios, Daily Mixes) have ids
    // starting 37i9dQZF1E; its editorial playlists start 37i9dQZF1D. A mix's contents are
    // chosen by an algorithm and drift (a Halloween mix keeps adding songs after Halloween), so
    // they aren't followed: the three there were are soft deleted, and SeasonalTagCleanup removes
    // the tags they added (architecture/plans/genre-tag-quality.md).
    private const string SpotifyMixPrefix = "37i9dQZF1E";

    public static bool IsSpotifyGeneratedMixId(string id) =>
        id != null && id.StartsWith(SpotifyMixPrefix, StringComparison.Ordinal);

    public bool IsSpotifyGeneratedMix => IsSpotifyGeneratedMixId(Id);

    public IEnumerable<string> SongIdList => string.IsNullOrEmpty(SongIds)
        ? null
        : SongIds.Split(['|'], StringSplitOptions.RemoveEmptyEntries);

    public bool AddSongs(IEnumerable<string> songIds)
    {
        var existing = string.IsNullOrEmpty(SongIds)
            ? new List<string>()
            : [.. SongIdList];

        var initial = existing.Count;
        foreach (var id in songIds.Where(id => !existing.Contains(id)))
        {
            existing.Add(id);
        }

        if (initial == existing.Count)
        {
            return false;
        }

        SongIds = string.Join("|", existing);
        Updated = DateTime.Now;
        return true;
    }

    /* SpotifyFromSearch: The following members are valid when Type == SpotifyFromSearch */
    [NotMapped]
    public string Search
    {
        get => Data1;
        set => Data1 = value;
    }

    [NotMapped]
    public int Count
    {
        get => int.TryParse(Data2, out var c) ? c : -1;
        set => Data2 = value.ToString();
    }

    // BulkCreate names seasonal playlists "{Flavor} {Dance}" (e.g. "Holiday Salsa"); the top-N
    // playlists are named for the dance alone
    [NotMapped]
    public bool IsSeasonal => Type == PlayListType.SpotifyFromSearch && Name != null &&
        Enum.GetValues<BulkCreateFlavor>()
            .Where(f => f != BulkCreateFlavor.TopN)
            .Any(f => Name.StartsWith($"{f} ", StringComparison.OrdinalIgnoreCase));
}


public class GenericPlaylist
{
    public string Name { get; set; }
    public string Description { get; set; }
    public string OwnerId { get; set; }
    public string OwnerName { get; set; }
    public bool IsAlbum { get; set; }

    /// <summary>The playlist/album's true track count, from the API's own paging metadata -
    /// independent of how many tracks were actually fetched (see LookupPlaylist's maxTracks).</summary>
    public int TotalCount { get; set; }
    public IList<ServiceTrack> Tracks { get; set; }
}

public class PlaylistMetadata
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public string Link { get; set; }
    public string Reference { get; set; }
    public int? Count { get; set; }
}

// TODO: refactor to SpotifyCreateInfo & ExportPlaylistInfo
public class PlaylistCreateInfo
{
    [Required(ErrorMessage = "Title is Required")]
    public string Title { get; set; }

    public string DescriptionPrefix { get; set; }

    [StringLength(225, ErrorMessage = "Description must be less than 225 characters.")]
    public string Description { get; set; }

    public string Filter { get; set; }

    public virtual int Count { get; set; }

    // User info
    public bool IsAuthenticated { get; set; }
    public bool IsPremium { get; set; }
    public SubscriptionLevel SubscriptionLevel { get; set; }
}

public class SpotifyCreateInfo : PlaylistCreateInfo, IValidatableObject
{
    //[Range(5, 100, ErrorMessage = "A playlist may have between 5 and 100 songs")]
    [Display(Name = "Number of Songs")]
    public override int Count { get; set; }

    public bool CanSpotify { get; set; }

    public bool PageWarning { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Count < 5)
        {
            yield return new ValidationResult("Playlists must have at least 5 songs", [nameof(Count)]);
        }
        else if (Count > 1000)
        {
            yield return new ValidationResult("Playlists may not have more than 1000 songs", [nameof(Count)]);
        }
        else if (Count > 100)
        {
            if (SubscriptionLevel < SubscriptionLevel.Bronze)
            {
                yield return new ValidationResult("You must have at least a bronze subscription to create a playlist of more than a hundred songs.", [nameof(Count)]);
            }
        }
    }
}

public class ExportInfo : PlaylistCreateInfo
{
    [Display(Name = "Only include the dances that I searched on")]
    public bool IncludeSpecificDances { get; set; }
    /// <summary>The export is only the caller's own votes and tags</summary>
    public bool IsSelf { get; set; }

    /// <summary>Whether the page offers the export, and whether posting its form is allowed</summary>
    public bool CanExport => IsAuthenticated && (IsPremium || IsSelf);
}

public class PlayListIndex
{
    public PlayListType Type;
    public List<PlayList> PlayLists;
    public bool ShowDeleted;
    public string FilteredUser;

    public string Data1Name => PlayList.GetData1Name(Type);
    public string Data2Name => PlayList.GetData2Name(Type);

    public bool HasData1 => !string.Equals(Data1Name, "Data1");

    public bool HasData2 => !string.Equals(Data2Name, "Data2");
}
