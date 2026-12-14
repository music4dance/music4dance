using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// Cached search lists: the RankedSearchService and FilteredSearchService pools
/// (architecture/search/custom-search-ranking.md), and with a name, that custom search's ranked list.
/// </summary>
public class RankedSearchController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<RankedSearchController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/RankedSearch[?name=holiday&dance=Salsa&page=2]
    //  The cache, and with a name, that custom search's ranked list: each song's rank key, votes,
    //  and who tagged it. Viewing a list that isn't cached builds it, as the page would.
    public async Task<ActionResult> Index(
        [FromServices] RankedSearchService rankedSearch,
        [FromServices] FilteredSearchService filteredSearch,
        string name = null, string dance = null, int page = 1)
    {
        const int pageSize = 100;
        var model = new RankedSearchAdminModel
        {
            Lifetime = rankedSearch.Lifetime,
            MaxLists = rankedSearch.MaxLists,
            MaxSongs = rankedSearch.MaxSongs,
            MaxConcurrentBuilds = rankedSearch.MaxConcurrentBuilds,
            FilteredLifetime = filteredSearch.Lifetime,
            FilteredMaxLists = filteredSearch.MaxLists,
            FilteredMaxSongs = filteredSearch.MaxSongs,
            FilteredMaxConcurrentBuilds = filteredSearch.MaxConcurrentBuilds,
            FilteredMaxMatches = filteredSearch.MaxMatches,
            PageSize = pageSize,
        };

        if (!string.IsNullOrWhiteSpace(name))
        {
            model.Search = CustomSearch.Find(name);
            model.Dance = string.IsNullOrWhiteSpace(dance) ? null : DanceLibrary.Dances.Instance.DanceFromName(dance);
            if (model.Search == null)
            {
                model.Error = $"There's no custom search named '{name}'.";
            }
            else if (!string.IsNullOrWhiteSpace(dance) && model.Dance == null)
            {
                model.Error = $"There's no dance named '{dance}'.";
            }
            else
            {
                try
                {
                    var list = await rankedSearch.CustomSearchList(SongIndex, model.Search, model.Dance);
                    model.List = list;
                    model.Page = Math.Clamp(page, 1, model.PageCount);
                    model.Histogram = [.. list.Songs
                        .GroupBy(s => s.Rank)
                        .OrderByDescending(g => g.Key)
                        .Select(g => (g.Key, g.Count()))];

                    var offset = (model.Page - 1) * pageSize;
                    var slice = list.Songs.Skip(offset).Take(pageSize).ToList();
                    var songs = (await SongIndex.LoadSongsInOrder([.. slice.Select(s => s.SongId)]))
                        .ToDictionary(s => s.SongId);
                    var tagManager = Database.DanceStats?.TagManager;
                    model.Rows = [.. slice.Select((s, i) =>
                    {
                        var song = songs.GetValueOrDefault(s.SongId);
                        return new RankedSongRow(
                            offset + i + 1, s.SongId, song?.Title ?? "(deleted or merged)", song?.Artist,
                            s.Rank, s.Votes == int.MinValue ? null : s.Votes,
                            song == null ? [] : model.Search.Taggers(song, tagManager));
                    })];
                }
                catch (Exception e)
                {
                    model.Error = $"Couldn't build the list: {e.Message}";
                }
            }
        }

        model.Entries = rankedSearch.Snapshot();
        model.FilteredEntries = filteredSearch.Snapshot();
        return View(model);
    }

    //
    // POST: /Admin/RankedSearch/Clear[?pool=filtered][&key=...]
    //  Drops one list, or all of a pool's lists, so the next request rebuilds from the index
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult Clear([FromServices] RankedSearchService rankedSearch,
        [FromServices] FilteredSearchService filteredSearch, string key = null, string pool = null)
    {
        var filtered = string.Equals(pool, "filtered", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(key))
        {
            if (filtered)
            {
                filteredSearch.Clear();
            }
            else
            {
                rankedSearch.Clear();
            }
        }
        else if (filtered)
        {
            _ = filteredSearch.Remove(key);
        }
        else
        {
            _ = rankedSearch.Remove(key);
        }

        return RedirectToAction(nameof(Index));
    }
}
