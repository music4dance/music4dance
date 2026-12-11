using Microsoft.CSharp.RuntimeBinder;

using System.Diagnostics;

namespace m4dModels;

internal class SpotifyService : MusicService
{
    public SpotifyService() :
        base(
            ServiceType.Spotify,
            'S',
            "Spotify",
            "spotify_client",
            "listen on spotify",
            "https://open.spotify.com/track/{0}",
            "https://api.spotify.com/v1/search?q={0}&type=track",
            "https://api.spotify.com/v1/tracks/{0}")
    {
    }

    public override string BuildLookupRequest(string url)
    {
        if (url.Contains("/album/"))
        {
            var id = url[(url.LastIndexOf('/') + 1)..];

            return $"https://api.spotify.com/v1/albums/{id}";
        }

        if (url.Contains("/playlist/"))
        {
            var rg = url.Split(['/'], StringSplitOptions.RemoveEmptyEntries);

            if (rg.Length == 6)
            {
                var user = rg[3];
                var id = rg[5];

                return $"https://api.spotify.com/v1/users/{user}/playlists/{id}";
            }
            else if (rg.Length > 1)
            {
                return $"https://api.spotify.com/v1/playlists/{rg[rg.Length - 1]}";
            }
        }

        return null;
    }

    public override string GetNextRequest(dynamic last)
    {
        return FoldTracks(last)?.next;
    }

    public override int? CountItems(dynamic results)
    {
        if (results == null)
        {
            return null;
        }

        try
        {
            dynamic items = FoldTracks(results)?.items;
            return items == null ? null : (int)items.Count;
        }
        catch (RuntimeBinderException)
        {
            return null;
        }
    }

    private static dynamic FoldTracks(dynamic results)
    {
        try
        {
            return results.tracks ?? results;
        }
        catch (RuntimeBinderException)
        {
            return results;
        }
    }


    public override async Task<IList<ServiceTrack>> ParseSearchResults(
        dynamic results, Func<string, Task<dynamic>> getResult,
        IEnumerable<string> excludeTracks)
    {
        var excludeMap = new HashSet<string>(excludeTracks ?? []);

        if (results == null)
        {
            return null;
        }

        var ret = new List<ServiceTrack>();

        var folded = FoldTracks(results);
        if (folded == null)
        {
            return ret;
        }

        dynamic items = folded.items;
        if (items == null)
        {
            return ret;
        }

        foreach (var track in items)
        {
            var trackT = track;
            try
            {
                if (track.track != null)
                {
                    trackT = track.track;
                }
            }
            catch (Exception)
            {
                Trace.WriteLine($"Unable to parse track ${track.toString()}");
            }

            string trackId = trackT.id;
            if (trackId != null && !excludeMap.Contains(trackId))
            {
                ret.Add(await ParseTrackResults(trackT, getResult));
            }
        }

        try
        {
            // Only albums have an album_type field...
            var a = results.album_type;

            if (a != null)
            {
                var name = results.name;
                foreach (var t in ret)
                {
                    t.Album = name;
                }
            }
        }
        catch (Exception)
        {
            // Figure out the appropriate binding exception to catch.
        }

        return ret;
    }

    public override Task<ServiceTrack> ParseTrackResults(dynamic track,
        Func<string, Task<dynamic>> getResult)
    {
        if (track == null)
        {
            return Task.FromResult<ServiceTrack>(null);
        }

        try
        {
            dynamic artists = track.artists;
            var artist = artists != null && artists.Count > 0 ? artists[0] : null;
            var artistNames = new List<string>();
            if (artists != null)
            {
                foreach (var a in artists)
                {
                    string artistName = a?.name;
                    if (!string.IsNullOrWhiteSpace(artistName))
                    {
                        artistNames.Add(artistName);
                    }
                }
            }
            var album = track.album;

            int trackNum = track.track_number;
            if (track.disc_number > 1)
            {
                trackNum = new TrackNumber(trackNum, (int)track.disc_number, null);
            }

            bool? isPlayable = null;
            try
            {
                isPlayable = track.is_playable;
            }
            catch (RuntimeBinderException)
            {
            }

            string sample = null;
            try
            {
                sample = track.preview_url;
            }
            catch (RuntimeBinderException)
            {
            }

            string isrc = null;
            try
            {
                var externalIds = track.external_ids;
                if (externalIds != null)
                {
                    isrc = externalIds.isrc;
                }
            }
            catch (RuntimeBinderException)
            {
            }

            string imageUrl = null;
            if (album?.images != null)
            {
                var width = int.MaxValue;
                foreach (var image in album.images)
                {
                    if (image.width >= width)
                    {
                        continue;
                    }

                    imageUrl = image.url;
                    width = image.width;
                }
            }

            var st = new ServiceTrack
            {
                Service = ServiceType.Spotify,
                TrackId = track.id,
                Name = track.name,
                //AltId = altId,
                Artist = artist?.name,
                Artists = artistNames.Count > 0 ? [.. artistNames] : null,
                Album = album?.name,
                CollectionId = album?.id,
                ImageUrl = imageUrl,
                //ReleaseDate = track.ReleaseDate,
                // Spotify deprecated artist (and album) genres in 2026 and stopped returning
                // them, so a Spotify track has no genres (architecture/plans/genre-tag-quality.md)
                Duration = (track.duration_ms + 500) / 1000,
                TrackNumber = trackNum,
                IsPlayable = isPlayable,
                SampleUrl = sample,
                ISRC = GetService(ServiceType.ISRC).NormalizeId(isrc)
            };

            return Task.FromResult(st);

        }
        catch (RuntimeBinderException e)
        {
            Trace.WriteLine($"SpotifyService.ParseTrackResults failed: {e.Message}");
            return Task.FromResult<ServiceTrack>(null);
        }

    }

    public override string BuildPlayListLink(PlayList playList, string user, string email)
    {
        var alias = email.Split('@')[0];
        return $"https://open.spotify.com/user/{alias}/playlist/{playList.Id}";
    }

    public override string BuildPlayListLink(string id)
    {
        return $"https://open.spotify.com/playlist/{id}";
    }
}
