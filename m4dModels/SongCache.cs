namespace m4dModels;

public class SongCache
{
    private readonly Dictionary<Guid, Song> _queuedSongs = [];
    private readonly Dictionary<Guid, Song> _songs = [];

    // The songs in _songs that UpdateSong put there, rather than a stats build or a snapshot
    private readonly HashSet<Guid> _updated = [];

    public async Task LoadSongs(IEnumerable<string> songs, DanceMusicCoreService dms)
    {
        var loaded = await dms.SongIndex.CreateSongs(songs);
        AddSongs(loaded);
    }

    public void AddSongs(IEnumerable<Song> songs)
    {
        foreach (var s in songs)
        {
            _songs[s.SongId] = s;
        }
    }

    public void UpdateSong(Song song)
    {
        lock (_queuedSongs)
        {
            _queuedSongs[song.SongId] = song;


            if (song.IsNull)
            {
                _ = _songs.Remove(song.SongId);
                _ = _updated.Remove(song.SongId);
            }
            else
            {
                _songs[song.SongId] = song;
                _ = _updated.Add(song.SongId);
            }
        }
    }

    public IEnumerable<Song> DequeueSongs()
    {
        lock (_queuedSongs)
        {
            var ret = _queuedSongs.Values.ToList();
            _queuedSongs.Clear();
            return ret;
        }
    }

    public Song FindSongDetails(Guid songId)
    {
        return _songs.GetValueOrDefault(songId);
    }

    /// <summary>
    /// The song as this process last saved it, or null. The search index may not have that version
    /// yet: SaveSongsImmediate uploads in the background. Unlike <see cref="FindSongDetails"/>, never
    /// a song loaded from a snapshot, whose users are anonymized.
    /// </summary>
    public Song FindUpdatedSong(Guid songId)
    {
        lock (_queuedSongs)
        {
            return _updated.Contains(songId) ? _songs.GetValueOrDefault(songId) : null;
        }
    }

    public IEnumerable<Song> GetAllSongs()
    {
        return _songs.Values.Where(s => !s.IsNull);
    }

    public List<string> Serialize()
    {
        return [.. _songs.Select(s => s.Value.ToString())];
    }

    /// <summary>
    /// The songs with these ids, in order, without the ones that aren't cached: deleting a song
    /// drops it from here at once, but the ids listed in the stats stay until they're rebuilt.
    /// </summary>
    public List<Song> FindSongs(IEnumerable<string> ids)
    {
        return [.. ids.Select(id => FindSongDetails(new Guid(id))).Where(s => s != null)];
    }
}
