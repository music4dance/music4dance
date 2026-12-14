namespace m4dModels;

/// <summary>
/// The optional fields the live search index has. Fields added in place
/// (<see cref="SongIndex.AddMissingIndexFields"/>) are absent from an index until that runs, and
/// uploading a field the index doesn't have fails the whole batch, so the upload paths read this
/// once a batch and <c>DocumentFromSong</c> writes only what is present. The next in-place field
/// costs one property here and one check in <see cref="SongIndex.GetCapabilitiesAsync"/>.
/// See architecture/songs/individual-artists.md §5.
/// </summary>
public sealed record IndexCapabilities(bool Artists = false, bool UserVotes = false)
{
    /// <summary>The fields every index has: nothing optional</summary>
    public static readonly IndexCapabilities None = new();

    /// <summary>Every optional field</summary>
    public static readonly IndexCapabilities All = new(Artists: true, UserVotes: true);
}
