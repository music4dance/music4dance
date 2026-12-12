using DanceLibrary;

using Microsoft.Extensions.FileProviders;

using Newtonsoft.Json;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

using TagList = m4dModels.TagList;

namespace m4d.Utilities;

public class MusicServiceManager(IConfiguration configuration)
{
    private IConfiguration Configuration { get; } = configuration;

    // The client the music service requests go through. Tests set a fake handler here (no
    // network); production uses the shared client.
    internal HttpClient Http { get; init; } = HttpClientHelper.Client;

    // The wait after a 429. Tests shorten it.
    internal TimeSpan ThrottleDelay { get; init; } = TimeSpan.FromSeconds(15);

    private static readonly ILogger Logger = ApplicationLogging.CreateLogger<MusicServiceManager>();

    private static readonly Regex MeterRegex = new(@"^\d+/\d+$", RegexOptions.Compiled);

    public async Task<bool> UpdateSongAndServices(DanceMusicCoreService dms, Song sd,
        bool crossRetry = false)
    {
        var changed = false;
        // ReSharper disable once LoopCanBeConvertedToQuery
        foreach (var service in MusicService.GetSearchableServices())
        {
            if (crossRetry && sd.Purchase != null && sd.Purchase.Contains(service.CID))
            {
                break;
            }

            if (await UpdateSongAndService(dms, sd, service))
            {
                _ = await UpdateAudioData(dms, service, sd);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Like <see cref="UpdateSongAndServices"/> but skips any service for which the song
    /// has already been tried (has a purchase ID or a recorded failure). Suitable for
    /// bulk-commit paths where existing songs should not be re-queried against the service.
    /// Audio data gaps (tempo, sample URL) are still filled if missing.
    /// </summary>
    public async Task<bool> ConditionalUpdateSongAndServices(DanceMusicCoreService dms, Song sd)
    {
        var changed = false;
        foreach (var service in MusicService.GetSearchableServices())
        {
            if (await ConditionalUpdateSongAndService(dms, sd, service))
            {
                _ = await UpdateAudioData(dms, service, sd);
                changed = true;
            }
            else if (sd.ServiceTried(service))
            {
                // Service already tried — skip full enrichment but still fill audio data gaps
                changed |= await UpdateAudioData(dms, service, sd);
            }
        }

        return changed;
    }

    public async Task<bool> UpdateAudioData(DanceMusicCoreService dms, MusicService service, Song sd)
    {
        var changed = false;
        if (service.Id == ServiceType.Spotify && (sd.Tempo == null || sd.Danceability == null))
        {
            changed |= await GetEchoData(dms, sd);

            // After getting tempo from Spotify, validate and correct if needed
            if (changed && sd.Tempo.HasValue)
            {
                changed |= await ValidateAndCorrectTempo(dms, sd);
            }
        }

        if ((service.Id == ServiceType.Spotify || service.Id == ServiceType.ITunes) && sd.Sample == null)
        {
            changed |= await GetSampleData(dms, sd);
        }

        // Apple Music lookups carry ISRCs; legacy iTunes lookups don't, so don't spend calls on them
        if ((service.Id == ServiceType.Spotify || (service.Id == ServiceType.ITunes && UseAppleMusicLookup)) &&
            sd.GetPurchaseId(ServiceType.ISRC) == null)
        {
            changed |= await GetISRCData(dms, sd, service);
        }

        return changed;
    }

    public async Task<bool> UpdateSongAndService(
        DanceMusicCoreService dms, Song sd, MusicService service)
    {
        var tracks = await MatchSongAndService(sd, service);
        return await UpdateFromTracks(dms, sd, tracks);
    }

    public async Task<bool> ConditionalUpdateSongAndService(
        DanceMusicCoreService dms, Song sd, MusicService service)
    {
        if (sd.ServiceTried(service))
        {
            return false;
        }

        var found = await UpdateSongAndService(dms, sd, service);
        return found || sd.RecordFail(service);
    }

    private static async Task<bool> UpdateFromTracks(
        DanceMusicCoreService dms, Song sd, IList<ServiceTrack> tracks)
    {
        if (tracks.Count <= 0)
        {
            return false;
        }

        // Leave an id another song already holds where it is and queue the pair for review,
        // rather than giving the id a second song (see SharedIdLog)
        var held = await dms.SharedIds.CheckIds(sd, TrackClaims(tracks),
            $"{MusicService.GetService(tracks[0].Service).Name} lookup");
        tracks = [.. tracks.Where(t => !held.Contains(TrackKey(t)))];
        if (tracks.Count == 0)
        {
            return false;
        }

        var edit = await Song.Create(sd, dms);

        var tags = new TagList();
        foreach (var foundTrack in tracks)
        {
            _ = UpdateMusicServiceFromTrack(dms, edit, foundTrack, ref tags,
                includeIsrc: !held.Contains(IsrcKey(foundTrack.ISRC)));
        }

        var user = MusicService.GetService(tracks[0].Service).ApplicationUser;
        if (user != null)
        {
            tags = tags.Add(sd.GetUserTags(user.UserName));
        }

        return await dms.SongIndex.EditSong(
            user, sd, edit,
            [new UserTag { Id = string.Empty, Tags = tags }]);
    }

    public async Task<IList<ServiceTrack>> MatchSongAndService(Song sd, MusicService service)
    {
        IList<ServiceTrack> found = [];
        var tracks = await FindMusicServiceSong(service, sd);

        // First try the full title/artist
        if ((tracks == null || tracks.Count == 0) &&
                !string.Equals(DefaultServiceSearch(sd, true), DefaultServiceSearch(sd, false)))
        // Now try cleaned up title/artist (remove punctuation and stuff in parens/brackets)
        {
            tracks = await FindMusicServiceSong(service, sd);
        }

        if (tracks == null || tracks.Count <= 0)
        {
            return found;
        }

        // First filter out anything that's not a title-artist match (weak)
        tracks = sd.TitleArtistFilter(tracks);
        if (tracks.Count <= 0)
        {
            return found;
        }

        // Then check for exact album match if we don't have a tempo
        if (!sd.Length.HasValue)
        {
            foreach (var track in tracks.Where(
                track =>
                    sd.FindAlbum(track.Album, track.TrackNumber) != null))
            {
                found.Add(track);
                break;
            }
        }
        // If not exact album match and the song has a length, choose all albums with the same tempo (delta a few seconds)
        else
        {
            found = sd.DurationFilter(tracks, 6);
        }

        // If no album name or length match, choose the 'dominant' version of the title/artist match by clustering lengths
        //  Note that this degenerates to choosing a single album if that is what is available
        if (found.Count == 0 && !sd.HasRealAblums)
        {
            var track = Song.FindDominantTrack(tracks);
            if (track.Duration != null)
            {
                found = Song.DurationFilter(tracks, track.Duration.Value, 6);
            }
        }

        // Add back in any existing tracks for this service.
        // Reconstruct from local album data to avoid an unnecessary API round-trip —
        // the song already has this data from prior enrichment, so there is no need
        // to re-validate the IDs against the service.
        var existingIds = sd.GetPurchaseIds(service);
        foreach (var id in existingIds.Where(id => found.All(f => f.TrackId != id)))
        {
            var existingAlbum = sd.Albums.FirstOrDefault(
                a => a.GetPurchaseIdentifier(service.Id, PurchaseType.Song) == id);
            found.Add(new ServiceTrack
            {
                Service = service.Id,
                TrackId = id,
                Name = sd.Title,
                Artist = sd.Artist,
                Album = existingAlbum?.Name,
                TrackNumber = existingAlbum?.Track,
                CollectionId = existingAlbum?.GetPurchaseIdentifier(service.Id, PurchaseType.Album)
            });
        }

        return found;
    }

    private static string TrackKey(ServiceTrack track)
    {
        var service = MusicService.GetService(track.Service);
        return $"{service.CID}:{service.NormalizeId(track.TrackId)}";
    }

    private static string IsrcKey(string isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        var service = MusicService.GetService(ServiceType.ISRC);
        return $"{service.CID}:{service.NormalizeId(isrc)}";
    }

    private static string DescribeTrack(ServiceTrack track)
    {
        var length = track.Duration.HasValue
            ? $" ({track.Duration.Value / 60}:{track.Duration.Value % 60:00})"
            : string.Empty;
        return $"{MusicService.GetService(track.Service).Name} {track.TrackId}: " +
            $"{track.Name} by {track.Artist} on {track.Album}{length}";
    }

    // The ids attaching these tracks would add: each track's own id and its ISRC
    private static Dictionary<string, string> TrackClaims(IEnumerable<ServiceTrack> tracks)
    {
        var claims = new Dictionary<string, string>();
        foreach (var track in tracks)
        {
            _ = claims.TryAdd(TrackKey(track), DescribeTrack(track));
            var isrc = IsrcKey(track.ISRC);
            if (isrc != null)
            {
                _ = claims.TryAdd(isrc, DescribeTrack(track));
            }
        }

        return claims;
    }

    public static Song UpdateMusicServiceFromTrack(DanceMusicCoreService dms,
        Song song, ServiceTrack track, ref TagList tags, bool includeIsrc = true)
    {
        var trackId = track.TrackId;
        var ret = UpdateMusicService(
            song, MusicService.GetService(track.Service),
            track.Name, track.Album, track.Artist, trackId, track.CollectionId,
            track.AltId, track.Duration.ToString(), track.TrackNumber);

        if (includeIsrc && !string.IsNullOrWhiteSpace(track.ISRC))
        {
            var ad = song.FindAlbum(track.Album, track.TrackNumber);
            ad?.AddPurchaseId(PurchaseType.Song, ServiceType.ISRC, track.ISRC);
        }

        if (track.Genres != null)
        {
            tags = tags.Add(
                new TagList(
                    dms.NormalizeTags(
                        string.Join("|", track.Genres.Select(TagList.Clean)),
                        "Music")));
        }

        return ret;
    }

    public static Song UpdateMusicService(Song song, MusicService service, string name,
        string album, string artist, string trackId, string collectionId, string alternateId,
        string duration, int? trackNum)
    {
        // This is a very transitory object to hold the old values for a semi-automated edit
        var alt = new Song();

        if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(song.Title))
        {
            alt.Title = song.Title;
            song.Title = name;
        }

        if (!string.IsNullOrWhiteSpace(artist) && string.IsNullOrWhiteSpace(song.Artist))
        {
            alt.Artist = song.Artist;
            song.Artist = artist;
        }

        var ad = song.FindAlbum(album, trackNum);
        if (ad != null)
        {
            // If there is a match set up the new info next to the album
            var aidxM = song.Albums.IndexOf(ad);

            for (var aidx = 0; aidx < song.Albums.Count; aidx++)
            {
                if (aidx == aidxM)
                {
                    var adA = new AlbumDetails(ad);
                    if (string.IsNullOrWhiteSpace(ad.Name))
                    {
                        adA.Name = ad.Name;
                        ad.Name = album;
                    }

                    if (!ad.Track.HasValue || ad.Track.Value == 0)
                    {
                        adA.Track = ad.Track;
                        ad.Track = trackNum;
                    }

                    alt.Albums.Add(adA);
                }
                else
                {
                    alt.Albums.Add(new AlbumDetails());
                }
            }
        }
        else
        {
            // Otherwise just add an album
            ad = new AlbumDetails
            { Name = album, Track = trackNum, Index = song.GetNextAlbumIndex() };
            //song.Albums.Insert(0, ad);
            song.Albums.Add(ad);
        }

        UpdateMusicServicePurchase(ad, service, PurchaseType.Song, trackId, alternateId);
        if (collectionId != null)
        {
            UpdateMusicServicePurchase(ad, service, PurchaseType.Album, collectionId);
        }

        if ((!song.Length.HasValue || song.Length == 0) && !string.IsNullOrWhiteSpace(duration))
        {
            try
            {
                var sd = new SongDuration(duration);

                var length = decimal.ToInt32(sd.Length);
                if (length > 9999)
                {
                    length = 9999;
                }

                if (length != song.Length)
                {
                    alt.Length = song.Length;
                    song.Length = length;
                }
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        return alt;
    }

    private static void UpdateMusicServicePurchase(AlbumDetails ad, MusicService service,
        PurchaseType pt, string trackId, string alternateId = null)
    {
        // Services (Spotify in particular) periodically reissue a different id for what is
        // otherwise the same recording/album that FindAlbum already matched us to. AddPurchaseId
        // accumulates rather than overwrites, so an older id already on file isn't lost - both
        // will continue to match this song (see AlbumDetails.AddPurchaseId).
        _ = ad.AddPurchaseId(pt, service.Id, trackId);
        if (!string.IsNullOrWhiteSpace(alternateId))
        {
            _ = ad.AddPurchaseId(pt, ServiceType.AMG, alternateId);
        }
    }

    public static string DefaultServiceSearch(Song song, bool clean)
    {
        if (clean)
        {
            return song.CleanTitle + " " + song.CleanArtist;
        }

        return song.Title + " " + song.Artist;
    }

    #region Search

    public async Task<IList<ServiceTrack>> FindMusicServiceSong(MusicService service = null,
        Song song = null, string title = null, string artist = null,
        string album = null)
    {
        IList<ServiceTrack> list;
        if (song != null)
        {
            if (title == null)
            {
                artist ??= song.Artist;
            }

            title ??= song.Title;
        }

        ArgumentNullException.ThrowIfNull(title);

        ArgumentNullException.ThrowIfNull(artist);

        if (service != null)
        {
            list = await DoFindMusicServiceSong(service, title, artist);
        }
        else
        {
            var acc = new List<ServiceTrack>();
            foreach (var s in MusicService.GetSearchableServices())
            {
                var tracks = await DoFindMusicServiceSong(
                    s,
                    title, artist);

                if (tracks != null)
                {
                    acc.AddRange(tracks);
                }
            }

            list = acc;
        }

        if (list == null || list.Count == 0)
        {
            var cleanArtist = Song.CleanString(artist);
            var cleanTitle = Song.CleanString(title);
            return cleanArtist == artist && cleanTitle == title
                ? null
                : await FindMusicServiceSong(service, song, cleanTitle, cleanArtist, album);
        }

        list = FilterKaraoke(list);

        list = song != null ? song.RankTracks(list) : Song.RankTracksByCluster(list, album);

        return list;
    }

    public virtual async Task<ServiceTrack> GetMusicServiceTrack(string id, MusicService service)
    {
        var extra = id.IndexOf('[');
        if (extra != -1)
        {
            id = id[..extra];
        }

        var sid = $"\"{service.CID}:{id}\"";
        if (TrackCache.Count > 10000)
        {
            TrackCache.Clear();
        }

        // Concurrent requests for one id share a single lookup (the Lazy), and only a successful
        // lookup stays cached: a failure (a 429, a timeout, an unknown id, an exception) is retried
        // next time. So is an iTunes track without an ISRC while Apple Music lookups are on: it
        // most likely came from the legacy fallback, and the Apple Music answer would carry one.
        var cached = TrackCache.GetOrAdd(sid, _ => new Lazy<Task<ServiceTrack>>(
            () => FetchMusicServiceTrack(id, service), LazyThreadSafetyMode.ExecutionAndPublication));
        ServiceTrack ret;
        try
        {
            ret = await cached.Value;
        }
        catch
        {
            _ = TrackCache.TryRemove(new KeyValuePair<string, Lazy<Task<ServiceTrack>>>(sid, cached));
            throw;
        }

        if (ret == null ||
            (service.Id == ServiceType.ITunes && ret.ISRC == null && AppleMusicLookupEnabled))
        {
            _ = TrackCache.TryRemove(new KeyValuePair<string, Lazy<Task<ServiceTrack>>>(sid, cached));
        }

        return ret;
    }

    // The bearer token a data-API call carries. A seam so tests needn't reach the token endpoint.
    protected virtual Task<string> ServiceAuthorization(MusicService service, IPrincipal principal) =>
        AdmAuthentication.GetServiceAuthorization(Configuration, service.Id, principal);

    private async Task<ServiceTrack> FetchMusicServiceTrack(string id, MusicService service)
    {
        if (service.Id == ServiceType.ITunes && UseAppleMusicLookup)
        {
            var (answered, track) = await FetchAppleMusicTrack(id, service);
            if (answered)
            {
                return track;
            }
        }

        ServiceTrack ret = null;
        if (service.Id != ServiceType.Amazon)
        {
            try
            {
                var request = service.BuildTrackRequest(id);
                var results = await GetMusicServiceResults(request, service);
                ret = await service.ParseTrackResults(
                    results,
                    (Func<string, Task<dynamic>>)(req => GetMusicServiceResults(req, service)));
            }
            catch (Exception ex)
            {
                Logger.LogInformation("Failed to get track {Id} from {Service}: {Message}",
                    id, service.Name, ex.Message);
            }
        }

        return ret;
    }

    // Stage 1 of the Apple Music API migration: iTunes id lookups go to the Apple Music API, which
    // returns ISRCs and doesn't have the legacy API's 20-calls-a-minute limit. On when the developer
    // token is configured, unless AppleMusic:TrackLookup is false (the kill switch).
    public const string AppleMusicTrackLookupKey = "AppleMusic:TrackLookup";

    // Configured and not switched off. Anything but "false" leaves it on, so a mistyped value
    // ("off", "0") can't break lookups: the switch is for turning it off quickly, so spell it false.
    internal bool AppleMusicLookupEnabled =>
        AppleMusicAuthentication.IsConfigured(Configuration) &&
        !(bool.TryParse(Configuration[AppleMusicTrackLookupKey], out var on) && !on);

    internal bool UseAppleMusicLookup =>
        AppleMusicLookupEnabled && DateTime.UtcNow >= s_appleMusicSuspendedUntil;

    // A rejected token or a key that can't be read fails the same way for every lookup, so lookups
    // use the legacy API for a while instead of failing on Apple first each time. A 429 suspends
    // them briefly: a lookup someone is waiting on shouldn't sit through the batch's 15s waits.
    private static readonly TimeSpan AppleMusicSuspension = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan AppleMusicThrottleSuspension = TimeSpan.FromMinutes(1);
    private static DateTime s_appleMusicSuspendedUntil = DateTime.MinValue;

    internal static void ResumeAppleMusicLookups() => s_appleMusicSuspendedUntil = DateTime.MinValue;

    // Answered is false when Apple couldn't answer, so the caller asks the legacy API.
    //
    // By design, an id that isn't in the storefront is an answer (answered, no track), and the
    // legacy lookup isn't asked. The ISRC backfill checked 2,620 such ids: the legacy lookup knew
    // none of them, and the only difference found ran the other way (ids Apple has and the legacy
    // lookup doesn't). Asking it anyway would spend its 20-calls-a-minute quota for nothing. If a
    // case turns up that only the legacy lookup answers, this is the place to change.
    private async Task<(bool Answered, ServiceTrack Track)> FetchAppleMusicTrack(string id, MusicService service)
    {
        // Catalog ids are numeric; anything else goes to the legacy lookup as it always has
        if (!IsCatalogId(id))
        {
            return (false, null);
        }

        try
        {
            var results = await GetMusicServiceResults(
                ITunesService.BuildAppleMusicSongsRequest(AppleMusicStorefront, [id]), service,
                appleThrottleRetries: 0);
            if (results?.data == null)
            {
                return (false, null);
            }

            ServiceTrack track = await service.ParseTrackResults(results, null);
            return (true, track);
        }
        catch (Exception ex)
        {
            TimeSpan? suspension = ex switch
            {
                AppleMusicThrottledException => AppleMusicThrottleSuspension,
                MusicServiceRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                    AppleMusicSuspension,
                WebException => null,
                // The key couldn't be read (AppleMusicAuthentication.ImportPrivateKey)
                InvalidOperationException => AppleMusicSuspension,
                _ => null,
            };
            var suspend = suspension.HasValue;
            if (suspend)
            {
                s_appleMusicSuspendedUntil = DateTime.UtcNow + suspension.Value;
            }

            Logger.LogWarning(
                "Apple Music lookup of {Id} failed ({Error}: {Message}); using the iTunes lookup{Suspended}",
                id, ex.GetType().Name, ex.Message,
                suspend ? $" until {s_appleMusicSuspendedUntil:u}" : string.Empty);
            return (false, null);
        }
    }

    public async Task<Song> CreateSong(DanceMusicCoreService dms,
        ApplicationUser user, string id, MusicService service, string danceId = null)
    {
        var track = await GetMusicServiceTrack(id, service);

        if (track == null)
        {
            return null;
        }

        var song = await Song.UserCreateFromTrack(dms, user, track, danceId);

        var found = false;
        var oldSong = await FindSongByISRC(dms, track.ISRC);
        var matchedByTitle = oldSong == null;
        oldSong ??= await dms.SongIndex.FindMatchingSong(song);

        // The track's own song, kept for the feat. cleanup below once the catalog song is enriched
        var incoming = song;
        if (oldSong != null)
        {
            found = true;
            song = oldSong;
        }

        _ = await UpdateSongAndServices(dms, song);
        _ = await UpdateFromTracks(dms, song, [track]);
        _ = await UpdateAudioData(dms, service, song);

        if (found && matchedByTitle)
        {
            song = await NameMergedSong(dms, song, incoming);
        }

        // Enrichment can add ids (an iTunes match, ISRCs for other Spotify ids) that the checks
        // above couldn't see; if a catalog song already holds one, attach the track to it instead
        if (!found)
        {
            var existing = await dms.SongIndex.FindSongByServiceIds(song);
            if (existing != null)
            {
                Logger.LogInformation(
                    "Service id match after enrichment: track {TrackId} goes to existing song {SongId}",
                    id, existing.SongId);
                _ = await UpdateFromTracks(dms, existing, [track]);
                song = existing;
                found = true;
            }
        }

        if (found)
        {
            await dms.SongIndex.SaveSong(song);
        }

        return song;
    }

    /// <summary>
    /// Names a catalog song that an add matched by title (SongIndex.MergeFromTitle) the way the
    /// shared-id review names a merge: a feat. credit the track brings moves into the individual
    /// artists (FeaturedCleanup.Propose), and a remaster note doesn't overwrite a clean title. The
    /// names are an edit by the music4dance account, and the song is reloaded to see them. Returns
    /// the song with the names applied (or the same song when they already match).
    /// </summary>
    internal static async Task<Song> NameMergedSong(DanceMusicCoreService dms, Song merged, Song incoming)
    {
        // The same knowledge the add-time match compared the two credits with, so the naming splits
        // a credit (a leader, "A & B") the way the match did
        var knowledge = await dms.SongIndex.CreditKnowledge(merged, incoming);
        var names = FeaturedCleanup.Propose(merged, [incoming], knowledge);
        if (!merged.AppendNameEdit(new ApplicationUser(Song.M4dUser), names))
        {
            return merged;
        }

        return await Song.Create(merged.SongId, [.. merged.SongProperties], dms);
    }

    /// <summary>
    /// Looks up an existing catalog song by ISRC (recording code). Services — Spotify in
    /// particular — periodically reissue a different track id for what is, recording-wise, the
    /// same song (see AlbumDetails.AddPurchaseId), so an exact-id-match miss doesn't necessarily
    /// mean the song is new. ISRC is a stronger identity signal than title/artist matching and is
    /// tried first in CreateSong, ahead of SongIndex.FindMatchingSong's title-based dedup.
    /// </summary>
    internal async Task<Song> FindSongByISRC(DanceMusicCoreService dms, string isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        var isrcService = MusicService.GetService(ServiceType.ISRC);
        isrc = isrcService.NormalizeId(isrc);
        var match = await dms.SongIndex.GetSongFromService(isrcService, isrc);
        if (match != null)
        {
            Logger.LogInformation(
                "ISRC fallback matched existing song {SongId} for ISRC {Isrc}",
                match.SongId, isrc);
        }

        return match;
    }

    /// <summary>
    /// Attaches one or more already-fetched service tracks (e.g. playlist entries) to an
    /// existing catalog song that was matched by ISRC rather than by service id directly — the
    /// batched, playlist-viewer counterpart to CreateSong's single-track ISRC fallback (see
    /// FindSongByISRC). Unlike CreateSong, this does not run the broader
    /// UpdateSongAndServices/UpdateAudioData enrichment pass; it only records the id(s) so the
    /// song is findable by them going forward.
    /// </summary>
    public async Task AttachTracksToSong(DanceMusicCoreService dms, Song song, IList<ServiceTrack> tracks)
    {
        _ = await UpdateFromTracks(dms, song, tracks);
        await dms.SongIndex.SaveSong(song);
    }

    // Process-wide, so a track is looked up once across requests (the manager is built per request).
    // Tests give their manager its own cache (TrackCache) so fixture data can't reach other managers.
    private static readonly ConcurrentDictionary<string, Lazy<Task<ServiceTrack>>> s_sharedTrackCache = new();

    internal ConcurrentDictionary<string, Lazy<Task<ServiceTrack>>> TrackCache { get; init; } = s_sharedTrackCache;

    private static bool AllTracksKnown(int? totalTracks, IEnumerable<string> oldTrackList) =>
        oldTrackList != null && totalTracks is > 0 && totalTracks.Value <= oldTrackList.Count();

    // Every item the service counts came back, so a playlist with no new tracks was read in
    // full: its extra items are ones that never become tracks (a local file, a track Spotify
    // removed, the same track twice). Only for a caller asking what's new (oldTrackList): to a
    // viewer, a playlist with no tracks they can use is still "doesn't exist or is empty"
    private static bool AllItemsRead(int? totalTracks, int itemsRead, IEnumerable<string> oldTrackList) =>
        oldTrackList != null && totalTracks is > 0 && itemsRead >= totalTracks.Value;

    public async Task<GenericPlaylist> LookupPlaylist(MusicService service, string url,
        IEnumerable<string> oldTrackList = null, IPrincipal principal = null,
        int? maxTracks = null)
    {
        dynamic results;
        try
        {
            results = await GetMusicServiceResults(service.BuildLookupRequest(url), service, principal);
        }
        catch (MusicServiceRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Only the playlist's own lookup: a 404 on a later page or track isn't the playlist
            throw new PlaylistNotFoundException(url, e);
        }

        if (results == null)
        {
            return null;
        }

        var name = results.name.ToString();
        var description = results.description?.ToString();
        var ownerId = results.owner?.id?.ToString();
        var ownerName = results.owner?.display_name?.ToString();
        int? totalTracks = (int?)(results.tracks?.total ?? results.total);

        if (string.IsNullOrEmpty(ownerName))
        {
            // Albums have no "owner" the way playlists do; fall back to the contributing
            // artist(s) so the viewer has someone to attribute/link the album to.
            var artistNames = new List<string>();
            string firstArtistId = null;
            dynamic artists = results.artists;
            if (artists != null)
            {
                foreach (var artist in artists)
                {
                    firstArtistId ??= (string)artist.id;
                    artistNames.Add((string)artist.name);
                }
            }

            if (artistNames.Count > 0)
            {
                ownerId = firstArtistId;
                ownerName = string.Join(", ", artistNames);
            }
        }

        var itemsRead = (int?)service.CountItems(results) ?? 0;
        IList<ServiceTrack> tracks = await service.ParseSearchResults(
            results,
            (Func<string, Task<dynamic>>)(req => GetMusicServiceResults(req, service)),
            // ReSharper disable once PossibleMultipleEnumeration
            oldTrackList);

        // Once the caller has as many tracks as it will ever use (e.g. the playlist viewer's
        // subscription-tier match limit), stop paginating - fetching the rest of a large
        // playlist/album is otherwise pure waste. TotalCount
        // (captured above, from the API's own paging metadata) still reflects the true size.
        while ((maxTracks == null || tracks.Count < maxTracks.Value) &&
               (results = await NextMusicServiceResults(results, service, principal)) != null)
        {
            itemsRead += (int?)service.CountItems(results) ?? 0;
            var t = tracks as List<ServiceTrack> ?? [.. tracks];
            t.AddRange(
                await service.ParseSearchResults(
                    results,
                    (Func<string, Task<dynamic>>)(req => GetMusicServiceResults(req, service)),
                    // ReSharper disable once PossibleMultipleEnumeration
                    oldTrackList));
            tracks = t;
        }

        // With an oldTrackList the caller only wants the new tracks, so none can be an answer
        // (nothing new) rather than a failure: return the playlist with no tracks. Returning null
        // made the daily SongsFromSpotify batch report every unchanged playlist as "Unable to load
        // playlist". Only when the service's own count says every track is one already known,
        // though: no items from a playlist that reports more tracks than that (a changed response
        // shape, a page we couldn't read) is still a failure to load. A playlist whose total also
        // counts items that never become tracks (2026-12-11: 88 items, 85 known ids, the rest
        // local files or repeats) loaded fine if every item it counts came back.
        if (tracks == null || (tracks.Count == 0 && !AllTracksKnown(totalTracks, oldTrackList)
            && !AllItemsRead(totalTracks, itemsRead, oldTrackList)))
        {
            return null;
        }

        ComputeTrackPurchaseInfo(service, tracks);

        return new GenericPlaylist
        {
            Name = name,
            Description = description,
            OwnerId = ownerId,
            OwnerName = ownerName,
            IsAlbum = url.Contains("/album/"),
            TotalCount = totalTracks ?? tracks.Count,
            Tracks = tracks
        };
    }

    public async Task<GenericPlaylist> LookupPlaylistWithAudioData(MusicService service, string url,
        IEnumerable<string> oldTrackList = null, IPrincipal principal = null,
        int? maxTracks = null)
    {
        var playlist = await LookupPlaylist(service, url, oldTrackList, principal, maxTracks);
        if (playlist != null && service.Id == ServiceType.Spotify)
        {
            await FillEchoTracks(playlist);
        }
        return playlist;
    }

    // TODO: Handle services other than spotify
    public async Task<List<PlaylistMetadata>> GetPlaylists(MusicService service, IPrincipal principal)
    {
        if (service.Id != ServiceType.Spotify)
        {
            throw new ArgumentOutOfRangeException(
                nameof(service),
                "GetPlaylists currently only supports Spotify");
        }

        var results = await GetMusicServiceResults(
            "https://api.spotify.com/v1/me/playlists?limit=50", service,
            principal);

        if (results == null)
        {
            return [];
        }

        var playlists = ParsePlaylistResults(results);
        while ((results = await NextMusicServiceResults(results, service, principal)) != null)
        {
            playlists.AddRange(ParsePlaylistResults(results));
        }

        return playlists;
    }

    /// <summary>
    /// Gets the current user's Spotify playlists (owned or collaborative).
    /// </summary>
    /// <param name="service">The Spotify music service</param>
    /// <param name="principal">The user principal with Spotify OAuth</param>
    /// <returns>List of playlist metadata for user's playlists</returns>
    public async Task<List<PlaylistMetadata>> GetUserPlaylists(MusicService service, IPrincipal principal)
    {
        if (service.Id != ServiceType.Spotify)
        {
            throw new ArgumentOutOfRangeException(
                nameof(service),
                "GetUserPlaylists currently only supports Spotify");
        }

        var playlists = new List<PlaylistMetadata>();
        var url = "https://api.spotify.com/v1/me/playlists?limit=50";

        while (!string.IsNullOrEmpty(url))
        {
            var results = await GetMusicServiceResults(url, service, principal);
            if (results == null)
            {
                break;
            }

            var parsedPlaylists = ParsePlaylistResults(results);
            playlists.AddRange(parsedPlaylists);

            // Handle pagination
            url = results.next?.ToString();
        }

        return playlists;
    }

    public async Task<ServiceUser> LookupServiceUser(MusicService service, string id, IPrincipal principal = null)
    {
        if (service.Id != ServiceType.Spotify)
        {
            throw new ArgumentOutOfRangeException(
                nameof(service),
                "LookupServiceUser currently only supports Spotify");
        }

        try
        {
            var userResults = await GetMusicServiceResults(
                $"https://api.spotify.com/v1/users/{id}", service, principal);
            if (userResults == null)
            {
                return null;
            }

            var user = new ServiceUser
            {
                Id = id,
                Name = userResults.display_name,
                Playlists = await GetUserPlaylists(service, id, principal)
            };

            return user;
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"Unable to look up user {id} on {service.Name}: {ex.Message}");
            return null;
        }
    }

    private async Task<List<SimplePlaylist>> GetUserPlaylists(MusicService service, string id,
        IPrincipal principal = null)
    {
        var url = $"https://api.spotify.com/v1/users/{id}/playlists";
        var playlist = new List<SimplePlaylist>();
        while (url != null)
        {
            var results = await GetMusicServiceResults(url, service, principal);
            if (results == null)
            {
                url = null;
            }
            else
            {
                url = results.next;
                foreach (var item in results.items)
                    playlist.Add(new SimplePlaylist
                    {
                        Id = item.id,
                        Name = item.name,
                        Description = item.description,
                        TrackCount = item.tracks.total,
                        Owner = item.owner?.id,
                    });
            }
        }
        return playlist;
    }


    private List<PlaylistMetadata> ParsePlaylistResults(dynamic results)
    {
        if (results == null)
        {
            return null;
        }

        var ret = new List<PlaylistMetadata>();

        foreach (var playlist in results.items)
        {
            var external = playlist.external_urls;
            var link = (external != null && external.spotify != null) ? external.spotify : null;
            ret.Add(
                new PlaylistMetadata
                {
                    Id = playlist.id,
                    Name = playlist.name,
                    Description = playlist.description,
                    Link = link,
                    Reference = playlist.tracks?.href,
                    Count = playlist.tracks?.total
                });
        }

        return ret;
    }

    public virtual async Task<EchoTrack> LookupEchoTrack(string id, MusicService service)
    {
        var request =
            $"https://api.spotify.com/v1/audio-features/{id}";
        try
        {
            var results = await GetMusicServiceResults(request, service);
            return EchoTrack.BuildEchoTrack(results);
        }
        catch (WebException e)
        {
            Logger.LogError(e, $"Error looking up echo track {id}: {e.Message}");
            return null;
        }
    }

    public virtual async Task FillEchoTracks(GenericPlaylist playlist)
    {
        const int chunkSize = 10;
        try
        {
            var c = playlist.Tracks.Count;
            var service = MusicService.GetService(ServiceType.Spotify);
            for (var i = 0; i < playlist.Tracks.Count; i += chunkSize)
            {
                var ids = string.Join(',', playlist.Tracks.Skip(i).Take(chunkSize).Select(t => t.TrackId));
                var request = $"https://api.spotify.com/v1/audio-features?ids={ids}";

                var results = await GetMusicServiceResults(request, service);
                var audio = results.audio_features;

                for (var j = 0; j < int.Min(chunkSize, c - i); j++)
                {
                    var track = playlist.Tracks[i + j];
                    var echoTrack = audio[j];
                    track.AudioData = EchoTrack.BuildEchoTrack(echoTrack);
                }
            }
        }
        catch (WebException e)
        {
            Logger.LogError(e, $"Error looking up echo tracks: {e.Message}");
        }

    }

    #endregion

    #region Update

    public async Task<bool> GetEchoData(DanceMusicCoreService dms, Song song)
    {
        var service = MusicService.GetService(ServiceType.Spotify);
        var ids = song.GetPurchaseIds(service);
        var user = service.ApplicationUser;
        var edit = await Song.Create(song, dms);

        EchoTrack track = null;
        foreach (var id in ids)
        {
            track = await LookupEchoTrack(id, service);
            if (track != null)
            {
                break;
            }
        }

        if (track == null)
        {
            edit.Danceability = float.NaN;
            return await dms.SongIndex.EditSong(user, song, edit);
        }

        if (track.BeatsPerMinute != null)
        {
            edit.Tempo = track.BeatsPerMinute;
        }

        if (track.Danceability != null)
        {
            edit.Danceability = track.Danceability;
        }

        if (track.Energy != null)
        {
            edit.Energy = track.Energy;
        }

        if (track.Valence != null)
        {
            edit.Valence = track.Valence;
        }

        var tags = edit.GetUserTags(user.UserName);
        var meter = track.Meter;
        if (meter != null)
        {
            tags = tags.Add($"{meter}:Tempo");
        }

        if (!await dms.SongIndex.EditSong(
            user, song, edit,
            [
                new UserTag { Id = string.Empty, Tags = tags }
            ]))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates tempo against dance-specific rules and corrects if needed. Runs
    /// independently per dance rating - each dance's effective tempo (its own override,
    /// or the song-level tempo if it has none) is checked against that dance's rules, and
    /// only the dances that fail validation get an override applied. If every dance ends
    /// up agreeing on the same effective tempo afterward and that differs from the
    /// song-level tempo, the song-level tempo is promoted to match.
    /// </summary>
    internal async Task<bool> ValidateAndCorrectTempo(DanceMusicCoreService dms, Song song)
    {
        if (song.DanceRatings.Count == 0)
        {
            return false;
        }

        // Get meter from song properties - it's stored as a tag like "4/4:Tempo"
        var tempoTags = song.TagSummary.GetTagSet("Tempo");
        var meter = tempoTags.FirstOrDefault(t => MeterRegex.IsMatch(t));

        var corrections = new Dictionary<string, decimal>();
        var meterFlagged = false;
        string meterFlagReason = null;

        foreach (var dr in song.DanceRatings)
        {
            var effectiveTempo = dr.Tempo ?? song.Tempo;
            if (!effectiveTempo.HasValue)
            {
                continue;
            }

            var dance = Dances.Instance.DanceFromId(dr.DanceId);
            if (dance == null)
            {
                continue;
            }

            var validation = dance.ValidateTempo(effectiveTempo.Value, meter);

            if (validation.RequiresCorrection)
            {
                corrections[dr.DanceId] = validation.CorrectedTempo.Value;

                Logger.LogInformation(
                    "Tempo-bot corrected {Title} by {Artist} ({DanceId}): {Original} -> {Corrected} BPM. Reason: {Reason}",
                    song.Title, song.Artist, dr.DanceId, effectiveTempo.Value, validation.CorrectedTempo,
                    validation.CorrectionReason);
            }

            if (validation.RequiresMeterFlag && !meterFlagged)
            {
                meterFlagged = true;
                meterFlagReason = validation.MeterFlagReason;
            }
        }

        if (corrections.Count == 0 && !meterFlagged)
        {
            // No corrections needed
            return false;
        }

        // Create a new edit as tempo-bot user
        var tempoBot = new ApplicationUser("tempo-bot", pseudo: true);
        var edit = await Song.Create(song, dms);
        var tags = edit.GetUserTags(tempoBot.UserName);

        foreach (var (danceId, correctedTempo) in corrections)
        {
            var editDr = edit.DanceRatings.FirstOrDefault(d => d.DanceId == danceId);
            if (editDr != null)
            {
                editDr.Tempo = correctedTempo;
            }
        }

        // If every dance now agrees on the same effective tempo, promote it to the
        // song-level tempo too.
        var effectiveTempos = song.DanceRatings
            .Select(dr => corrections.TryGetValue(dr.DanceId, out var corrected)
                ? corrected
                : dr.Tempo ?? song.Tempo)
            .ToList();

        if (effectiveTempos.TrueForAll(t => t.HasValue) &&
            effectiveTempos.Distinct().Count() == 1 && effectiveTempos[0] != song.Tempo)
        {
            edit.Tempo = effectiveTempos[0];
        }

        if (meterFlagged)
        {
            // Add check-accuracy:Tempo tag for manual review
            tags = tags.Add("check-accuracy:Tempo");

            Logger.LogWarning(
                "Flagged {Title} by {Artist} for meter review: {Reason}",
                song.Title, song.Artist, meterFlagReason);
        }

        // Commit changes as tempo-bot
        return await dms.SongIndex.EditSong(
            tempoBot, song, edit,
            [
                new UserTag { Id = string.Empty, Tags = tags }
            ]);
    }

    public async Task<bool> GetSampleData(DanceMusicCoreService dms, Song song)
    {
        var spotify = MusicService.GetService(ServiceType.Spotify);
        var edit = await Song.Create(song, dms);

        ServiceTrack track = null;
        // First try Spotify
        var ids = edit.GetPurchaseIds(spotify);
        var user = await dms.FindUser("batch-s|P");
        foreach (var id in ids)
        {
            track = await GetMusicServiceTrack(id, spotify);
            if (track?.SampleUrl != null)
            {
                break;
            }
        }

        if (track?.SampleUrl == null)
        {
            var itunes = MusicService.GetService(ServiceType.ITunes);
            // If spotify had no sample, try itunes
            ids = edit.GetPurchaseIds(itunes);
            foreach (var id in ids)
            {
                var itunesTrack = await GetMusicServiceTrack(id, itunes);
                if (itunesTrack?.SampleUrl != null)
                {
                    track = itunesTrack;
                    user = await dms.FindUser("batch-i|P");
                    break;
                }
            }
        }

        edit.Sample = track?.SampleUrl ?? @".";
        return await dms.SongIndex.EditSong(user, song, edit);
    }

    // Attaches the ISRCs that a service's track lookups return (Spotify, or iTunes through the
    // Apple Music API) to the album entries carrying those tracks
    public async Task<bool> GetISRCData(DanceMusicCoreService dms, Song song, MusicService service = null)
    {
        service ??= MusicService.GetService(ServiceType.Spotify);
        var user = service.ApplicationUser;
        var edit = await Song.Create(song, dms);
        var changed = false;

        // Seed with ISRCs already stored so we never write the same code twice,
        // even if multiple track ids (re-releases) share the same recording.
        var seenISRCs = new HashSet<string>(
            edit.Albums.SelectMany(
                a => a.GetPurchaseIdentifiers(ServiceType.ISRC, PurchaseType.Song)));

        var found = new List<(AlbumDetails Album, ServiceTrack Track)>();
        foreach (var trackId in song.GetPurchaseIds(service))
        {
            var track = await GetMusicServiceTrack(trackId, service);
            if (string.IsNullOrWhiteSpace(track?.ISRC) || !seenISRCs.Add(track.ISRC))
            {
                continue;
            }

            // Match to the album entry that carries this track ID
            var album = edit.Albums.FirstOrDefault(
                a => a.GetPurchaseIdentifiers(service.Id, PurchaseType.Song)
                      .Contains(trackId));
            if (album != null)
            {
                found.Add((album, track));
            }
        }

        if (found.Count == 0)
        {
            return false;
        }

        var claims = new Dictionary<string, string>();
        foreach (var (_, track) in found)
        {
            _ = claims.TryAdd(IsrcKey(track.ISRC), DescribeTrack(track));
        }

        var held = await dms.SharedIds.CheckIds(song, claims, "ISRC lookup");
        foreach (var (album, track) in found.Where(f => !held.Contains(IsrcKey(f.Track.ISRC))))
        {
            changed |= album.AddPurchaseId(PurchaseType.Song, ServiceType.ISRC, track.ISRC);
        }

        return changed && await dms.SongIndex.EditSong(user, song, edit);
    }

    // Stage 0 of the Apple Music API migration: the ISRC backfill for songs that have an iTunes id
    // but no ISRC. The stored iTunes track ids are Apple Music catalog song ids, so this is an
    // exact lookup, not a search. An id that isn't in the storefront is logged and skipped.
    public async Task<bool> GetAppleISRCData(DanceMusicCoreService dms, Song song)
    {
        var itunes = MusicService.GetService(ServiceType.ITunes);
        var edit = await Song.Create(song, dms);

        var ids = song.GetPurchaseIds(itunes).Where(IsCatalogId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return false;
        }

        var tracks = await LookupAppleMusicSongs(ids);
        var (added, held) = await AttachAppleISRCs(dms, song, edit, tracks);

        // "ISRCs added" says whether a song with a dead id still got an ISRC from another id, so
        // the log alone lists the songs that are left without one
        var missing = ids.Except(tracks.Select(t => t.TrackId)).ToList();
        if (missing.Count > 0)
        {
            Logger.LogInformation(
                "Apple Music has no {Storefront} song for {Ids} ({Title} by {Artist}, {SongId}); ISRCs added: {Added}",
                AppleMusicStorefront, string.Join(",", missing), song.Title, song.Artist, song.SongId, added);
        }

        if (held.Count > 0)
        {
            Logger.LogInformation(
                "Apple Music ISRCs {Isrcs} for {Title} by {Artist} ({SongId}) are already on other songs; see the shared-ids report",
                string.Join(",", held), song.Title, song.Artist, song.SongId);
        }

        return added > 0 && await dms.SongIndex.EditSong(itunes.ApplicationUser, song, edit);
    }

    // Attaches each track's ISRC to the album entry carrying its iTunes id. Returns how many were
    // added, and the ISRCs withheld because another song already holds them.
    private static async Task<(int Added, IList<string> Held)> AttachAppleISRCs(
        DanceMusicCoreService dms, Song song, Song edit, IList<ServiceTrack> tracks)
    {
        var seenISRCs = new HashSet<string>(
            edit.Albums.SelectMany(
                a => a.GetPurchaseIdentifiers(ServiceType.ISRC, PurchaseType.Song)));

        var found = new List<(AlbumDetails Album, ServiceTrack Track)>();
        foreach (var track in tracks.Where(t => !string.IsNullOrWhiteSpace(t.ISRC)))
        {
            if (!seenISRCs.Add(track.ISRC))
            {
                continue;
            }

            var album = edit.Albums.FirstOrDefault(
                a => a.GetPurchaseIdentifiers(ServiceType.ITunes, PurchaseType.Song)
                    .Contains(track.TrackId));
            if (album != null)
            {
                found.Add((album, track));
            }
        }

        if (found.Count == 0)
        {
            return (0, []);
        }

        var claims = new Dictionary<string, string>();
        foreach (var (_, track) in found)
        {
            _ = claims.TryAdd(IsrcKey(track.ISRC), DescribeTrack(track));
        }

        // An ISRC already held by another song is reported as a likely duplicate, not attached
        var held = await dms.SharedIds.CheckIds(song, claims, "Apple Music ISRC lookup");
        var added = found
            .Where(f => !held.Contains(IsrcKey(f.Track.ISRC)))
            .Count(f => f.Album.AddPurchaseId(PurchaseType.Song, ServiceType.ISRC, f.Track.ISRC));
        var withheld = found
            .Where(f => held.Contains(IsrcKey(f.Track.ISRC)))
            .Select(f => f.Track.ISRC)
            .ToList();

        return (added, withheld);
    }

    // Not yet configurable (see the storefront question in the migration plan)
    public const string AppleMusicStorefront = "us";

    // The documented maximum for songs?ids=
    private const int AppleMusicBatchSize = 300;

    private static bool IsCatalogId(string id) => id.Length > 0 && id.All(char.IsAsciiDigit);

    // Looks up catalog songs by id, in batches. Ids that aren't in the storefront are left out of
    // the result, as Apple leaves them out of the response. Virtual so tests needn't call Apple.
    public virtual async Task<IList<ServiceTrack>> LookupAppleMusicSongs(IReadOnlyCollection<string> ids)
    {
        if (!AppleMusicAuthentication.IsConfigured(Configuration))
        {
            throw new AbortBatchException(
                "Apple Music isn't configured (Authentication:AppleMusic:TeamId, KeyId and PrivateKey)");
        }

        var itunes = MusicService.GetService(ServiceType.ITunes);
        var tracks = new List<ServiceTrack>();
        foreach (var chunk in ids.Chunk(AppleMusicBatchSize))
        {
            dynamic results;
            try
            {
                results = await GetMusicServiceResults(
                    ITunesService.BuildAppleMusicSongsRequest(AppleMusicStorefront, chunk), itunes);
            }
            // A key that can't be read, or a token Apple still rejects after the refresh retries,
            // fails the same way for every song; stop instead of failing each one
            catch (MusicServiceRequestException e)
                when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new AbortBatchException(
                    $"Apple Music rejected the developer token ({(int)e.StatusCode}); check {AppleMusicAuthentication.TeamIdKey}, {AppleMusicAuthentication.KeyIdKey} and {AppleMusicAuthentication.PrivateKeyKey}",
                    e);
            }
            // The key couldn't be read (AppleMusicAuthentication.ImportPrivateKey). WebException is
            // also an InvalidOperationException; a network failure stays a per-song error.
            catch (InvalidOperationException e) when (e is not WebException)
            {
                throw new AbortBatchException(e.Message, e);
            }

            if (results?.data == null)
            {
                continue;
            }

            foreach (var song in results.data)
            {
                tracks.Add(ITunesService.ParseAppleMusicSong(song));
            }
        }

        return tracks;
    }

    #endregion

    #region Edit

    // TODO: Handle services other than spotify
    public async Task<PlaylistMetadata> CreatePlaylist(MusicService service, IPrincipal principal,
        string key, string name, string description, IFileProvider fileProvider)
    {
        dynamic obj = new
        {
            name,
            description
        };
        var inputs = JsonConvert.SerializeObject(obj);
        var response = await MusicServiceAction(
            $"https://api.spotify.com/v1/users/{key}/playlists", inputs,
            HttpMethod.Post, service, principal);

        if (response == null)
        {
            return null;
        }

        var image = GetEncodedImage(fileProvider, "/wwwroot/images/icons/color-logo.jpg");
        if (image.Length > MaxSpotifyImageLength)
        {
            Logger.LogWarning(
                "Skipping playlist cover upload: encoded image is {Length} bytes, Spotify's limit is {Max}",
                image.Length, MaxSpotifyImageLength);
        }
        else
        {
            await MusicServiceAction(
                $"https://api.spotify.com/v1/playlists/{response.id}/images",
                image, HttpMethod.Put, service, principal, "image/jpeg");
        }

        return new PlaylistMetadata
        {
            Id = response.id,
            Name = response.name
        };
    }

    // Spotify caps playlist cover uploads at 256 KB of base64-encoded JPEG
    private const int MaxSpotifyImageLength = 256 * 1024;

    // The image is uploaded as-is, so it must already be a JPEG that fits Spotify's limit
    private static string GetEncodedImage(IFileProvider fileProvider, string path)
    {
        var fileInfo = fileProvider.GetFileInfo(path);
        if (!fileInfo.Exists)
        {
            throw new ArgumentException($"Invalid path name: {path}", nameof(path));
        }

        using var stream = fileInfo.CreateReadStream();
        using var m = new MemoryStream();
        stream.CopyTo(m);
        return Convert.ToBase64String(m.ToArray());
    }

    internal const int MaxTracksPerCall = 100;

    // Replaces the playlist's tracks (PUT) by default, or appends them (POST). Spotify takes
    // at most 100 tracks per call, so a replace sends the first 100 with the PUT and appends the
    // rest.
    public async Task<bool> SetPlaylistTracks(MusicService service, IPrincipal principal, string id,
        IEnumerable<string> tracks, HttpMethod method = null)
    {
        foreach (var (body, chunkMethod) in BuildPlaylistTrackCalls(tracks, method ?? HttpMethod.Put))
        {
            var response = await MusicServiceAction(
                $"https://api.spotify.com/v1/playlists/{id}/tracks",
                body, chunkMethod, service, principal);

            if (response == null || response.snapshot_id == null)
            {
                return false;
            }
        }

        return true;
    }

    internal static IEnumerable<(string Body, HttpMethod Method)> BuildPlaylistTrackCalls(
        IEnumerable<string> tracks, HttpMethod method)
    {
        var chunks = tracks.Where(t => t != null)
            .Select(t => $"spotify:track:{t}")
            .Chunk(MaxTracksPerCall)
            .ToList();

        // An empty replace still has to be sent, to clear the playlist
        if (chunks.Count == 0 && method == HttpMethod.Put)
        {
            chunks.Add([]);
        }

        return chunks.Select((uris, i) => (
            JsonConvert.SerializeObject(new { uris }),
            i == 0 ? method : HttpMethod.Post));
    }

    /// <summary>
    /// Adds a single track to a Spotify playlist.
    /// </summary>
    /// <param name="service">The Spotify music service</param>
    /// <param name="principal">The user principal with Spotify OAuth</param>
    /// <param name="playlistId">The Spotify playlist ID</param>
    /// <param name="trackId">The Spotify track ID to add</param>
    /// <returns>The playlist snapshot ID if successful, null otherwise</returns>
    public async Task<string> AddTrackToPlaylist(MusicService service, IPrincipal principal,
        string playlistId, string trackId)
    {
        if (service.Id != ServiceType.Spotify)
        {
            throw new ArgumentOutOfRangeException(
                nameof(service),
                "AddTrackToPlaylist currently only supports Spotify");
        }

        var response = await MusicServiceAction(
            $"https://api.spotify.com/v1/playlists/{playlistId}/tracks",
            $"{{\"uris\":[\"spotify:track:{trackId}\"]}}",
            HttpMethod.Post, service, principal);

        return response?.snapshot_id?.ToString();
    }

    #endregion

    #region Utilities

    private static IList<ServiceTrack> FilterKaraoke(IList<ServiceTrack> list)
    {
        return [.. list.Where(track => !ContainsKaraoke(track.Name) && !ContainsKaraoke(track.Album))];
    }

    private static bool ContainsKaraoke(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var exclude = new[] { "karaoke", "in the style of", "a tribute to" };
        return exclude.Any(
            s =>
                name.Contains(s, StringComparison.InvariantCultureIgnoreCase));
    }

    private async Task<IList<ServiceTrack>> DoFindMusicServiceSong(MusicService service,
        string title = null, string artist = null)
    {
        var tracks = await FindMSSongGeneral(service, title, artist);

        if (tracks == null)
        {
            return null;
        }

        ComputeTrackPurchaseInfo(service, tracks);

        return tracks;
    }

    private void ComputeTrackPurchaseInfo(MusicService service,
        IEnumerable<ServiceTrack> tracks)
    {
        foreach (var track in tracks)
        {
            track.AlbumLink = service.GetPurchaseLink(
                PurchaseType.Album, track.CollectionId,
                track.TrackId);
            track.SongLink = service.GetPurchaseLink(
                PurchaseType.Song, track.CollectionId,
                track.TrackId);
            track.PurchaseInfo =
                AlbumDetails.BuildPurchaseInfo(service.Id, track.CollectionId, track.TrackId);
        }
    }

    // ReSharper disable once InconsistentNaming
    private async Task<IList<ServiceTrack>> FindMSSongGeneral(MusicService service, string title = null,
        string artist = null)
    {
        try
        {
            var results =
              await GetMusicServiceResults(service.BuildSearchRequest(artist, title), service);
            return await service.ParseSearchResults(
                results,
                (Func<string, Task<dynamic>>)(req => GetMusicServiceResults(req, service)), null);
        }
        catch (AbortBatchException)
        {
            throw;
        }
        catch (Exception e)
        {
            Logger.LogError(e,
                $"Hard failure searching for {title} by {artist} on {service.Name}: {e.Message}");
            return [];
        }
    }

    private static int GetRateInfo(HttpResponseHeaders headers, string type)
    {
        if (!headers.TryGetValues(type, out var values))
        {
            return -1;
        }

        return int.TryParse(values.First(), out var info) ? info : -1;
    }

    // appleThrottleRetries: how many Apple Music 429s to wait out (ThrottleDelay each) before
    // throwing AppleMusicThrottledException. Batches wait; a single lookup falls back instead.
    private async Task<dynamic> GetMusicServiceResults(string request,
        MusicService service,
        IPrincipal principal = null,
        int appleThrottleRetries = AppleMusicThrottleRetries)
    {
        // ServiceType.ITunes covers two APIs: the legacy iTunes Search/Lookup API (no auth, the
        // 403 pause) and the Apple Music API (developer token, 429s)
        var appleMusic = service?.Id == ServiceType.ITunes &&
            Uri.TryCreate(request, UriKind.Absolute, out var parsed) &&
            AppleMusicAuthentication.IsAppleMusicRequest(parsed);

        if (!appleMusic && CheckPaused(service))
        {
            return null;
        }

        var authRetries = 2;
        var appleAttempts = appleThrottleRetries + 1;
        while (true)
        {
            string responseString = null;

            if (request == null)
            {
                return null;
            }

            Uri requestUri;
            try
            {
                requestUri = new Uri(request);
            }
            catch (UriFormatException ex)
            {
                Logger.LogWarning(ex, "Invalid URI format for request: {Request}", request);
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
            req.Headers.Add("Accept", "application/json");
            string auth = null;
            if (service != null && (service.Id != ServiceType.ITunes || appleMusic))
            {
                auth = await ServiceAuthorization(service, principal);
            }

            if (auth != null)
            {
                req.Headers.Add("Authorization", auth);
            }

            // HttpClient reports an error status as a response, never as a WebException carrying
            // one, so the 429, 401 and 403 handling all lives in these branches
            {
                using var response = await Http.SendAsync(req);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var remaining = GetRateInfo(response.Headers, "X-RateLimit-Remaining");

                    responseString = await response.Content.ReadAsStringAsync();

                    if (remaining is > 0 and < 20)
                    {
                        Trace.WriteLineIf(
                            TraceLevels.General.TraceInfo,
                            $"Excedeed EchoNest Limits: Pre-emptive {remaining} - used = {GetRateInfo(response.Headers, "X-RateLimit-Used")} - limit = {GetRateInfo(response.Headers, "X-RateLimit-Limit")}");
                        await Task.Delay(3 * 1000);
                    }
                }
                else if ((int)response.StatusCode == 429 /*HttpStatusCode.TooManyRequests*/)
                {
                    // Wait algorithm failed, pause for 15 seconds
                    if (appleMusic)
                    {
                        // Apple doesn't publish its limit; these show what it is in practice
                        AppleMusic429s += 1;
                        if (appleThrottleRetries-- <= 0)
                        {
                            // A long throttle or a hard quota; stop rather than retry forever
                            throw new AppleMusicThrottledException(
                                $"Apple Music returned 429 {appleAttempts} times in a row for {requestUri.GetLeftPart(UriPartial.Path)}");
                        }

                        Logger.LogWarning(
                            "Apple Music returned 429 after {Calls} calls ({Count} so far); waiting 15s",
                            AppleMusicCalls, AppleMusic429s);
                    }

                    Trace.WriteLineIf(
                        TraceLevels.General.TraceInfo,
                        "Exceeded EchoNest Limits: Caught");
                    await Task.Delay(ThrottleDelay);
                    continue;
                }
                else if (response.StatusCode == HttpStatusCode.Unauthorized && authRetries-- > 0)
                {
                    // The data API rejected a token we believed was still valid (e.g. Spotify
                    // returning "access token expired" before our locally-tracked expiry, or
                    // under burst-traffic conditions). Force a refresh and retry rather than
                    // rethrowing - otherwise every remaining item in a long-running batch would
                    // keep sending the same dead token until the internal expiry Timer happens
                    // to fire.
                    Logger.LogWarning(
                        "{Service} rejected access token as expired/invalid ({Reason}); forcing refresh and retrying",
                        service?.Id, response.ReasonPhrase);
                    if (service != null)
                    {
                        await AdmAuthentication.InvalidateServiceAuthorization(
                            Configuration, service.Id, principal);
                    }

                    continue;
                }
                else if (response.StatusCode == HttpStatusCode.Forbidden &&
                    service?.Id == ServiceType.ITunes && !appleMusic)
                {
                    // The legacy iTunes API answers 403 when its ~20 calls a minute are used up.
                    // Pause it for 15 minutes (CheckPaused) rather than retrying: it was once
                    // retried every 60s up to 5 times, which would hold a lookup someone is
                    // waiting on for 5 minutes. Apple Music lookups aren't paused.
                    _pauseITunes = DateTime.Now;
                    var message = $"Exceeded iTunes limits @{_pauseITunes}: pausing iTunes for 15 minutes ({requestUri.GetLeftPart(UriPartial.Path)})";
                    Logger.LogWarning("{Message}", message);
                    throw new AbortBatchException(message);
                }

                if (responseString == null)
                {
                    // The reason phrase alone ("Not Found") doesn't say which call failed or why;
                    // the service's error body usually does.
                    var body = await response.Content.ReadAsStringAsync();
                    Logger.LogWarning(
                        "{Service} request {Uri} failed with {StatusCode}: {Body}",
                        service?.Id, requestUri, (int)response.StatusCode,
                        body.Length > 1000 ? body[..1000] : body);
                    throw new MusicServiceRequestException(response.StatusCode, response.ReasonPhrase);
                }
            }

            if (service != null)
            {
                responseString = service.PreprocessResponse(responseString);
                if (appleMusic)
                {
                    AppleMusicCalls += 1;
                }
                else if (service.Id == ServiceType.ITunes)
                {
                    iTunesCalls += 1;
                }
                else if (service.Id == ServiceType.Spotify)
                {
                    spotifyCalls += 1;
                }
            }

            return JsonConvert.DeserializeObject(responseString);
        }
    }

    private static bool CheckPaused(MusicService service)
    {
        if (service.Id != ServiceType.ITunes)
        {
            // Only pausing itunes for now
            return false;
        }

        if (_pauseITunes == DateTime.MinValue)
        {
            // iTunes is paused when this value is set to DateTime.Now
            return false;
        }

        if (PauseExpired)
        {
            // We've been paused for at least 15 minutes, unpause
            _pauseITunes = DateTime.MinValue;
            return false;
        }

        Skipped += 1;
        return true;
    }

    public static bool Paused => _pauseITunes != DateTime.MinValue && !PauseExpired;

    public static int iTunesCalls { get; private set; }

    public static int spotifyCalls { get; private set; }

    public static int AppleMusicCalls { get; private set; }

    public static int AppleMusic429s { get; private set; }

    // Consecutive 429s for one Apple Music request before the batch stops: 8 waits of 15s is two
    // minutes. The full backfill saw 14 429s in about 3,800 calls, each cleared by a single wait.
    private const int AppleMusicThrottleRetries = 8;

    private static bool PauseExpired => _pauseITunes.AddMinutes(15) < DateTime.Now;

    internal static void ResumeITunes() => _pauseITunes = DateTime.MinValue;
    private static DateTime _pauseITunes = DateTime.MinValue;

    public static int Skipped { get; private set; }

    // TODO Handle services other than spotify.
    // This method requires a valid principal
    private async Task<dynamic> MusicServiceAction(string request, string input, HttpMethod method,
        MusicService service, IPrincipal principal, string contentType = "application/json")
    {
        string responseString = null;

        if (request == null)
        {
            return null;
        }

        using var req = new HttpRequestMessage(method, request);
        req.Headers.Add("Accept", "application/json");
        if (!string.IsNullOrEmpty(input))
        {
            req.Content = new StringContent(input, Encoding.UTF8, contentType);
        }

        req.Headers.Add(
            "Authorization",
            await AdmAuthentication.GetServiceAuthorization(Configuration, service.Id, principal));

        try
        {
            using var response = await Http.SendAsync(req);

            if (response.IsSuccessStatusCode)
            {
                responseString = await response.Content.ReadAsStringAsync();
            }

            if (responseString == null)
            {
                throw new WebException(response.ReasonPhrase);
            }
        }
        catch (WebException we)
        {
            Logger.LogError(we, $"Unable to perform {request} on {input}");
            return null;
        }

        return JsonConvert.DeserializeObject(responseString);
    }


    private async Task<dynamic> NextMusicServiceResults(dynamic last, MusicService service,
        IPrincipal principal = null)
    {
        var request = service.GetNextRequest(last);
        return request == null ? null : await GetMusicServiceResults(request, service, principal);
    }

    #endregion
}
