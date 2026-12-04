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
/// The Songs &amp; Tags pages that find or export songs in ways the song search doesn't offer:
/// Admin Search (songs edited by a user in a date range, and batch edits over them), Song Lookup
/// and the full CSV export.
/// </summary>
public class SongsController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<SongsController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Songs/Search
    // GET: /Admin/Songs/Search?EditedBy.UserName=dwgray&EditedBy.From=2015-01-01&EditedBy.To=2015-12-31
    public async Task<ActionResult> Search(AdminSearchModel model)
    {
        ViewBag.Title = "Admin Search";

        if (model.EditedBy.HasSearch)
        {
            var userFilter = SongFilter.Create(false);
            userFilter.User = new UserQuery(model.EditedBy.UserName, include: true, modifier: 'a').Query;
            var options = SongIndex.AzureParmsFromFilter(userFilter);
            var allSongs = await SongIndex.SearchAll(null, options, CruftFilter.AllCruft);
            model.EditedBy.Results = allSongs
                .Select(s => (song: s, ts: s.GetEditTimestamp(
                    model.EditedBy.UserName,
                    model.EditedBy.From.Value,
                    model.EditedBy.To.Value)))
                .Where(t => t.ts.HasValue)
                .OrderByDescending(t => t.ts.Value)
                .Select(t => new EditedBySongResult { Song = t.song, EditedAt = t.ts.Value })
                .ToList();
        }

        return View(model);
    }

    //
    // POST: /Admin/Songs/ModifyBySearch
    // Executes a SongModifier JSON against all songs matched by the EditedBy criteria,
    // using the same background-task infrastructure as BatchAdminModify.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult ModifyBySearch(
        string userName, DateTime? from, DateTime? to, string modifierJson)
    {
        if (string.IsNullOrWhiteSpace(userName) || !from.HasValue || !to.HasValue
            || string.IsNullOrWhiteSpace(modifierJson))
        {
            return RedirectToAction(nameof(Search));
        }

        try
        {
            _ = SongModifier.Build(modifierJson); // validate JSON before starting the task
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Invalid modifier JSON", nameof(modifierJson), ex);
        }

        try
        {
            StartAdminTask("AdminModifyBySearch");
            AdminMonitor.UpdateTask("AdminModifyBySearch");

            var dms = Database.GetTransientService();
            var capturedFrom = from.Value;
            var capturedTo = to.Value;

            _ = Task.Run(async () =>
            {
                try
                {
                    var userFilter = SongFilter.Create(false);
                    userFilter.User = new UserQuery(userName, include: true, modifier: 'a').Query;
                    var searchOptions = dms.SongIndex.AzureParmsFromFilter(userFilter);
                    var succeededSongIds = new List<Guid>();
                    var failedCount = 0;
                    var indexBatch = new List<Song>();
                    const int updateBatchSize = 100;

                    async Task FlushBatchAsync()
                    {
                        if (indexBatch.Count == 0) return;
                        await dms.SongIndex.UpdateAzureIndex(indexBatch, dms);
                        indexBatch.Clear();
                    }

                    await foreach (var song in dms.SongIndex.StreamAll(null, searchOptions, CruftFilter.AllCruft))
                    {
                        if (!song.WasEditedBy(userName, capturedFrom, capturedTo))
                            continue;

                        if (await dms.SongIndex.AdminModifySong(song, modifierJson))
                            succeededSongIds.Add(song.SongId);
                        else
                            failedCount++;

                        indexBatch.Add(song);
                        if (indexBatch.Count >= updateBatchSize)
                            await FlushBatchAsync();
                    }

                    await FlushBatchAsync();

                    AdminMonitor.CompleteTask(true,
                        $"AdminModifyBySearch: Succeeded={succeededSongIds.Count} " +
                        $"({string.Join(",", succeededSongIds)}), " +
                        $"Failed={failedCount}");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"AdminModifyBySearch: Failed={e.Message}");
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
            return FailAdminTask($"AdminModifyBySearch: {e.Message}", e);
        }
    }

    //
    // POST: /Admin/Songs/RefreshBySearch
    // Re-loads each song matched by the EditedBy criteria from its own serialized
    // properties (no edit applied) and re-pushes it to the Azure index, picking up
    // any changes to derived/computed fields since the song was last indexed.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult RefreshBySearch(string userName, DateTime? from, DateTime? to)
    {
        if (string.IsNullOrWhiteSpace(userName) || !from.HasValue || !to.HasValue)
        {
            return RedirectToAction(nameof(Search));
        }

        try
        {
            StartAdminTask("AdminRefreshBySearch");
            AdminMonitor.UpdateTask("AdminRefreshBySearch");

            var dms = Database.GetTransientService();
            var capturedFrom = from.Value;
            var capturedTo = to.Value;

            _ = Task.Run(async () =>
            {
                try
                {
                    var userFilter = SongFilter.Create(false);
                    userFilter.User = new UserQuery(userName, include: true, modifier: 'a').Query;
                    var searchOptions = dms.SongIndex.AzureParmsFromFilter(userFilter);
                    var refreshedSongIds = new List<Guid>();
                    var indexBatch = new List<Song>();
                    const int updateBatchSize = 100;

                    async Task FlushBatchAsync()
                    {
                        if (indexBatch.Count == 0) return;
                        await dms.SongIndex.UpdateAzureIndex(indexBatch, dms);
                        indexBatch.Clear();
                    }

                    await foreach (var song in dms.SongIndex.StreamAll(null, searchOptions, CruftFilter.AllCruft))
                    {
                        if (!song.WasEditedBy(userName, capturedFrom, capturedTo))
                            continue;

                        await dms.SongIndex.RefreshSong(song);
                        refreshedSongIds.Add(song.SongId);

                        indexBatch.Add(song);
                        if (indexBatch.Count >= updateBatchSize)
                            await FlushBatchAsync();
                    }

                    await FlushBatchAsync();

                    AdminMonitor.CompleteTask(true,
                        $"AdminRefreshBySearch: Refreshed={refreshedSongIds.Count} " +
                        $"({string.Join(",", refreshedSongIds)})");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"AdminRefreshBySearch: Failed={e.Message}");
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
            return FailAdminTask($"AdminRefreshBySearch: {e.Message}", e);
        }
    }

    //
    // GET: /Admin/Songs/Lookup
    // Ways to find songs that the song search doesn't offer: recently changed, by editor, by id list
    public ActionResult Lookup()
    {
        return View();
    }

    //
    // GET: /Admin/Songs/ExportCsv
    // Every song that has a sample and a dance, in the customer CSV format
    public async Task<ActionResult> ExportCsv()
    {
        var rawFilter = new RawSearch { ODataFilter = "Sample ne null and Sample ne '.' and DanceTags/any()" };
        var exporter = new PlaylistExport(
            new ExportInfo
            {
                Title = "Full music4dance export",
                Filter = Database.SearchService.GetSongFilter(rawFilter).ToString(),
                Count = -1,
                Description = "Please do not distribute this file publicly and remember to credit music4dance.net in any derived work. " +
                $"Copyright © {DateTime.Now.Year} by music4dance.net",
                IsPremium = true,
                IsSelf = true,
            }, SongIndex, UserManager, TaskQueue);

        var bytes = await exporter.ExportFilteredDances(UserName);
        var stream = new MemoryStream(bytes);

        var dt = DateTime.Now;
        return File(stream, "text/csv", $"songs-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}.csv");
    }
}
