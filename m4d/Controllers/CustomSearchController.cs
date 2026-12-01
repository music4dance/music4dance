using AutoMapper;

using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;
using Microsoft.Net.Http.Headers;

using System.Net;

namespace m4d.Controllers;

public class CustomSearchController : ContentController
{
    private static readonly HttpClient HttpClient = new();

    public CustomSearchController(
        DanceMusicContext context, UserManager<ApplicationUser> userManager,
        ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
        IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
        IFeatureManagerSnapshot featureManager, ILogger<CustomSearchController> logger, LinkGenerator linkGenerator, IMapper mapper,
        ServiceHealthManager serviceHealth, RankedSearchService rankedSearch) :
        base(context, userManager, searchService, danceStatsManager, configuration,
            fileProvider, backroundTaskQueue, featureManager, logger, linkGenerator, mapper, serviceHealth)
    {
        UseVue = UseVue.V3;
        HelpPage = "song-list";
        RankedSearch = rankedSearch;
    }

    private RankedSearchService RankedSearch { get; }

    [AllowAnonymous]
    public async Task<ActionResult> Index(string name, string dance = null, int page = 1)
    {
        // An unknown name made CreateCustomSearchFilter throw (a 500 for every injection
        // probe on ?name=), and a missing one reached name[0] below. Trimmed because
        // CustomSearch.Find accepts " holiday", and the name is echoed into the title and links.
        name = string.IsNullOrWhiteSpace(name) ? "holiday" : name.Trim();
        if (!SongFilter.IsCustomSearchName(name))
        {
            return ReturnError(HttpStatusCode.NotFound, "There's no custom search with that name.");
        }

        // CreateCustomSearchFilter throws for an unknown dance (e.g. ?dance=Slow)
        if (!SongFilter.IsCustomSearchDance(dance))
        {
            return ReturnError(HttpStatusCode.NotFound, "There's no dance with that name.");
        }

        Filter = Database.SearchService.GetSongFilter().CreateCustomSearchFilter(name, dance, page);
        if (!Filter.DanceQuery.IsValid)
        {
            return BadRequest("Unknown dance in filter");
        }

        HelpPage = Filter.IsSimple ? "song-list" : "advanced-search";
        var title = char.ToUpper(name[0]) + name[1..];

        ActionResult Page(string description, List<SongHistory> histories, int count,
            string playListId) =>
            Vue3(
                $"{title} Dance Music",
                "Help finding holiday dance music for partner dancing - Foxtrot, Waltz, Swing and others.",
                "custom-search",
                new CustomSearchModel
                {
                    Name = name.ToLowerInvariant(),
                    Description = description,
                    Histories = histories,
                    Filter = Mapper.Map<SongFilterSparse>(Filter),
                    Count = count,
                    Dance = dance,
                    PlayListId = playListId,
                },
                danceEnvironment: true);

        // Check if search service is available
        if (!IsSearchAvailable())
        {
            Logger.LogWarning("Custom search requested but SearchService is unavailable");
            return Page(null, new List<SongHistory>(), 0, null);
        }

        try
        {
            if (!Filter.IsEmptyBot &&
                SpiderManager.CheckAnySpiders(Request.Headers[HeaderNames.UserAgent], Configuration))
            {
                throw new RedirectException("BotFilter", Filter);
            }

            // Known: IsCustomSearchName and IsCustomSearchDance passed above
            var search = CustomSearch.Find(name);
            var danceObject = string.IsNullOrWhiteSpace(dance)
                ? null
                : DanceLibrary.Dances.Instance.DanceFromName(dance);

            // Ranked by how many users tagged each song, which Azure can't sort on, so this
            // doesn't go through SongSearch (which a raw filter only passed straight through)
            var results = await RankedSearch.CustomSearch(SongIndex, search, danceObject, page);
            // A page past the end is served as the last page; keep the paging links in step
            Filter.Page = results.CurrentPage;

            string playListId = null;
            if (danceObject != null)
            {
                // The search's own title, so /customsearch?name=christmas finds "Holiday Salsa"
                var playlistName = search.PlaylistName(danceObject.Name);
                var playlist = Database.PlayLists.FirstOrDefault(
                    p => p.Name == playlistName && p.Type == PlayListType.SpotifyFromSearch);
                playListId = playlist?.Id;
            }

            var dictionary = await UserMapper.GetUserNameDictionary(UserManager, ServiceHealth);
            var histories = ForListViewer(results.Songs
                .Select(s => UserMapper.AnonymizeHistory(s.GetHistory(Mapper), dictionary,
                    User.Identity?.IsAuthenticated == true, User.Identity?.Name)));

            return Page(search.Description, histories, (int)results.TotalCount, playListId);
        }
        catch (InvalidOperationException ex) when (IsSearchServiceError(ex))
        {
            HandleSearchServiceError(ex);
            return Page(null, new List<SongHistory>(), 0, null);
        }
        catch (RedirectException ex)
        {
            return HandleRedirect(ex);
        }
        catch (Exception ex)
        {
            // Any other failure to build or load the ranked list (a rejected query, a build that
            // failed moments ago): the page renders empty, as SongIndex.Search's catch-all made it
            // do before the ranking, rather than a 500
            Logger.LogError(ex, "Custom search {Name} {Dance} failed", name, dance);
            return Page(null, new List<SongHistory>(), 0, null);
        }
    }
}
