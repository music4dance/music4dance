using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using m4dModels;
using m4dModels.Utilities;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// Search Index: one row per configured index (SongIndexProd, SongIndexTest, ...), with the
/// operations that act on a whole index. Check it before and after every schema rollout
/// (architecture/runbooks/search-index-breaking-migration.md).
/// </summary>
public class SearchIndexController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<SearchIndexController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/SearchIndex
    public async Task<ActionResult> Index()
    {
        var rows = new List<SearchIndexRow>();
        foreach (var id in SearchService.GetAvailableIds())
        {
            // An id with no index at the current schema version (e.g. SongIndexExperimental,
            // configured only for the next version) gets a row with no name and no actions
            var info = SearchService.GetInfo(id);
            var row = new SearchIndexRow
            {
                Id = id,
                IndexName = info.HasCurrentVersion ? info.IndexName : null,
                Active = id == SearchService.DefaultId,
            };
            if (row.IndexName == null)
            {
                row.Error = "No index at the current schema version";
                rows.Add(row);
                continue;
            }

            // Never let a status cell take down the page that runs the recovery actions
            try
            {
                var index = Database.GetSongIndex(id);
                (row.ArtistsField, row.SchemaRefreshesAt) = await index.ArtistsFieldStatusAsync();
                (row.Total, row.WithArtists) = await index.ArtistsCoverageAsync();
                row.UserVotesField = await index.HasUserVotesFieldAsync();
                (row.WithUserVotes, row.MissingUserVotes) = await index.UserVotesCoverageAsync();
            }
            catch (Exception e)
            {
                Logger.LogWarning(e, "Search index status ({Index}) failed", id);
                row.Error = e.Message;
            }

            rows.Add(row);
        }

        return View(new SearchIndexModel
        {
            Rows = rows,
            ArtistIndexEnabled = await FeatureManager.IsEnabledAsync(FeatureFlags.ArtistIndex),
            StatsSource = DanceStatsManager.Source,
            StatsUpdated = DanceStatsManager.LastUpdate,
        });
    }

    //
    // POST: /Admin/SearchIndex/SetActive
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult SetActive(string id)
    {
        var problem = CheckIndexId(id);
        if (problem != null)
        {
            return BadRequest(problem);
        }

        Logger.LogInformation("Set Search Index: '{Id}'", id);
        SearchService.DefaultId = id;

        _ = DanceStatsManager.LoadFromAzure(Database, id);

        return RedirectToAction(nameof(Index));
    }

    // Why an id can't be made active or cloned to: null when it can. An id with no index at the
    // current schema version (SongIndexExperimental, when only the next version is configured)
    // is configured but has nothing to serve from.
    private string CheckIndexId(string id)
    {
        if (string.IsNullOrEmpty(id) || !SearchService.HasId(id))
        {
            return $"There's no search index '{id}'.";
        }

        return SearchService.GetInfo(id).HasCurrentVersion
            ? null
            : $"'{id}' has no index at the current schema version.";
    }

    //
    // POST: /Admin/SearchIndex/Reset
    // Deletes and recreates the index, empty
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Reset(string id = "default")
    {
        try
        {
            StartAdminTask("ResetIndex");

            var idx = Database.GetSongIndex(id);
            var success = (await idx.ResetIndex()) != null;

            ViewBag.Name = "Reset Index";
            ViewBag.Success = success;
            ViewBag.Message = @"Index Reset";

            return CompleteAdminTask(success, @"Index Reset");
        }
        catch (Exception e)
        {
            return FailAdminTask($"Reset: {e.Message}", e);
        }
    }

    //
    // POST: /Admin/SearchIndex/ReloadAllSongs
    // Re-loads and re-saves every song in the named index in place, streamed via composite
    // key-set pagination (SongIndex.StreamAllSongsAsync) so it has no 100K-row limit the way
    // BatchReloadSongs (which pages with $skip) does. Used to force every row through the write
    // path — e.g. to pick up a new Properties-field compression format or dictionary version on
    // rows that haven't been edited since.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult ReloadAllSongs(string idxName = "default")
    {
        try
        {
            StartAdminTask("ReloadAllSongs");
            AdminMonitor.UpdateTask("ReloadAllSongs");

            var dms = Database.GetTransientService();

            _ = Task.Run(async () =>
            {
                try
                {
                    var idx = dms.GetSongIndex(idxName);
                    var reloaded = 0;
                    var indexBatch = new List<Song>();
                    const int updateBatchSize = 500;

                    async Task FlushBatchAsync()
                    {
                        if (indexBatch.Count == 0) return;
                        await idx.UpdateAzureIndex(indexBatch, dms);
                        indexBatch.Clear();
                    }

                    await foreach (var song in idx.StreamAllSongsAsync())
                    {
                        await idx.RefreshSong(song);
                        reloaded++;

                        indexBatch.Add(song);
                        if (indexBatch.Count >= updateBatchSize)
                            await FlushBatchAsync();

                        if (reloaded % 1000 == 0)
                            AdminMonitor.UpdateTask("Reloading", reloaded);
                    }

                    await FlushBatchAsync();

                    AdminMonitor.CompleteTask(true, $"ReloadAllSongs ({idxName}): Reloaded={reloaded}");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"ReloadAllSongs ({idxName}): Failed={e.Message}");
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
            return FailAdminTask($"ReloadAllSongs ({idxName}): {e.Message}", e);
        }
    }

    //
    // POST: /Admin/SearchIndex/AddFields
    // Adds any fields defined in SongIndex.BuildIndex that the named live index doesn't have yet
    // (e.g. Artists). Adding fields is non-breaking, so this doesn't need a versioned migration.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> AddFields(string idxName = "default")
    {
        try
        {
            StartAdminTask("AddIndexFields");
            var added = await Database.GetSongIndex(idxName).AddMissingIndexFields();
            return CompleteAdminTask(true,
                added.Count == 0
                    ? $"AddIndexFields ({idxName}): index already has every field"
                    : $"AddIndexFields ({idxName}): added {string.Join(", ", added)}");
        }
        catch (Exception e)
        {
            return FailAdminTask($"AddIndexFields ({idxName}): {e.Message}", e);
        }
    }

    //
    // POST: /Admin/SearchIndex/Clone
    // Copies the active index into the index id
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Clone(string id)
    {
        var problem = CheckIndexId(id);
        if (problem != null)
        {
            return BadRequest(problem);
        }

        // CloneIndex resets the target before it reads the active index, so cloning the active
        // index onto itself would empty it
        if (SearchService.GetInfo(id).Id == SearchService.GetInfo("default").Id)
        {
            return BadRequest($"'{id}' is the active index; it can't be cloned onto itself.");
        }

        try
        {
            StartAdminTask("CloneIndex");

            AdminMonitor.UpdateTask("LoadIndex");

            await Database.CloneIndex(id);

            return CompleteAdminTask(true, $"Default index cloned to {id}");
        }
        catch (Exception e)
        {
            return FailAdminTask($"Clone Index ({id}): {e.Message}", e);
        }
    }

    //
    // POST: /Admin/SearchIndex/Update
    // Moves the active index to the next schema version
    // (architecture/runbooks/search-index-breaking-migration.md)
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Update([FromServices] UpdateMessageService updateMessage)
    {
        var bannerSet = false;
        try
        {
            StartAdminTask("UpdateSearchIdx");

            if (SearchService.DefaultId == SearchServiceManager.ExperimentalId)
            {
                Logger.LogInformation("Can't update experimental version, skipping index update");
                ViewBag.Name = "Update Index";
                ViewBag.Success = true;
                ViewBag.Message = "Index is already up to date";
                return CompleteAdminTask(false, @"UpdateSearchIdx");
            }

            if (!SearchService.HasNextVersion || SearchService.NextVersion)
            {
                Logger.LogInformation("No next version or already updated, skipping index update");
                ViewBag.Name = "Update Index";
                ViewBag.Success = true;
                ViewBag.Message = "Index is already up to date";
                return CompleteAdminTask(false, @"UpdateSearchIdx");
            }

            var message = @"We are in the process of upgrading the music4dance.net infrastructure.
                You should still be able to use the site to browse and search but please
                hold off doing any editing or registering an account until this banner disappears
                (reload the page to check status). Thanks!";

            // Not persisted: nothing would clear it if the rebuild died with the process
            _ = updateMessage.Set(message.CleanWhitespace(), persist: false, "UpdateSearchIdx");
            bannerSet = true;

            await Database.UpdateIndex();

            AdminMonitor.UpdateTask("Reloading Stats");

            _ = await DanceStatsManager.LoadFromAzure(Database);

            ViewBag.Name = "Update Index";
            ViewBag.Success = true;
            ViewBag.Message = @"Index Updated";

            return CompleteAdminTask(true, @"UpdateSearchIdx");
        }
        catch (Exception e)
        {
            return FailAdminTask($"Update: {e.Message}", e);
        }
        finally
        {
            // Whatever the outcome, so a failed rebuild doesn't leave the banner up; only when this
            // action put it up, so an admin's own warning survives the early exits
            if (bannerSet)
            {
                _ = updateMessage.Clear("UpdateSearchIdx");
            }
        }
    }
}
