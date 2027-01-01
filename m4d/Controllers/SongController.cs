using AutoMapper;

using Azure.Search.Documents;
using Azure.Search.Documents.Models;

using DanceLibrary;

using m4d.Configuration;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;
using Microsoft.Net.Http.Headers;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace m4d.Controllers;

public class SongController : ContentController
{
    private static readonly HttpClient HttpClient = new();
    private readonly SpotifyAuthService _spotifyAuthService;

    /// <summary>
    /// Below this many songs an artist page is too thin to be worth a search engine's index. See
    /// architecture/songs/individual-artists.md §9.3: about 27,000 of the ~32,500 individual
    /// artists have fewer than five songs.
    /// </summary>
    private const int MinimumSongsToIndexArtist = 5;

    // A post-filtered search that matched too many songs to test: say how to narrow it
    private ViewResult SearchTooBroad(FilteredSearchTooLargeException ex)
    {
        ViewBag.Title = "Search too broad";
        ViewBag.Message = ex.Message;
        return View("Info");
    }

    // A search saved or shared by a later release that has been rolled back (SongFilter.IsNewerVersion)
    private ViewResult NewerSearch()
    {
        UseVue = UseVue.No;
        Response.StatusCode = StatusCodes.Status400BadRequest;
        ViewBag.Title = "Search not available";
        ViewBag.Message = "This search was made with a newer version of music4dance and can't be shown " +
            "right now. Please try it again later, or start with a " +
            "<a href='/song/advancedsearchform'>new search</a>. If you saved it, it's still in your searches.";
        return View("Info");
    }

    // The shared cache of post-filtered search lists; null without a service provider (tests),
    // where SongSearch keeps its own
    private FilteredSearchService FilteredSearch =>
        HttpContext?.RequestServices?.GetService<FilteredSearchService>();

    public SongController(
        DanceMusicContext context, UserManager<ApplicationUser> userManager,
        ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
        IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
        IFeatureManagerSnapshot featureManager, ILogger<SongController> logger, LinkGenerator linkGenerator, IMapper mapper,
        SpotifyAuthService spotifyAuthService,
        ServiceHealthManager serviceHealth) :
        base(context, userManager, searchService, danceStatsManager, configuration,
            fileProvider, backroundTaskQueue, featureManager, logger, linkGenerator, mapper, serviceHealth)
    {
        _spotifyAuthService = spotifyAuthService ?? throw new ArgumentNullException(nameof(spotifyAuthService));
        UseVue = UseVue.V3;
        HelpPage = "song-list";
    }

    #region Commands

    [AllowAnonymous]
    public async Task<ActionResult> Search(string searchString, string dances)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        return await AzureSearch(searchString, 0, dances);
    }

    [AllowAnonymous]
    public async Task<ActionResult> NewMusic(string type = null, int? page = null)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        Filter.Action = "newmusic";
        if (type != null)
        {
            Filter.SortOrder = type;
        }

        if (string.IsNullOrWhiteSpace(Filter.SortOrder))
        {
            Filter.SortOrder = "Created";
        }

        if (page != null)
        {
            Filter.Page = page;
        }

        return await DoAzureSearch();
    }

    // TODO: Make this a permanent redirect once I'm convinced it's stable
    [AllowAnonymous]
    public ActionResult HolidayMusic(string occassion = "holiday", string dance = null, int page = 1)
        => RedirectToActionPermanent("Index", "CustomSearch", new { name = occassion, dance, page, filter = Filter });

    [AllowAnonymous]
    public async Task<ActionResult> AzureSearch(string searchString, int page = 1, string dances = null)
    {
        if (string.IsNullOrWhiteSpace(dances))
        {
            dances = null;
        }

        if (dances != null &&
            !string.Equals(dances, Filter.Dances, StringComparison.OrdinalIgnoreCase))
        {
            Filter.Dances = dances;
            Filter.Page = 1;

            // DoAzureSearch rejects an unknown dance too, but the Dances count below parses the
            // query first, and a malformed value (`?dances='`) throws there, giving a 500.
            if (!Filter.DanceQuery.IsValid)
            {
                return BadRequest("Unknown dance in filter");
            }

            if (string.IsNullOrWhiteSpace(Filter.SortOrder) && Filter.DanceQuery.Dances.Count() == 1)
            {
                Filter.SortOrder = "Dances";
            }
        }

        if (searchString != null)
        {
            Filter.SearchString = searchString;
        }

        if (page != 0)
        {
            Filter.Page = page;
        }

        Filter.Purchase = null;
        Filter.TempoMin = null;
        Filter.TempoMax = null;

        return await DoAzureSearch();
    }

    /// <summary>
    /// Spotify ids are base62 (22 characters today). Anything else, such as the injection
    /// probes crawlers send on ?id=, went on to the Spotify lookup and got a 500, so reject it first.
    /// </summary>
    public static bool IsSpotifyId(string id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(char.IsAsciiLetterOrDigit);

    [AllowAnonymous]
    public async Task<ActionResult> Playlist(string id, string type = "playlist")
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return ReturnError(HttpStatusCode.NotFound, "Playlist id is empty.");
        }

        if (!IsSpotifyId(id))
        {
            return ReturnError(HttpStatusCode.NotFound, "That isn't a Spotify playlist or album id.");
        }

        var isAlbum = string.Equals(type, "album", StringComparison.OrdinalIgnoreCase);
        var kind = isAlbum ? "album" : "playlist";

        var canAddSongs = Identity.IsAuthenticated;
        var matchLimit = MatchLimitForSubscription(await GetSubscriptionLevel());

        var spotify = MusicService.GetService(ServiceType.Spotify);

        // Matching costs an Azure Search round-trip sized to the number of tracks in the
        // filter, so only fetch as many playlist/album tracks (in order) as this viewer's
        // subscription tier will actually display, rather than paging through a large
        // playlist just to discard everything past matchLimit.
        GenericPlaylist playlist;
        try
        {
            playlist = await MusicServiceManager.LookupPlaylist(
                    spotify, $"/{kind}/{id}", maxTracks: matchLimit);
        }
        catch (PlaylistNotFoundException)
        {
            // Spotify answered 404: the playlist was deleted, made private, or is one of the
            // Spotify-owned editorial playlists the Web API no longer serves. Old links to
            // these (from the blog, for one) gave a 500.
            playlist = null;
        }

        if (playlist == null)
        {
            return ReturnError(HttpStatusCode.NotFound,
                $"{(isAlbum ? "Album" : "Playlist")} {id} doesn't exist or is empty.");
        }

        var candidateTracks = playlist.Tracks.Take(matchLimit).ToList();

        try
        {
            // An empty playlist has no tracks to build an OData filter from, so skip the
            // search entirely rather than sending Azure a degenerate "match nothing" query.
            var results = candidateTracks.Count == 0
                ? new SearchResults("", 0, 0, 1, matchLimit, [], new Dictionary<string, IList<FacetResult>>())
                : await SongIndex.Search(
                    null,
                    new SearchOptions
                    {
                        QueryType = SearchQueryType.Full,
                        SearchMode = SearchMode.All,
                        Filter =
                            $"ServiceIds/any(id: search.in(id, '{string.Join(',', candidateTracks.Select(t => $"S:{t.TrackId}"))}'))",
                        Size = matchLimit,
                        IncludeTotalCount = true,
                    },
                    CruftFilter.NoCruft);
            // Sort songs based on their order in the playlist using Spotify purchase IDs,
            // tracking which playlist track (if any) each song matched so we can report
            // the leftover, catalog-unmatched tracks below.

            var trackOrder = candidateTracks
                .Select((t, i) => new { t.TrackId, Index = i })
                .GroupBy(x => x.TrackId)
                .ToDictionary(g => g.Key, g => g.First().Index);

            var sorted = results.Songs
                .Select(song =>
                {
                    var matchedIds = song.GetPurchaseIds(spotify).Where(trackOrder.ContainsKey).ToList();
                    var index = matchedIds.Count > 0 ? matchedIds.Min(id => trackOrder[id]) : int.MaxValue;
                    return (song, matchedIds, index);
                })
                .OrderBy(x => x.index)
                .ToList();

            var matchedTrackIds = sorted
                .SelectMany(x => x.matchedIds)
                .ToHashSet();

            // Fall back to ISRC for tracks the direct Spotify-id search missed — Spotify
            // periodically reissues track ids for the same recording (see FindSongByISRC), so a
            // ServiceIds miss on the Spotify id doesn't necessarily mean the song isn't already
            // catalogued. Batched the same way as the id search above, and bounded by the same
            // subscription-tier-limited candidateTracks list, so this adds one extra Azure Search
            // round-trip per playlist view rather than one per unmatched track.
            var isrcCandidates = candidateTracks
                .Where(t => !matchedTrackIds.Contains(t.TrackId) && !string.IsNullOrWhiteSpace(t.ISRC))
                .ToList();

            if (isrcCandidates.Count > 0)
            {
                var isrcService = MusicService.GetService(ServiceType.ISRC);
                var tracksByIsrc = isrcCandidates
                    .GroupBy(t => isrcService.NormalizeId(t.ISRC))
                    .ToDictionary(g => g.Key, g => g.ToList());

                var isrcResults = await SongIndex.Search(
                    null,
                    new SearchOptions
                    {
                        QueryType = SearchQueryType.Full,
                        SearchMode = SearchMode.All,
                        Filter =
                            $"ServiceIds/any(id: search.in(id, '{string.Join(',', tracksByIsrc.Keys.Select(isrc => $"R:{isrc}"))}'))",
                        Size = tracksByIsrc.Count,
                    },
                    CruftFilter.NoCruft);

                var songsAlreadyShown = sorted.Select(x => x.song.SongId).ToHashSet();

                foreach (var song in isrcResults.Songs)
                {
                    // A track already attached to another song holding the same ISRC (a
                    // duplicate pair that's in the shared-id review queue) stays there
                    var tracksToAttach = song.GetPurchaseIds(isrcService)
                        .Where(tracksByIsrc.ContainsKey)
                        .SelectMany(isrc => tracksByIsrc[isrc])
                        .Where(t => !matchedTrackIds.Contains(t.TrackId))
                        .ToList();

                    if (tracksToAttach.Count == 0)
                    {
                        continue;
                    }

                    // Attach the id(s) regardless of whether the song is already shown below —
                    // a song can already be in `sorted` via a different playlist track that
                    // shares this ISRC, in which case we still want the new id recorded, just
                    // not a second row for the same song.
                    await MusicServiceManager.AttachTracksToSong(Database, song, tracksToAttach);

                    var newIds = tracksToAttach.Select(t => t.TrackId).ToList();
                    if (songsAlreadyShown.Add(song.SongId))
                    {
                        sorted.Add((song, newIds, newIds.Min(trackId => trackOrder[trackId])));
                    }

                    foreach (var trackId in newIds)
                    {
                        _ = matchedTrackIds.Add(trackId);
                    }
                }

                sorted = [.. sorted.OrderBy(x => x.index)];
            }

            var unmatched = canAddSongs
                ? candidateTracks
                    .Where(t => !matchedTrackIds.Contains(t.TrackId))
                    .Select(t => new UnmatchedTrack { Title = t.Name, Artist = t.Artist, TrackId = t.TrackId })
                    .ToList()
                : [];

            var model = new PlaylistViewerModel
            {
                Id = id,
                IsAlbum = isAlbum,
                Histories = await AnonymizeSongs(sorted.Select(x => x.song).ToList()),
                Name = playlist.Name,
                Description = playlist.Description,
                OwnerId = playlist.OwnerId,
                OwnerName = playlist.OwnerName,
                TotalCount = playlist.TotalCount,
                CheckedCount = candidateTracks.Count,
                MatchedCount = matchedTrackIds.Count,
                CanAddSongs = canAddSongs,
                Unmatched = unmatched
            };

            return Vue3($"{playlist.Name} music4dance",
                $"The songs from {playlist.Name} mapped to partner dances.",
                "playlist-viewer", model, danceEnvironment: true);
        }
        catch (RedirectException ex)
        {
            return HandleRedirect(ex);
        }
    }

    /// <summary>
    /// Caps how many catalog-matched playlist songs are shown, as a subscription upsell:
    /// anonymous and signed-in non-subscribers see the same small preview as a guest;
    /// only paid tiers unlock progressively larger views.
    /// </summary>
    private static int MatchLimitForSubscription(SubscriptionLevel level) => level switch
    {
        SubscriptionLevel.Basic => 25,
        SubscriptionLevel.Bronze => 100,
        SubscriptionLevel.Silver => 250,
        SubscriptionLevel.Gold => 500,
        _ => 10,
    };

    // TODO: Consider abstracting this (and maybe format) out into a builder/computer
    private async Task<ActionResult> DoAzureSearch()
    {
        if (Filter.IsNewerVersion)
        {
            return NewerSearch();
        }

        // Crawlers send filters naming dances that don't exist (e.g. "4387", "DanceTags");
        // parsing those throws deep in the search or the BotFilter view, turning into a 500.
        if (!Filter.DanceQuery.IsValid)
        {
            return BadRequest("Unknown dance in filter");
        }

        HelpPage = Filter.IsSimple ? "song-list" : "advanced-search";

        // Check if search service is available
        if (!IsSearchAvailable())
        {
            Logger.LogWarning("Song search requested but SearchService is unavailable");
            return await FormatSongList(Array.Empty<Song>(), 0, 0); // Empty list with notice
        }

        try
        {
            var userAgent = Request.Headers[HeaderNames.UserAgent].ToString();
            if (!Filter.IsEmptyBot && SpiderManager.CheckAnySpiders(userAgent, Configuration))
            {
                // The stub for a search permutation has nothing worth indexing, but its links
                // (back to /song) are worth following. Custom searches keep their stub indexable.
                ViewData["Robots"] = "noindex, follow";
                throw new RedirectException("BotFilter", Filter);
            }

            // Crawlers the BotFilter lists miss (Meta's AI crawlers) still get the real page,
            // but their searches aren't logged (signed-in users' always are; see LogSearch)
            var results = await new SongSearch(Filter, UserName, IsPremium(), SongIndex, UserManager, TaskQueue, ServiceHealth,
                isAdmin: User.IsInRole(DanceMusicCoreService.SiteAdminRole), filteredSearch: FilteredSearch,
                read: await ReadCapabilities(),
                isCrawler: SpiderManager.IsCrawler(userAgent, Configuration)).Search();
            return await FormatResults(results);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return await FormatSongList(Array.Empty<Song>(), 0, 0); // Empty list with notice
        }
        catch (FilteredSearchTooLargeException ex)
        {
            return SearchTooBroad(ex);
        }
        catch (RedirectException ex)
        {
            return HandleRedirect(ex);
        }
    }

    private async Task<ActionResult> FormatResults(SearchResults results)
    {
        return await FormatSongList([.. results.Songs], (int)results.TotalCount, (int)results.RawCount);
    }

    private Task<List<SongHistory>> AnonymizeSongs(IReadOnlyCollection<Song> songs)
    {
        return ForListViewer(songs.Select(s => s.GetHistory(Mapper)));
    }

    private async Task<ActionResult> FormatSongList(IReadOnlyCollection<Song> songs,
        int? totalSongs = null, int? rawCount = null, List<string> hiddenColumns = null)
    {

        var user = UserName;
        if (user != null)
        {
            _ = Filter.Anonymize(user);
        }

        var histories = await AnonymizeSongs(songs);

        if (User.IsInRole(DanceMusicCoreService.SiteAdminRole))
        {
            ViewData["SearchRequestDiagnostics"] = await BuildSearchRequestDiagnostics();
        }

        var searchTitle = string.IsNullOrWhiteSpace(Filter.ShortDescription)
            ? "music4dance: Songs for Dancing"
            : $"music4dance: {Filter.ShortDescription}";

        return UseVue switch
        {
            UseVue.V3 => Vue3(searchTitle,
                                $"music4dance catalog: {Filter.Description}", Filter.VueName,
                                new SongListModel
                                {
                                    Histories = histories,
                                    Filter = Mapper.Map<SongFilterSparse>(Filter),
                                    Count = totalSongs ?? songs.Count,
                                    RawCount = rawCount ?? totalSongs ?? songs.Count,
                                    HiddenColumns = hiddenColumns
                                },
                                danceEnvironment: true),
            _ => throw new Exception("Unknown UseVue value"),
        };
    }

    private async Task<SearchRequestDiagnosticsModel> BuildSearchRequestDiagnostics()
    {
        // Shows what goes to Azure; a predicate the search applies isn't in it
        var options = await AzureParmsFromFilter(Filter, read: await ReadCapabilities(), appliesPredicate: true);
        options = SongIndex.AddCruftInfo(options, Filter.CruftFilter);

        return new SearchRequestDiagnosticsModel
        {
            SearchText = Filter.SearchString,
            QueryType = options.QueryType.ToString(),
            SearchMode = options.SearchMode.ToString(),
            Filter = options.Filter,
            OrderBy = options.OrderBy?.ToList() ?? [],
            Skip = options.Skip,
            Size = options.Size,
            IncludeTotalCount = options.IncludeTotalCount ?? false,
            CruftFilter = Filter.CruftFilter.ToString(),
        };
    }


    //
    // GET: /Song/RawSearchForm
    [AllowAnonymous]
    public ActionResult RawSearchForm()
    {
        HelpPage = "advanced-search";

        // RawSearchForm is a plain Razor form, not a Vue page - render it through the
        // standard bs5 layout (header/nav/footer/Bootstrap) instead of the bare Vue layout.
        UseVue = UseVue.No;
        ViewBag.AzureIndexInfo = Database.SongIndex.BuildIndex();
        return View(new RawSearch(Filter is { IsRaw: true } ? Filter : null));
    }

    //
    // GET: /Song/RawSearch
    [AllowAnonymous]
    public async Task<ActionResult> RawSearch(
        [Bind(
            "SearchText,ODataFilter,SortFields,SearchFields,Description,IsLucene,ExcludePublishers,ExcludeDances,ExcludeUnconfirmedDances")]
        RawSearch rawSearch)
    {
        HelpPage = "advanced-search";

        Filter = Database.SearchService.GetSongFilter(rawSearch);
        ViewBag.AzureIndexInfo = Database.SongIndex.BuildIndex();
        if (!ModelState.IsValid)
        {
            // Redisplaying the (plain Razor) form - see RawSearchForm for why UseVue is forced off.
            UseVue = UseVue.No;
            return View("RawSearchForm", rawSearch);
        }

        return await DoAzureSearch();
    }

    //
    // GET: /Song/AdvancedSearchForm
    [AllowAnonymous]
    public ActionResult AdvancedSearchForm()
    {
        if (Filter.IsNewerVersion)
        {
            return NewerSearch();
        }

        // The page description renders the filter, and an unknown dance (`dances=OOX`) throws there
        if (!Filter.DanceQuery.IsValid)
        {
            return BadRequest("Unknown dance in filter");
        }

        return Vue3(
            "Advanced Search",
            $"music4dance advanced song search form: {Filter.Description}",
            "advanced-search", helpPage: "advanced-search",
            danceEnvironment: true, tagEnvironment: true);
    }

    [AllowAnonymous]
    public async Task<ActionResult> FilterSearch(int? page = null)
    {
        if (page.HasValue)
        {
            Filter.Page = page;
        }

        return await DoAzureSearch();
    }

    // Get: /Song/AdvancedSearch
    [AllowAnonymous]
    public async Task<ActionResult> AdvancedSearch(string searchString = null,
        string dances = null,
        string tags = null, ICollection<string> services = null, decimal? tempoMin = null,
        decimal? tempoMax = null, string user = null, string sortOrder = null,
        string sortDirection = null, ICollection<int> bonusContent = null)
    {
        if (!Filter.IsAdvanced)
        {
            Filter.Action = Filter.IsAzure ? "azure+advanced" : "Advanced";
        }

        if (string.IsNullOrWhiteSpace(searchString))
        {
            searchString = null;
        }

        if (!string.Equals(searchString, Filter.SearchString))
        {
            Filter.SearchString = searchString;
            Filter.Page = 1;
        }

        if (string.IsNullOrWhiteSpace(dances))
        {
            dances = null;
        }

        if (!string.Equals(dances, Filter.Dances, StringComparison.OrdinalIgnoreCase))
        {
            Filter.Dances = dances;
            Filter.Page = 1;
        }

        if (string.IsNullOrWhiteSpace(tags))
        {
            tags = null;
        }

        if (!string.Equals(tags, Filter.Tags, StringComparison.OrdinalIgnoreCase))
        {
            Filter.Tags = tags;
            Filter.Page = 1;
        }

        if (string.IsNullOrWhiteSpace(user))
        {
            user = null;
        }

        if (!string.Equals(user, Filter.User, StringComparison.OrdinalIgnoreCase))
        {
            Filter.User = user;
            Filter.Page = 1;
        }

        if (string.IsNullOrWhiteSpace(sortOrder) || string.Equals(
            sortOrder, "Closest Match",
            StringComparison.OrdinalIgnoreCase))
        {
            sortOrder = null;
        }
        else if (string.Equals(sortDirection, "Descending", StringComparison.OrdinalIgnoreCase))
        {
            sortOrder += "_desc";
        }

        if (!string.Equals(sortOrder, Filter.SortOrder, StringComparison.OrdinalIgnoreCase))
        {
            Filter.SortOrder = sortOrder;
            Filter.Page = 1;
        }

        var purchase = string.Empty;
        if (services != null)
        {
            purchase = string.Concat(services);
        }

        if (Filter.Purchase != purchase)
        {
            Filter.Purchase = purchase;
            Filter.Page = 1;
        }

        if (Filter.TempoMin != tempoMin || Filter.TempoMax != tempoMax)
        {
            Filter.TempoMin = tempoMin;
            Filter.TempoMax = tempoMax;
            Filter.Page = 1;
        }

        int? level = null;
        if (bonusContent != null)
        {
            level = 0;
            foreach (var x in bonusContent)
            {
                level |= x;
            }
        }

        if (Filter.Level != level)
        {
            Filter.Level = level;
            Filter.Page = 1;
        }

        return await DoAzureSearch();
    }


    [AllowAnonymous]
    public async Task<ActionResult> Sort(string sortOrder)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        Filter.SortOrder = new SongSort(sortOrder, Filter.TextSearch).ToString();

        return await DoAzureSearch();
    }

    [AllowAnonymous]
    public async Task<ActionResult> FilterUser(string user)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        Filter.User = string.IsNullOrWhiteSpace(user) ? null : user;
        return await DoAzureSearch();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]

    public async Task<ActionResult> List(IFormFile fileUpload)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        var ids = UploadFile(fileUpload);

        var results = await SongIndex.List(ids);
        return await FormatResults(results);
    }

    [AllowAnonymous]
    public async Task<ActionResult> FilterService(ICollection<string> services)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        var purchase = string.Empty;
        if (services != null)
        {
            purchase = string.Concat(services);
        }

        if (Filter.Purchase == purchase)
        {
            return await DoAzureSearch();
        }

        Filter.Purchase = purchase;
        Filter.Page = 1;
        return await DoAzureSearch();
    }

    [AllowAnonymous]
    public async Task<ActionResult> FilterTempo(decimal? tempoMin, decimal? tempoMax)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        if (Filter.TempoMin == tempoMin && Filter.TempoMax == tempoMax)
        {
            return await DoAzureSearch();
        }

        Filter.TempoMin = tempoMin;
        Filter.TempoMax = tempoMax;
        Filter.Page = 1;

        return await DoAzureSearch();
    }

    //
    // GET: /Index/
    [AllowAnonymous]
    public async Task<ActionResult> Index(string id = null, int? page = null,
        string purchase = null)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        if (id != null && Dances.Instance.DanceFromId(id) != null)
        {
            Filter.Dances = id.ToUpper();
        }

        if (page.HasValue)
        {
            Filter.Page = page;
        }

        if (Identity.IsAuthenticated && Filter.IsEmpty)
        {
            Filter.User = new UserQuery(UserName, false, false).Query;
        }

        if (!string.IsNullOrWhiteSpace(purchase))
        {
            Filter.Purchase = purchase;
        }

        return await DoAzureSearch();
    }

    //
    // GET: /AdvancedIndex/
    // TODO: Figure out if this ever gets called
    [AllowAnonymous]
    public async Task<ActionResult> Advanced(int? page, string purchase)
    {
        return await Index(null, page, purchase);
    }

    [AllowAnonymous]
    public async Task<ActionResult> Tags(string tags)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        Filter.Tags = null;
        Filter.Page = null;

        if (string.IsNullOrWhiteSpace(tags))
        {
            return await DoAzureSearch();
        }

        var list = new m4dModels.TagList(tags).AddMissingQualifier('+');
        Filter.Tags = list.ToString();

        BuildEnvironment(tagDatabase: true);
        return await DoAzureSearch();
    }

    [AllowAnonymous]
    public async Task<ActionResult> AddTags(string tags)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        var add = new m4dModels.TagList(tags);
        var old = new m4dModels.TagList(Filter.Tags);

        // First remove any tags from the old list
        old = old.Subtract(add);
        var ret = old.Add(add.AddMissingQualifier('+'));
        Filter.Tags = ret.ToString();
        Filter.Page = null;

        return await DoAzureSearch();
    }

    [AllowAnonymous]
    public async Task<ActionResult> RemoveTags(string tags)
    {
        if (!IsSearchAvailable())
        {
            return await FormatSongList(Array.Empty<Song>(), 0, 0);
        }

        var sub = new m4dModels.TagList(tags);
        var old = new m4dModels.TagList(Filter.Tags);
        var ret = old.Subtract(sub);
        Filter.Tags = ret.ToString();
        Filter.Page = null;

        return await DoAzureSearch();
    }

    //
    // GET: /Song/Details/5

    [AllowAnonymous]
    public async Task<ActionResult> Details(Guid? id = null)
    {
        var spider = CheckSpiders();
        if (spider != null)
        {
            return spider;
        }

        // Check if search service is available
        if (!IsSearchAvailable())
        {
            Logger.LogWarning("Song details requested but SearchService is unavailable");
            return Vue3("Song Details Unavailable", "Song details are temporarily unavailable", "song",
                new SongDetailsModel
                {
                    Title = "Song Details Unavailable",
                    Filter = Mapper.Map<SongFilterSparse>(Filter),
                    UserName = UserName
                }, danceEnvironment: true, tagEnvironment: true, helpPage: "song-details");
        }

        try
        {
            var gid = id ?? Guid.Empty;
            var song = id.HasValue ? await SongIndex.FindSong(id.Value) : null;
            if (song == null)
            {
                song = await SongIndex.FindMergedSong(gid);
                return song != null
                    ? RedirectToActionPermanent(
                        "details",
                        new { id = song.SongId.ToString(), Filter })
                    : ReturnError(
                        HttpStatusCode.NotFound,
                        $"The song with id = {gid} has been deleted.");
            }

            var details = await GetSongDetails(song);
            return Vue3(details.Title, $"music4dance catalog: {details.Title} dance information", "song",
                details, danceEnvironment: true, tagEnvironment: true, helpPage: "song-details");
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return Vue3("Song Details Unavailable", "Song details are temporarily unavailable", "song",
                new SongDetailsModel
                {
                    Title = "Song Details Unavailable",
                    Filter = Mapper.Map<SongFilterSparse>(Filter),
                    UserName = UserName
                }, danceEnvironment: true, tagEnvironment: true, helpPage: "song-details");
        }
    }

    private async Task<SongDetailsModel> GetSongDetails(Song song)
    {
        return new()
        {
            Title = song.Title,
            SongHistory = await UserMapper.AnonymizeHistory(
                song.GetHistory(Mapper), UserManager, ServiceHealth, Identity.IsAuthenticated, UserName),
            Filter = Mapper.Map<SongFilterSparse>(Filter),
            UserName = UserName,
        };
    }

    [AllowAnonymous]
    public async Task<ActionResult> Album(string title)
    {
        var spider = CheckSpiders();
        if (spider != null)
        {
            return spider;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return ReturnError(HttpStatusCode.NotFound, @"Empty album title not valid.");
        }

        // A Search outage is a 503, not a 404: a 404 tells crawlers a real album page is gone.
        // Checking first also sheds a burst quickly once Search is marked unavailable, instead
        // of queueing every request behind a throttled service.
        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        try
        {
            var model = await AlbumViewModel.Create(
                title, Mapper, DefaultCruftFilter(), Database);
            model.Histories = await ForListViewer(model.Histories);
            return Vue3(
                $"Album: {title}", $"Songs for dancing on {title}", "album",
                model, danceEnvironment: true);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }
        catch
        {
            return ReturnError(HttpStatusCode.NotFound, $"{title} album title not found.");
        }
    }

    [AllowAnonymous]
    public async Task<ActionResult> Artist(string name)
    {
        var spider = CheckSpiders();
        if (spider != null)
        {
            return spider;
        }

        var artistIndex = await FeatureManager.IsEnabledAsync(FeatureFlags.ArtistIndex);

        if (string.IsNullOrWhiteSpace(name))
        {
            // Nothing the site emits links here without a name - a bare /song/artist is a crawler
            // that truncated the query off one of our /song/artist?name=... links (see #284). The
            // artist index is the honest answer to "which artist?", and 301 tells the crawler the
            // bare form has a permanent home so it stops re-asking. Caches key a redirect on the
            // whole target URI, query included, so this can't leak onto a real artist request.
            //
            // Only worth a hop when the index is actually reachable: with the flag off, Artists()
            // itself 404s, so the plain error is the shorter honest answer.
            return artistIndex
                ? RedirectPermanent("/song/artists")
                : ReturnError(HttpStatusCode.NotFound, @"Empty artist name not valid.");
        }

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        ArtistViewModel model;
        try
        {
            model = await ArtistViewModel.Create(
                name, Mapper, DefaultCruftFilter(), Database, artistIndex);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }
        model.Histories = await ForListViewer(model.Histories);

        // Splitting credits turns one artist page into tens of thousands, most of them a
        // single song. Those are too thin to be worth indexing, but their songs are worth
        // crawling, so they ask to be followed and not indexed rather than shut out.
        //
        // Gated on the flag along with the fan-out that motivates it. Unconditionally, this
        // would de-index the thin pages that already exist the moment the code deploys -
        // before the feature is on, and slow to undo once a crawler has acted on it.
        if (artistIndex && model.Histories.Count < MinimumSongsToIndexArtist)
        {
            ViewData["Robots"] = "noindex, follow";
        }

        return Vue3(
            $"Artist: {name}", $"Songs for dancing by {name}", "artist",
            model, danceEnvironment: true, helpPage: "artists");
    }

    //
    // GET: /Song/Artists?letter=B&q=bub&all=true
    // Browsable index of individual artists (ArtistIndex feature flag)
    [AllowAnonymous]
    public async Task<ActionResult> Artists(
        [FromServices] ArtistIndexCache artistIndexCache, string letter = null, string q = null, bool all = false)
    {
        var spider = CheckSpiders();
        if (spider != null)
        {
            return spider;
        }

        if (!await FeatureManager.IsEnabledAsync(FeatureFlags.ArtistIndex))
        {
            return ReturnError(HttpStatusCode.NotFound, "The artist index isn't available yet.");
        }

        var index = await artistIndexCache.GetAsync(Database);
        var model = ArtistIndexModel.Create(index, letter, q, all ? 1 : 2);

        // Searching and getting one hit means the visitor was looking that artist up, so send them
        // there rather than to an index page holding a single link. Search only - a letter bucket
        // with one artist in it is still a browse, and its listing is the answer.
        var sole = model.SoleSearchMatch();
        if (sole != null)
        {
            // Built by hand rather than with RedirectToAction, which would route-generate
            // "/Song/Artist?name=..." - every artist link the site emits is the lowercase
            // "/song/artist?name=..." of ArtistNames.artistPageUrl, and one page reached under
            // two casings is worth avoiding in logs, analytics and crawler eyes alike.
            return Redirect($"/song/artist?name={Uri.EscapeDataString(sole)}");
        }

        return Vue3(
            "Artists", "Browse the artists behind songs for dancing", "artist-index",
            model, helpPage: "artists");
    }

    //
    // GET: /Song/Add
    [AllowAnonymous]
    public ActionResult Augment(string title = null, string artist = null, string id = null, string dance = null)
    {
        return Vue3("Add Song", "Add a new song to the music4dance catalog", "augment",
            new AugmentViewModel { Title = title, Artist = artist, Id = id, Dance = dance },
            danceEnvironment: true, tagEnvironment: true, helpPage: "add-songs"
            );
    }

    //
    // GET: /Song/UpdateSongAndServices
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> UpdateSongAndServices(Guid id)
    {
        UseVue = UseVue.No;

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        Song song;
        try
        {
            song = await SongIndex.FindSong(id);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        if (song == null)
        {
            _ = ReturnError(HttpStatusCode.NotFound, $"The song with id = {id} has been deleted.");
        }

        if (await MusicServiceManager.UpdateSongAndServices(Database, song))
        {
            await SaveSong(song);
        }

        HelpPage = "song-details";
        return await Details(song?.SongId);
    }

    // VUEDTODO: Do we still support this????
    //
    // GET: /Song/Delete/5
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> Delete(Guid id)
    {
        UseVue = UseVue.No;

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        Song song;
        try
        {
            song = await SongIndex.FindSong(id);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        return song == null
            ? ReturnError(HttpStatusCode.NotFound, $"The song with id = {id} has been deleted.")
            : View(song);
    }

    //
    // POST: /Song/Delete/5

    [HttpPost]
    [ActionName("Delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> DeleteConfirmed(Guid id)
    {
        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        Song song;
        try
        {
            song = await SongIndex.FindSong(id);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        var userName = User.Identity?.Name;
        var user = await Database.FindUser(userName);
        await SongIndex.DeleteSong(user, song);

        return RedirectToAction("Index", new { Filter });
    }

    //
    // POST: /Song/BatchCorrectTempo
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> BatchCorrectTempo(
        decimal multiplier = 0.5M,
        string user = null)
    {
        UseVue = UseVue.No;
        var applicationUser = user == null
            ? new ApplicationUser("tempo-bot", true)
            : await Database.FindOrAddUser(user);

        return BatchAdminExecute(
            Filter,
            async (dms, song) =>
                await dms.SongIndex.CorrectTempoSong(song, applicationUser, multiplier),
            "BatchCorrectTempo");
    }

    //
    // POST: /Song/BatchAdminEdit/5
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> BatchAdminEdit(string properties, string user = null)
    {
        UseVue = UseVue.No;
        Debug.Assert(User.Identity != null, "User.Identity != null");
        var applicationUser = await Database.FindUser(user ?? UserName);
        return BatchAdminExecute(
            Filter, (dms, song) =>
                dms.SongIndex.AdminAppendSong(song, applicationUser, properties), "BatchAdminEdit");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchAdminModify(string properties)
    {
        UseVue = UseVue.No;

        try
        {
            // Building this before doing anything else purely for validation, it will
            //  be rebuilt further down the stack.
            _ = SongModifier.Build(properties);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"Invalid properties format: {properties}", nameof(properties), ex);
        }

        return BatchAdminExecute(
            Filter,
            (dms, song) => dms.SongIndex.AdminModifySong(song, properties),
            "BatchAdminModify");
    }


    private ActionResult BatchAdminExecute(SongFilter filter,
        Func<DanceMusicCoreService, Song, Task<bool>> act, string name)
    {
        if (!ModelState.IsValid || filter.IsEmpty)
        {
            return RedirectToAction("Index", new { filter });
        }

        try
        {
            StartAdminTask(name);
            AdminMonitor.UpdateTask(name);
            var tried = 0;
            var resolved = filter.WithIdentity(UserName);

            var dms = Database.GetTransientService();
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        // User clauses OData can't decide are tested here, on the page. The
                        // filter's own cruft level wins, as SongIndex.Search(SongFilter) has it
                        var predicate = resolved.PostPredicate(dms);
                        var results = await dms.SongIndex.Search(
                            resolved.AzureSearchText,
                            dms.SongIndex.AzureParmsFromFilter(resolved, 2000, appliesPredicate: true),
                            resolved.CruftFilter != CruftFilter.NoCruft ? resolved.CruftFilter : CruftFilter.AllCruft);
                        var songs = predicate == null
                            ? results.Songs
                            : [.. results.Songs.Where(predicate.Test)];

                        var processed = 0;

                        var succeeded = new List<Song>();
                        var failed = new List<Song>();
                        foreach (var song in songs)
                        {
                            AdminMonitor.UpdateTask(
                                $"Processing ({succeeded.Count})", processed);

                            tried += 1;
                            processed += 1;

                            if (await act(dms, song))
                            {
                                succeeded.Add(song);
                            }
                            else
                            {
                                failed.Add(song);
                            }

                            if ((tried + 1) % 100 != 0)
                            {
                                continue;
                            }

                            Logger.LogInformation($"{tried} songs tried.");
                        }

                        _ = await dms.SongIndex.UpdateAzureIndex(succeeded.Concat(failed), dms);


                        AdminMonitor.CompleteTask(
                            true,
                            $"{name}: Completed={true}, Succeeded={succeeded.Count} - ({string.Join(",", succeeded.Select(s => s.SongId))}), Failed={failed.Count} - ({string.Join(",", failed.Select(s => s.SongId))})");
                    }
                    catch (Exception e)
                    {
                        AdminMonitor.CompleteTask(
                            false, $"BatchAdminExecute: Failed={e.Message}");
                    }
                    finally
                    {
                        dms.Dispose();
                    }
                });

            return RedirectToAdminStatus();
        }
        catch (Exception e)
        {
            return FailAdminTask($"{name}: {e.Message}", e);
        }
    }

    public async Task<ActionResult> CleanupAlbums(Guid id, SongFilter filter)
    {
        UseVue = UseVue.No;

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        var user = await Database.FindUser(User.Identity?.Name);

        Song song;
        try
        {
            song = await SongIndex.FindSong(id);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        if (await SongIndex.CleanupAlbums(user, song) != 0)
        {
            await SaveSong(song);
        }

        return RedirectToAction("Details", new { id, filter });
    }


    //
    // POST: /Song/Delete/5

    [HttpPost]
    [ActionName("UndoUserChanges")]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<ActionResult> UndoUserChanges(Guid id, string userName = null)
    {
        UseVue = UseVue.No;
        if (userName == null)
        {
            userName = User.Identity?.Name;
        }
        else if (!User.IsInRole(DanceMusicCoreService.SiteAdminRole))
        {
            return new StatusCodeResult((int)HttpStatusCode.Forbidden);
        }

        var user = await Database.FindUser(userName);
        await Database.UndoUserChanges(user, id);
        return RedirectToAction("Details", new { id, Filter });
    }

    // POST: /Song/Unmerge: split some of a simple merge's sources back out as songs of their own

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> Unmerge(Guid id, List<Guid> extract, bool noMerge = false)
    {
        UseVue = UseVue.No;
        ViewBag.Title = "Unmerge";

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        var user = await Database.FindUser(User.Identity?.Name);
        UnmergeResult result;
        try
        {
            result = await SongIndex.UnmergeSong(user, id, extract ?? [], noMerge);
        }
        catch (ArgumentException ex)
        {
            ViewBag.Message = WebUtility.HtmlEncode(ex.Message);
            return View("Info");
        }

        // The songs are saved by now, so a failed stats rebuild mustn't turn this into an error page
        try
        {
            await DanceStatsManager.ClearCache(Database, true);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Dance stats rebuild after unmerging {SongId} failed", id);
        }

        string Link(Song song) =>
            $"<a href=\"{Url.Action("Details", new { id = song.SongId })}\">" +
            $"{WebUtility.HtmlEncode(song.Title)} by {WebUtility.HtmlEncode(song.Artist)}</a>";

        var message = new StringBuilder();
        _ = message.Append($"Kept {Link(result.Remainder)}. Split back out: ");
        _ = message.Append(string.Join(", ", result.Restored.Select(Link)));
        _ = message.Append('.');
        if (noMerge)
        {
            _ = message.Append(" The restored songs are marked .NoMerge.");
        }

        if (result.Shared.Count > 0)
        {
            var songs = result.Restored.Append(result.Remainder).ToDictionary(s => s.SongId);
            _ = message.Append("<br/>These still share service ids, so each pair is marked not the same in the shared-id queue: ");
            _ = message.Append(string.Join("; ", result.Shared.Select(p =>
                $"{Link(songs[p.SongA])} and {Link(songs[p.SongB])} ({WebUtility.HtmlEncode(string.Join(", ", p.Ids))})")));
        }

        ViewBag.Message = message.ToString();
        return View("Info");
    }


    [HttpGet]
    public async Task<ActionResult> CreateSpotify([FromServices] SignInManager<ApplicationUser> signInManager)
    {
        if (Filter.IsNewerVersion)
        {
            return NewerSearch();
        }

        UseVue = UseVue.No;
        HelpPage = "spotify-playlist";

        var authResult = await HttpContext.AuthenticateAsync();
        var (canSpotify, spotifyAuthRejected) = await _spotifyAuthService.CheckSpotifyAccess(User, authResult);

        var applicationUser = await GetApplicationUser();
        if (!canSpotify && applicationUser != null)
        {
            if (await _spotifyAuthService.HasSpotifyLogin(applicationUser))
            {
                var returnUrl = Request.Path + Request.QueryString;
                var redirectUrl = _spotifyAuthService.GetSpotifyOAuthRedirectUrl(
                    returnUrl, expired: spotifyAuthRejected);
                return LocalRedirect(redirectUrl);
            }
        }

        var subscriptionLevel = _spotifyAuthService.GetSubscriptionLevel(applicationUser);
        var isPremium = _spotifyAuthService.IsPremium(User);

        return View(
            new SpotifyCreateInfo
            {
                Title = string.IsNullOrWhiteSpace(Filter.ShortDescription)
                    ? "music4dance playlist"
                    : Filter.ShortDescription,
                DescriptionPrefix =
                    "This playlist was created with information from music4dance.net: ",
                Description = Filter.Description,
                Count = 25,
                Filter = Filter.ToString(),
                IsAuthenticated = User.Identity?.IsAuthenticated ?? false,
                IsPremium = isPremium,
                SubscriptionLevel = subscriptionLevel,
                CanSpotify = canSpotify,
                PageWarning = (Filter.Page.HasValue && Filter.Page > 1 && subscriptionLevel < SubscriptionLevel.Silver)
            });
    }

    private async Task<bool> CanSpotify() => await _spotifyAuthService.CanSpotify(User, await HttpContext.AuthenticateAsync());

    private async Task<SubscriptionLevel> GetSubscriptionLevel() => _spotifyAuthService.GetSubscriptionLevel(await GetApplicationUser());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> CreateSpotify([FromServices] IFileProvider fileProvider,
        [Bind("Title,DescriptionPrefix,Description,Count,Filter")]
        SpotifyCreateInfo info)
    {
        UseVue = UseVue.No;

        // Before the playlist is made on Spotify, or a search that can't run leaves an empty one
        var filter = Database.SearchService.GetSongFilter(info.Filter);
        if (filter.IsNewerVersion)
        {
            return NewerSearch();
        }

        var authResult = await HttpContext.AuthenticateAsync();
        var canSpotify = await _spotifyAuthService.CanSpotify(User, authResult);
        var applicationUser = await GetApplicationUser();

        info.IsAuthenticated = User.Identity?.IsAuthenticated ?? false;
        info.IsPremium = _spotifyAuthService.IsPremium(User);
        info.CanSpotify = canSpotify;
        info.SubscriptionLevel = _spotifyAuthService.GetSubscriptionLevel(applicationUser);

        var page = (Filter.Page.HasValue && Filter.Page > 1 && info.SubscriptionLevel < SubscriptionLevel.Silver) ? null : Filter.Page;

        filter.Purchase = "S";
        filter.Page = page;
        ViewBag.SongFilter = filter;

        HelpPage = "spotify-playlist";

        ModelState.Clear();

        // The page lists what's missing, and leaves the form out as it does on a GET
        if (!info.IsAuthenticated || !info.IsPremium)
        {
            return View(info);
        }

        if (!TryValidateModel(info))
        {
            return View(info);
        }

        if (info.Count > 1000)
        {
            ViewBag.StatusMessage = "Please stop trying to hack the site.";
            return View("Error");
        }

        if (!canSpotify)
        {
            ViewBag.Title = "Connect your account to Spotify";
            ViewBag.Message =
                "You must have a Spotify account associated with your music4dance account in order to use this feature. More instruction on adding an external account are available <a href='https://music4dance.blog/music4dance-help/account-management/#add-external-account'>here</a>.";
            return View("Info");
        }

        PlaylistMetadata metadata = null;

        try
        {
            Logger.LogInformation($"CreateSpotify: {LogCreateInfo(info)}");
            var search = new SongSearch(filter, UserName, info.IsPremium, SongIndex, UserManager, TaskQueue, ServiceHealth,
                filteredSearch: FilteredSearch, read: await ReadCapabilities());

            var service = MusicService.GetService(ServiceType.Spotify);
            var loginKey = await _spotifyAuthService.GetSpotifyLoginKey(User.Identity?.Name);
            metadata = await MusicServiceManager.CreatePlaylist(
                service, User, loginKey, info.Title,
                $"{info.DescriptionPrefix} {filter.Description}", fileProvider);

            Logger.LogInformation($"CreateSpotify: {LogMetaData(metadata)}");
            var count = info.Count;

            while (count > 0)
            {
                var results = await search.Search();
                var tracks = results?.Songs?.Select(s => s.GetPurchaseId(ServiceType.Spotify)).ToList();

                if (tracks.Count == 0)
                {
                    break;
                }
                if (!await MusicServiceManager.SetPlaylistTracks(service, User, metadata.Id, tracks, HttpMethod.Post))
                {
                    ViewBag.StatusMessage = "Unable to set the playlist tracks.";
                    return View("Error");
                }

                count -= 25;
                search.Page();
            }
        }
        catch (SpotifyAuthExpiredException ex)
        {
            Logger.LogWarning(
                ex, "Spotify auth expired for {User} while creating playlist", User.Identity?.Name);
            var reconnectUrl = _spotifyAuthService.GetSpotifyOAuthRedirectUrl(
                Request.Path + Request.QueryString, expired: true);
            ViewBag.Title = "Reconnect your Spotify account";
            ViewBag.Message =
                "Your Spotify connection has expired. Please reconnect your Spotify account to " +
                $"continue: <a href='{reconnectUrl}'>Reconnect Spotify</a>.";
            return View("Info");
        }
        catch (FilteredSearchTooLargeException ex)
        {
            return SearchTooBroad(ex);
        }
        catch (Exception e)
        {
            // The details are for the log, and for admins through ViewBag.Exception
            Logger.LogError(e, "Unable to create a Spotify playlist. {MetaData}", LogMetaData(metadata));
            ViewBag.StatusMessage = "Unable to create a Spotify playlist at this time. Please report the issue.";
            ViewBag.Exception = e;
            return View("Error");
        }

        if (await FeatureManager.IsEnabledAsync(FeatureFlags.ActivityLogging))
        {
            var user = await Database.FindUser(User.Identity?.Name);
            _ = Database.Context.ActivityLog.Add(new ActivityLog(
                "SpotifyExport", user, new SpotifyCreate { Id = metadata.Id, Info = info }));
            _ = await Database.SaveChanges();
        }
        return View("SpotifyCreated", metadata);
    }

    private string LogMetaData(PlaylistMetadata metadata)
    {
        var metaString = "MetaData = null";
        if (metadata != null)
        {
            metaString = $"MetaData = {{Id: {metadata.Id}, Name: {metadata.Name}, Description: {metadata.Description}, Link: {metadata.Link}, Reference: {metadata.Reference}, Count: {metadata.Count ?? -1}}}";
        }
        return metaString;
    }

    private static string LogCreateInfo(SpotifyCreateInfo info)
    {
        var infoString = "SpotifyCreateInfo = null";
        if (info != null)
        {
            infoString = $"SpotifyCreateInfo = {{Title: {info.Title}, DescriptionPrefix: {info.DescriptionPrefix}, Description: {info.Description}, Filter: {info.Filter}, Count: {info.Count}, IsAuthenticated: {info.IsAuthenticated}, IsPremium: {info.IsPremium}, CanSpotify: {info.CanSpotify}}}";
        }
        return infoString;
    }

    [HttpGet]
    public async Task<IActionResult> ExportPlaylist()
    {
        if (Filter.IsNewerVersion)
        {
            return NewerSearch();
        }

        UseVue = UseVue.No;
        HelpPage = "export-playlist";

        var isUserOnly = IsUserOnly(Filter);
        var userQuery = Filter.UserQuery;
        var title = isUserOnly
            ? $"{userQuery.UserName}'s Songs"
            : string.IsNullOrWhiteSpace(Filter.ShortDescription)
                ? "music4dance playlist"
                : Filter.Filename;
        return View(
            new ExportInfo
            {
                Title = title,
                Count = 100,
                Filter = Filter.ToString(),
                IsAuthenticated = User.Identity?.IsAuthenticated ?? false,
                IsPremium = User.IsInRole("premium") || User.IsInRole("trial"),
                IsSelf = isUserOnly,
                SubscriptionLevel = await GetSubscriptionLevel()
            });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ExportPlaylist(
        [Bind("Title,DescriptionPrefix,IncludeSpecificDances,Count,Filter")]
        ExportInfo info)
    {
        UseVue = UseVue.No;
        HelpPage = "export-playlist";

        info.IsAuthenticated = User.Identity?.IsAuthenticated ?? false;
        info.IsPremium = User.IsInRole(DanceMusicCoreService.PremiumRole) || User.IsInRole(DanceMusicCoreService.TrialRole);
        var filter = Database.SearchService.GetSongFilter(info.Filter);
        if (filter.IsNewerVersion)
        {
            return NewerSearch();
        }

        var isUserOnly = IsUserOnly(filter);
        info.IsSelf = isUserOnly;

        // The page lists what's missing, and leaves the form out as it does on a GET
        if (!info.CanExport)
        {
            return View(info);
        }

        info.Description = isUserOnly ? $"All of {filter.UserQuery.UserName}'s votes and tags" : filter.Description;
        info.Count = isUserOnly ? 5000 : (await GetSubscriptionLevel()) < SubscriptionLevel.Silver ? 100 : 1000;

        if (!ModelState.IsValid)
        {
            return View(info);
        }

        if (await FeatureManager.IsEnabledAsync(FeatureFlags.ActivityLogging))
        {
            var user = await Database.FindUser(User.Identity?.Name);
            _ = Database.Context.ActivityLog.Add(new ActivityLog("CsvExport", user, info));
            _ = await Database.SaveChanges();
        }

        var spotifyId = await SpotifyFromFilter(filter, UserName);
        var userName = isUserOnly && User.IsInRole(DanceMusicCoreService.SiteAdminRole)
            ? filter.UserQuery.UserName
            : UserName;
        var exporter = new PlaylistExport(info, SongIndex, UserManager, TaskQueue, spotifyId, FilteredSearch,
            await ReadCapabilities());
        byte[] file;
        try
        {
            file = info.IncludeSpecificDances
                ? await exporter.ExportFilteredDances(userName)
                : await exporter.Export(userName);
        }
        catch (FilteredSearchTooLargeException ex)
        {
            return SearchTooBroad(ex);
        }

        return File(file, "text/csv", info.Title + ".csv");
    }

    private bool IsUserOnly(SongFilter filter)
    {
        // One user's songs: a single clause, as an export of "everything a user did" means
        var isUserOnly = filter.IsUserOnly && filter.UserFilter.IsSingle;
        // Songs the user didn't vote for are most of the catalog, not their own songs
        var isDefault = filter.UserQuery?.IsInclude == true &&
            string.Equals(filter.UserQuery.UserName, UserName, StringComparison.InvariantCultureIgnoreCase);
        var isDiag = User.IsInRole(DanceMusicCoreService.SiteAdminRole);
        return isUserOnly && (isDefault || isDiag);
    }

    //
    // GET: /Song/UpdateRatings/5
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> UpdateRatings(Guid id)
    {
        UseVue = UseVue.No;

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        Song song;
        try
        {
            song = await SongIndex.FindSong(id);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        if (song == null)
        {
            return ReturnError(
                HttpStatusCode.NotFound,
                $"The song with id = {id} has been deleted.");
        }

        song.SetRatingsFromProperties();
        await SaveSong(song);

        HelpPage = "song-details";

        return await Details(song?.SongId);
    }


    //
    // BulkEdit: /Song/BulkEdit
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> BulkEdit(Guid[] selectedSongs, string action)
    {
        UseVue = UseVue.No;

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        IEnumerable<Song> songs;
        try
        {
            songs = await SongIndex.FindSongs(selectedSongs);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        switch (action)
        {
            case "Merge":
                return await Merge(songs);
            case "Delete":
                return await Delete(songs, Filter);
            case "CleanupAlbums":
                return await CleanupAlbums(songs);
            default:
                var list = songs.ToList().AsReadOnly();
                return await FormatSongList(list, list.Count);
        }
    }

    // CleanMusicServices: /Song/CleanMusicServices
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> CleanMusicServices(SongFilter filter, Guid id,
        string type = "S")
    {
        UseVue = UseVue.No;

        if (!IsSearchAvailable())
        {
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        Song song;
        try
        {
            song = await SongIndex.FindSong(id);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return ReturnError(HttpStatusCode.ServiceUnavailable, "Search service temporarily unavailable. Please try again later.");
        }

        if (song == null)
        {
            return ReturnError(
                HttpStatusCode.NotFound,
                $"The song with id = {id} has been deleted.");
        }

        var newSong = await CleanMusicServiceSong(song, Database, type);
        if (newSong != null)
        {
            await SongIndex.SaveSong(newSong);
        }

        HelpPage = "song-details";
        return await Details(newSong?.SongId ?? song.SongId);
    }


    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchUpdateService(string serviceType)
    {
        UseVue = UseVue.No;
        var service = MusicService.GetService(serviceType);
        var musicServiceManager = MusicServiceManager;
        return BatchProcess(
            async (dms, song) =>
                await musicServiceManager.ConditionalUpdateSongAndService(dms, song, service)
                    ? song
                    : null);
    }


    // A= Album
    // B= Broken
    // D= Deprecated Properties
    // S= Spotify Region
    // P= Batch Process
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchCleanService(string type = "D", int count = -1)
    {
        UseVue = UseVue.No;
        return BatchProcess((dms, song) => CleanMusicServiceSong(song, dms, type));
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchCleanupProperties([FromServices] AppDataPaths appDataPaths,
        string type = "OBGIYSMPNE", int count = -1, bool log = false)
    {
        UseVue = UseVue.No;
        return BatchProcess(
             async (dms, song) =>
                 await song.CleanupProperties(dms, type)
                        ? song
                        : null, count: count, preview: log, logDirectory: log ? EnsureAppData(appDataPaths) : null);
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchReloadSongs()
    {
        UseVue = UseVue.No;
        return BatchProcess(
            async (dms, song) =>
                await dms.SongIndex.ReloadSong(song)
                    ? song
                    : null);
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult CheckProperties()
    {
        UseVue = UseVue.No;
        return BatchProcess(
            async (dms, song) =>
                await dms.SongIndex.CheckProperties(song)
                    ? null
                    : song, preview: true);
    }

    // With a logDirectory, writes each changed song's before and after serialization there
    private ActionResult BatchProcess(
        Func<DanceMusicCoreService, Song, Task<Song>> act, int count = -1, bool preview = false,
        string logDirectory = null)
    {
        var log = logDirectory != null;
        StreamWriter before = null;
        StreamWriter after = null;

        try
        {
            StartAdminTask("BatchProcess");
            AdminMonitor.UpdateTask("BatchProcess");

            var changed = new List<Guid>();

            if (log)
            {
                var dt = DateTime.Now;
                var stamp = $"{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}-{dt.TimeOfDay.TotalSeconds}";
                before = new StreamWriter(Path.Combine(logDirectory, $"before-{stamp}.txt"));
                after = new StreamWriter(Path.Combine(logDirectory, $"after-{stamp}.txt"));
            }

            var tried = 0;
            var capturedFilter = Filter.WithIdentity(UserName);

            var dms = Database.GetTransientService();
            _ = Task.Run(
                async () => // Intentionally drop this async on the floor
                {
                    try
                    {
                        var parameters = dms.SongIndex.AzureParmsFromFilter(capturedFilter, appliesPredicate: true);
                        var predicate = capturedFilter.PostPredicate(dms);
                        var save = new List<Song>();

                        // From a snapshot of the matching ids, in the filter's order: the
                        // edits below can take songs out of the filter or move them in the
                        // sort, which would make $skip pages skip or repeat songs
                        await foreach (var song in dms.SongIndex.StreamAllFromSnapshot(
                            capturedFilter.AzureSearchText, parameters, CruftFilter.AllCruft,
                            count > 0 ? count : -1))
                        {
                            // The user clauses OData can't decide
                            if (predicate != null && !predicate.Test(song))
                            {
                                continue;
                            }

                            try
                            {
                                AdminMonitor.UpdateTask("Processing", tried);
                                tried += 1;

                                string b = null;
                                if (log)
                                {
                                    b = song.Serialize(options: "R");
                                }
                                var songT = await act(dms, song);
                                if (songT != null)
                                {
                                    changed.Add(songT.SongId);
                                    save.Add(songT);

                                    if (log)
                                    {
                                        await before.WriteLineAsync(b + "\r\n");
                                        var a = songT.Serialize(options: "R");
                                        await after.WriteLineAsync(a + "\r\n");
                                    }
                                }

                                if (count > 0 && tried >= count)
                                {
                                    break;
                                }

                                if (tried % 25 == 0)
                                {
                                    Logger.LogInformation($"{tried} songs tried.");
                                }

                                if (!preview && save.Count >= 100)
                                {
                                    dms.SongIndex.SaveSongsImmediate(save);
                                    save.Clear();
                                }
                            }
                            catch (AbortBatchException e)
                            {
                                Logger.LogWarning($"Aborted Batch Process at {DateTime.Now}: {e.Message}");
                                break;
                            }
                            catch (Exception e)
                            {
                                Logger.LogError($"{song.Title} by {song.Artist} failed with: {e.Message}");
                            }
                        }

                        if (!preview && save.Count > 0)
                        {
                            dms.SongIndex.SaveSongsImmediate(save);
                        }

                        AdminMonitor.CompleteTask(
                            true,
                            $"BatchProcess: Completed={tried <= count || count == -1}, Succeeded={changed.Count} - ({string.Join(",", changed)})");
                    }
                    catch (Exception e)
                    {
                        AdminMonitor.CompleteTask(false, $"BatchProcess: Failed={e.Message}");
                    }
                    finally
                    {
                        before?.Close();
                        after?.Close();
                        dms.Dispose();
                    }
                });
            return RedirectToAdminStatus();
        }
        catch (Exception e)
        {
            return FailAdminTask($"BatchProcess: {e.Message}", e);
        }
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchSamples()
    {
        UseVue = UseVue.No;
        return BatchProcess(
            async (dms, song) =>
                await MusicServiceManager.GetSampleData(dms, song)
                    ? song
                    : null);
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchEchoNest()
    {
        UseVue = UseVue.No;
        // TODO: Consider re-instating the option to only lookup songs w/o tempo or beat info
        return BatchProcess(
            async (dms, song) =>
                await MusicServiceManager.GetEchoData(dms, song)
                    ? song
                    : null);
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchISRC()
    {
        UseVue = UseVue.No;
        return BatchProcess(
            async (dms, song) =>
            {
                if (song.GetPurchaseId(ServiceType.ISRC) != null)
                    return null;
                return await MusicServiceManager.GetISRCData(dms, song)
                    ? song
                    : null;
            });
    }

    // ISRCs from the Apple Music API for songs with an iTunes id and no ISRC. Run it with the
    // purchase filter INR (on iTunes, no ISRC).
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchISRCApple(int count = -1)
    {
        UseVue = UseVue.No;
        return BatchProcess(
            async (dms, song) =>
            {
                if (song.GetPurchaseId(ServiceType.ISRC) != null)
                    return null;
                return await MusicServiceManager.GetAppleISRCData(dms, song)
                    ? song
                    : null;
            }, count: count);
    }

    // Re-checks tempo/meter against dance-specific validation rules (see DanceValidation in
    // DanceLib) for songs already carrying a tempo, not just newly-imported ones. Filter the
    // song list down to the dance being rolled out (e.g. dance:Quickstep) before running this.
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BatchValidateTempo()
    {
        UseVue = UseVue.No;
        return BatchProcess(
            async (dms, song) =>
                await MusicServiceManager.ValidateAndCorrectTempo(dms, song)
                    ? song
                    : null);
    }

    #endregion

    private async Task<ActionResult> Delete(IEnumerable<Song> songs, SongFilter filter)
    {
        var user = await Database.FindUser(UserName);

        foreach (var song in songs)
        {
            await SongIndex.DeleteSong(user, song);
        }

        return RedirectToAction("Index", new { filter });
    }

    #region MusicService

    private async Task<Song> CleanMusicServiceSong(Song song, DanceMusicCoreService dms,
        string type = "X")
    {
        UseVue = UseVue.No;
        var props = new List<SongProperty>(song.SongProperties);

        var changed = false;

        if (type.Contains('X'))
        {
            changed |= CleanDeletedServices(song.SongId, props);
        }

        if (type.Contains('B'))
        {
            changed |= await CleanBrokenServices(song, props);
        }

        if (type.Contains('A'))
        {
            changed |= CleanOrphanedAlbums(props);
        }

        if (type.Contains('D'))
        {
            changed |= CleanDeprecatedProperties(song.SongId, props);
        }

        return changed ? await Song.Create(song.SongId, props, dms) : null;
    }

    private async Task<bool> CleanBrokenServices(Song song, ICollection<SongProperty> props)
    {
        var del = new List<SongProperty>();
        var changed = false;

        foreach (var link in song.GetPurchaseLinks())
        {
            try
            {
                using var response = await HttpClient.GetAsync(link.Link);
                if (!response.IsSuccessStatusCode)
                {
                    changed |= RemoveDeadPurchaseId(props, del, 'S', link.SongId);
                    changed |= RemoveDeadPurchaseId(props, del, 'A', link.AlbumId);

                    Logger.LogInformation($"Removing: {link.Link}");
                }
            }
            catch (Exception e)
            {
                Logger.LogError($"Link {link.Link} threw {e.Message}");
            }
        }

        if (!changed)
        {
            return false;
        }

        Logger.LogInformation($"Removed: {del.Count}");

        foreach (var prop in del)
        {
            _ = props.Remove(prop);
        }

        return true;
    }

    /// <summary>
    /// Removes <paramref name="deadId"/> from a "Purchase...:{suffix}" property. A property's
    /// value may hold more than one id for the same service/type (see
    /// <see cref="AlbumDetails.AddPurchaseId"/>), so this strips out just the dead one and keeps
    /// any siblings — only queuing the whole property for removal (via <paramref name="del"/>)
    /// once nothing is left.
    /// </summary>
    internal static bool RemoveDeadPurchaseId(ICollection<SongProperty> props,
        ICollection<SongProperty> del, char suffix, string deadId)
    {
        if (string.IsNullOrWhiteSpace(deadId))
        {
            return false;
        }

        var t = props.FirstOrDefault(
            p => p.Name.StartsWith("Purchase") && p.Name.EndsWith(suffix) &&
                p.Value.Split(',').Contains(deadId));
        if (t == null)
        {
            return false;
        }

        var remaining = t.Value.Split(',').Where(idVal => idVal != deadId).ToArray();
        if (remaining.Length == 0)
        {
            del.Add(t);
        }
        else
        {
            t.Value = string.Join(",", remaining);
        }

        return true;
    }

    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<IActionResult> DownloadJson(SongFilter filter, string type = "S",
        int count = 1)
    {
        UseVue = UseVue.No;
        filter = filter.WithIdentity(UserName);
        var p = await AzureParmsFromFilter(filter, 1000, appliesPredicate: true);
        p.IncludeTotalCount = true;

        var results = await SongIndex.Search(filter.AzureSearchText, p, filter.CruftFilter);
        var predicate = (await UserMapper.DeanonymizeFilter(filter, UserManager, ServiceHealth)).PostPredicate(Database);
        if (predicate != null)
        {
            // The user clauses OData can't decide, tested on the page
            results = new SearchResults(results, [.. results.Songs.Where(predicate.Test)]);
        }

        return type switch
        {
            "H" => JsonCamelCase(
                                results.Songs.Select(
                                        s =>
                                            UserMapper.AnonymizeHistory(s.GetHistory(Mapper), UserManager, ServiceHealth))
                                    .ToList()),
            _ => JsonCamelCase(null),
        };
    }

    //private bool CleanDeletedServices(Guid songId, ICollection<SongProperty> props)
    //{
    //    var companions = new List<string> {Song.EditCommand, Song.UserField, Song.TimeField};

    //    var del = new List<SongProperty>();
    //    var trailing = new List<SongProperty>();
    //    var addedX = false;
    //    foreach (var prop in props)
    //    {
    //        if (prop.Name.StartsWith("Purchase:") && prop.Name.EndsWith(":XS"))
    //        {
    //            trailing.Add(prop);
    //            addedX = true;
    //        }
    //        else if (companions.Contains(prop.Name))
    //        {
    //            if (addedX)
    //            {
    //                addedX = false;
    //                del.AddRange(trailing);
    //                trailing.Clear();
    //            }
    //            trailing.Add(prop);
    //        }
    //        else
    //        {
    //            if (addedX)
    //            {
    //                Trace.WriteLine($"Song {songId} has unexpected purchase pattern.");
    //            }
    //            trailing.Clear();
    //        }
    //    }

    //    if (addedX)
    //    {
    //        del.AddRange(trailing);
    //    }

    //    if (del.Count == 0) return false;


    //    Trace.WriteLineIf(TraceLevels.General.TraceInfo, $"Removed: {del.Count}");

    //    foreach (var prop in del)
    //    {
    //        props.Remove(prop);
    //    }

    //    return true;
    //}

    private bool CleanDeletedServices(Guid songId, ICollection<SongProperty> props)
    {
        var companions = new List<string> { Song.EditCommand, Song.UserField, Song.TimeField };

        var del = props
            .Where(prop => prop.Name.StartsWith("Purchase:") && prop.Name.EndsWith(":XS"))
            .ToList();


        if (del.Count == 0)
        {
            return false;
        }

        Logger.LogInformation($"Removed: {del.Count}");

        foreach (var prop in del)
        {
            _ = props.Remove(prop);
        }

        return true;
    }

    private bool CleanDeprecatedProperties(Guid songId, ICollection<SongProperty> props)
    {
        var del = new List<SongProperty>();
        foreach (var prop in props)
        {
            if (prop.Name.StartsWith("PromoteAlbum:") || prop.Name.StartsWith("OrderAlbums:"))
            {
                del.Add(prop);
            }
        }

        if (del.Count == 0)
        {
            return false;
        }

        Logger.LogInformation($"Removed: {del.Count}");

        foreach (var prop in del)
        {
            _ = props.Remove(prop);
        }

        return true;
    }

    private bool CleanOrphanedAlbums(ICollection<SongProperty> props)
    {
        var del = new List<SongProperty>();
        // Check every purchase link and make sure it's still valid
        // ReSharper disable once LoopCanBeConvertedToQuery
        foreach (var prop in props.Where(
            p =>
                p.Name.StartsWith("Purchase") && p.Name.EndsWith('A')))
        {
            var s = string.Concat(prop.Name.AsSpan(0, prop.Name.Length - 1), "S");
            if (props.All(p => p.Name != s))
            {
                del.Add(prop);
            }
        }

        if (del.Count == 0)
        {
            return false;
        }

        Logger.LogInformation($"Removed: {del.Count}");

        foreach (var prop in del)
        {
            _ = props.Remove(prop);
        }

        return true;
    }

    #endregion

    #region Merge

    // Merges the songs, keeping every song's history, then opens the merged song in the editor so
    // the title, artist, tempo and length can be set from any of the values the songs held.
    private async Task<ActionResult> Merge(IEnumerable<Song> songs)
    {
        UseVue = UseVue.No;

        var songList = songs.ToList();
        if (songList.Count < 2)
        {
            ViewBag.Title = "Merge Error";
            ViewBag.Message = "Merge requires at least 2 songs. Please select 2 or more songs to merge.";
            return View("Info");
        }

        // Get the logged in user
        var user = await Database.FindUser(User.Identity?.Name);

        var mergedSong = await SongIndex.SimpleMergeSongs(user, songList);

        // The merge has committed by now, so a failed stats rebuild mustn't turn it into an error
        // page: retrying would try to merge songs that no longer exist.
        try
        {
            await DanceStatsManager.ClearCache(Database, true);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Dance stats rebuild after merging into {SongId} failed", mergedSong.SongId);
        }

        return RedirectToAction("Details", new { id = mergedSong.SongId, edit = true });
    }

    private async Task<ActionResult> CleanupAlbums(IEnumerable<Song> songs)
    {
        var user = await Database.FindUser(UserName);
        var scanned = 0;
        var changed = 0;
        var albums = 0;
        foreach (var song in songs)
        {
            var delta = await SongIndex.CleanupAlbums(user, song);
            if (delta > 0)
            {
                changed += 1;
                albums += delta;
            }

            scanned += 1;
        }

        ViewBag.Title = "Cleanup Albums";
        ViewBag.Message =
            $"Of {scanned} songs scanned, {changed} where changed.  {albums} were removed.";

        return View("Info");
    }


    #endregion
}
