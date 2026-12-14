using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

using System.Net;
using System.Security.Principal;

namespace m4d.Controllers;

public class PlayListController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<PlayListController> logger,
    ServiceHealthManager serviceHealth, RankedSearchService rankedSearch = null,
    FilteredSearchService filteredSearch = null) : DanceMusicController(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backroundTaskQueue, featureManager, logger, serviceHealth)
{
    // The seasonal playlists' ranking, shared with the custom search pages. Tests that never
    // refresh a seasonal playlist leave it out and get an instance of their own.
    private RankedSearchService RankedSearch { get; } =
        rankedSearch ?? new RankedSearchService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RankedSearchService>.Instance);

    // Stored searches with user clauses OData can't decide. The playlist refreshes run in the
    // background, so this is resolved when the controller is made, with a private one as fallback
    private FilteredSearchService FilteredSearch { get; } =
        filteredSearch ?? new FilteredSearchService(Microsoft.Extensions.Logging.Abstractions.NullLogger<FilteredSearchService>.Instance);

    // GET: PlayLists
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public IActionResult Index(PlayListType type = PlayListType.SongsFromSpotify, string user = null)
    {
        var query = Database.PlayLists.Where(p => p.Type == type);
        if (!string.IsNullOrWhiteSpace(user))
            query = query.Where(p => p.User == user);

        var playlists = query
            .ToList()
            .Select(p => new PlayListSummary
            {
                Id = p.Id,
                User = p.User,
                Type = (int)p.Type,
                Name = p.Name,
                Description = p.Description,
                Data1 = string.IsNullOrEmpty(p.Data1) ? null : p.Data1[..Math.Min(p.Data1.Length, 50)],
                Data2 = string.IsNullOrEmpty(p.Data2) ? null : p.Data2[..Math.Min(p.Data2.Length, 50)],
                Created = p.Created,
                Updated = p.Updated,
                Deleted = p.Deleted,
            })
            .ToList();

        var model = new PlayListPageModel
        {
            PlayLists = playlists,
            Type = (int)type,
            FilteredUser = string.IsNullOrWhiteSpace(user) ? null : user,
            Data1Name = PlayList.GetData1Name(type),
            Data2Name = PlayList.GetData2Name(type),
        };

        return Vue3("Playlist Index", "Admin: Playlist list", "playlist", model);
    }

    // GET: PlayLists/Details/5
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public IActionResult Details(string id)
    {
        var result = GetPlaylist(id, out var playList);
        if (HttpStatusCode.OK == result)
        {
            return View(playList);
        }

        return View(playList);
    }

    // GET: PlayLists/Create
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Create()
    {
        return View();
    }

    // POST: PlayLists/Create
    // To protect from overposting attacks, please enable the specific properties you want to bind to, for
    // more details see http://go.microsoft.com/fwlink/?LinkId=317598.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> Create([Bind("Id,User,Type,Tags,Name,Description")]
        PlayList playList)
    {
        if (ModelState.IsValid)
        {
            playList.Created = DateTime.Now;
            playList.Updated = null;
            playList.Deleted = false;
            _ = Database.PlayLists.Add(playList);
            _ = await Database.SaveChanges();
            return RedirectToAction("Index", new { playList.Type });
        }

        return View(playList);
    }

    // GET: PlayLists/Edit/5
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Edit(string id)
    {
        var result = GetPlaylist(id, out var playList);
        if (HttpStatusCode.OK == result)
        {
            return View(playList);
        }

        return View(playList);
    }

    // POST: PlayLists/Edit/5
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> Edit([Bind("Id,User,Type,Data1,Data2,Name,Description")]
        PlayList playList)
    {
        if (ModelState.IsValid)
        {
            Database.Context.Entry(playList).State = EntityState.Modified;
            _ = await Database.SaveChanges();
            return RedirectToAction("Index", new { playList.Type });
        }

        return View(playList);
    }

    // GET: PlayLists/Delete/5
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Delete(string id, string user = null)
    {
        var result = GetPlaylist(id, out var playList);
        if (HttpStatusCode.OK != result)
        {
            ViewBag.errorMessage = $"Playlist {id} not found.";
            return View("Error");
        }

        ViewBag.FilteredUser = user;
        return View(playList);
    }

    // POST: PlayLists/Delete/5
    [HttpPost]
    [ActionName("Delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> DeleteConfirmed(string id, string user = null)
    {
        var playList = await Database.PlayLists.FindAsync(id);
        if (playList != null)
        {
            playList.Deleted = true;
            playList.Updated = DateTime.Now;
            _ = await Database.SaveChanges();
            return RedirectToAction("Index", new { playList.Type, user });
        }

        ViewBag.errorMessage = $"Playlist {id} not found.";
        return View("Error");
    }

    // GET: PlayLists/Undelete/5
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Undelete(string id, string user = null)
    {
        var result = GetPlaylist(id, out var playList);
        if (HttpStatusCode.OK != result)
        {
            ViewBag.errorMessage = $"Playlist {id} not found.";
            return View("Error");
        }

        ViewBag.FilteredUser = user;
        return View(playList);
    }

    // POST: PlayLists/Undelete/5
    [HttpPost]
    [ActionName("Undelete")]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> UndeleteConfirmed(string id, string user = null)
    {
        var playList = await Database.PlayLists.FindAsync(id);
        if (playList != null)
        {
            playList.Deleted = false;
            playList.Updated = DateTime.Now;
            _ = await Database.SaveChanges();
            return RedirectToAction("Index", new { playList.Type, user, showDeleted = true });
        }

        ViewBag.errorMessage = $"Playlist {id} not found.";
        return View("Error");
    }

    // GET: PlayLists/DeleteAll?user=...&type=...
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult DeleteAll(string user, PlayListType type = PlayListType.SongsFromSpotify)
    {
        if (string.IsNullOrWhiteSpace(user))
        {
            return RedirectToAction("Index", new { type });
        }

        return View(GetUserIndex(type, user));
    }

    // POST: PlayLists/DeleteAll
    [HttpPost]
    [ActionName("DeleteAll")]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> DeleteAllConfirmed(string user, PlayListType type = PlayListType.SongsFromSpotify)
    {
        if (string.IsNullOrWhiteSpace(user))
        {
            return RedirectToAction("Index", new { type });
        }

        var playlists = await Database.PlayLists
            .Where(p => p.User == user && p.Type == type && !p.Deleted)
            .ToListAsync();

        var now = DateTime.Now;
        foreach (var playlist in playlists)
        {
            playlist.Deleted = true;
            playlist.Updated = now;
        }

        _ = await Database.SaveChanges();
        return RedirectToAction("Index", new { type, user });
    }

    // GET: PlayLists
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<IActionResult> Statistics()
    {
        return View(await GetStatistics());
    }

    private async Task<List<PlaylistMetadata>> GetStatistics()
    {
        await SpotifyAuthorization();

        var spotify = MusicService.GetService(ServiceType.Spotify);
        return await MusicServiceManager.GetPlaylists(spotify, User);
    }

    // GET: Update
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> Update(string id)
    {
        var principal = User;

        // Validate before taking the AdminMonitor slot so a bad or deleted id doesn't leak it
        var playlist = SafeLoadPlaylist(id, Database);
        if (playlist.Deleted)
        {
            return RedirectToAction("Index", new { playlist.Type });
        }

        var user = await Database.FindUser(playlist.User);
        var email = user.Email;

        await SpotifyAuthorization();

        if (!AdminMonitor.StartTask("UpdatePlayList"))
        {
            throw new AdminTaskException(
                "UpdatePlaylist failed to start because there is already an admin task running");
        }

        var dms = Database.GetTransientService();

        // Match songs & update
        _ = Task.Run(
            async () => // Intentionally not awaited; progress is reported through AdminMonitor
            {
                try
                {
                    var result = await DoUpdate(id, email, dms, principal);
                    AdminMonitor.CompleteTask(!result.Failed, result.Message);
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"UpdatePlayList  failed: {e.Message}");
                }
                finally
                {
                    dms.Dispose();
                }
            });

        return RedirectToAdminStatus();
    }

    // GET: UpdateAll
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> UpdateAll(PlayListType type = PlayListType.SongsFromSpotify)
    {
        if (!AdminMonitor.StartTask("UpdateAllPlayLists"))
        {
            throw new AdminTaskException(
                "UpdateAllPlayLists failed to start because there is already an admin task running");
        }

        try
        {
            await SpotifyAuthorization();
            await UpdateAllBase(type, User);
        }
        catch (Exception e)
        {
            AdminMonitor.CompleteTask(false, $"UpdateAll Playlists failed to start: {e.Message}", e);
            throw;
        }

        return RedirectToAdminStatus();
    }

    // Called by the playlist Logic Apps, whose HTTP *polling trigger* fires a run only on a
    // 200 - a 202 means "no new data" and the run is skipped - so success must stay 200 even though
    // the work is only started here. Returning as soon as the work is started keeps the call inside
    // the Logic App's timeout; poll UpdateBatchStatus for the outcome. Any 4xx (e.g. 409 when
    // another admin task holds the AdminMonitor slot) shows as a failed trigger.
    //
    // SpotifyFromSearch writes to the music4dance Spotify account's playlists as the stored
    // service account (see architecture/music-services/spotify-playlist-automation.md), and
    // returns 424 when that isn't connected. seasonal=false limits it to the playlists that
    // aren't seasonal (the per-dance top-N lists), seasonal=true to the Holiday/Halloween ones.
    [AllowAnonymous]
    public async Task<IActionResult> UpdateBatch(
        PlayListType type = PlayListType.SongsFromSpotify, bool? seasonal = null,
        [FromServices] ServiceAccountMonitor serviceAccountMonitor = null)
    {
        if (!TokenRequirement.Authorize(Request, Configuration))
        {
            return Unauthorized(new { success = false, reason = "Unauthorized access" });
        }

        if (type != PlayListType.SongsFromSpotify && type != PlayListType.SpotifyFromSearch)
        {
            return BadRequest(
                new { success = false, reason = $"UpdateBatch doesn't support playlist type {type}" });
        }

        if (seasonal != null && type != PlayListType.SpotifyFromSearch)
        {
            return BadRequest(
                new { success = false, reason = "seasonal only applies to SpotifyFromSearch" });
        }

        ServiceAccountPrincipal principal = null;
        if (type == PlayListType.SpotifyFromSearch)
        {
            principal = serviceAccountMonitor?.SpotifyPrincipal;
            var connection = principal == null ? null : await principal.Store.Get(ServiceType.Spotify);
            if (connection?.IsValid != true)
            {
                return StatusCode(
                    StatusCodes.Status424FailedDependency,
                    new
                    {
                        success = false,
                        reason = connection == null
                            ? "The Spotify service account isn't connected"
                            : "The Spotify service account needs to be reconnected"
                    });
            }
        }

        if (!AdminMonitor.StartTask("UpdateAllPlayLists"))
        {
            return Conflict(
                new { success = false, reason = "Another Admin Task is already running" });
        }

        try
        {
            await UpdateAllBase(
                type, principal,
                seasonal == null ? null : p => p.IsSeasonal == seasonal,
                serviceAccountMonitor, scheduled: true);
        }
        catch (Exception e)
        {
            AdminMonitor.CompleteTask(false, $"UpdateBatch failed to start: {e.Message}", e);
            throw;
        }

        return Ok(new { success = true, reason = "Kicked off Update Batch" });
    }

    [AllowAnonymous]
    public IActionResult UpdateBatchStatus()
    {
        if (!TokenRequirement.Authorize(Request, Configuration))
        {
            return Unauthorized(new { success = false, reason = "Unauthorized access" });
        }

        var status = AdminMonitor.Status;
        return Ok(new { status.IsRunning, status.Succeeded, status.Status });
    }

    // GET: BulkCreate
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> BulkCreate([FromServices] IFileProvider fileProvider,
        BulkCreateFlavor flavor = BulkCreateFlavor.TopN)
    {
        await SpotifyAuthorization();

        var spotify = MusicService.GetService(ServiceType.Spotify);
        var oldS = (await MusicServiceManager.GetPlaylists(spotify, User)).ToDictionary(
            p => p.Name,
            p => new PlaylistMetadata { Id = p.Id, Name = p.Name });
        var oldM = Database.PlayLists.Where(p => p.Type == PlayListType.SpotifyFromSearch)
            .Where(p => p.Name != null).ToDictionary(p => p.Name, p => p);

        switch (flavor)
        {
            case BulkCreateFlavor.TopN:
                await BulkCreateTopN(oldS, oldM, fileProvider);
                break;
            case BulkCreateFlavor.Holiday:
            case BulkCreateFlavor.Halloween:
                await BulkCreateHoliday(oldS, oldM, fileProvider, flavor.ToString().ToLower());
                break;
        }

        _ = await Database.SaveChanges();

        return RedirectToAction("Index", new { type = PlayListType.SpotifyFromSearch });
    }

    // scheduled: called by a Logic App rather than an admin watching the status page, so failures
    // are logged and, past PlaylistBatchPolicy's threshold, emailed
    private async Task UpdateAllBase(PlayListType type, IPrincipal user = null,
        Func<PlayList, bool> filter = null, ServiceAccountMonitor serviceAccountMonitor = null,
        bool scheduled = false)
    {
        var playlists = Database.PlayLists.Where(p => p.Type == type && !p.Deleted).ToList()
            .Where(p => filter == null || filter(p)).ToList();
        var emailMap = await UserEmail(playlists);

        var dms = Database.GetTransientService();
        _ = Task.Run(
            async () => // Intentionally not awaited; progress is reported through AdminMonitor
            {
                try
                {
                    var results = new List<PlaylistUpdateResult>();
                    var skipped = new List<string>();
                    var notFound = new List<PlayList>();
                    var searchDown = false;

                    var i = 0;
                    foreach (var playlist in playlists)
                    {
                        var id = playlist.Id;
                        // Only a SongsFromSpotify import needs its owner (the songs are added as
                        // them); SpotifyFromSearch writes as the principal it was given
                        string email = null;
                        if (type == PlayListType.SongsFromSpotify && !emailMap.TryGetValue(playlist.User, out email))
                        {
                            skipped.Add(id);
                            i += 1;
                            continue;
                        }

                        try
                        {
                            results.Add(await DoUpdate(id, email, dms, user));
                        }
                        catch (PlaylistNotFoundException) when (type == PlayListType.SongsFromSpotify)
                        {
                            // DoUpdate loaded it into dms, so Find returns the tracked entity
                            // without another query
                            notFound.Add(await dms.PlayLists.FindAsync(id));
                            results.Add(PlaylistUpdateResult.NotFound($"UpdateSongsFromSpotify {id}: Not found on Spotify"));
                        }

                        AdminMonitor.UpdateTask($"Playlist {id}", i);
                        i += 1;

                        // Every remaining playlist would fail the same way; ServiceHealth has
                        // already emailed about the outage itself
                        if (results[^1].Outcome == PlaylistUpdateOutcome.SearchUnavailable)
                        {
                            searchDown = true;
                            break;
                        }
                    }

                    var counts = PlaylistBatchCounts.From(results, skipped.Count);
                    var missing = notFound.Count == 0
                        ? ""
                        : $", {await ApplyMissingPlaylistPolicy(dms, notFound, counts.Attempted)}";

                    var summary = searchDown
                        ? $"Stopped after {counts.Attempted} of {playlists.Count} playlists: the search service is unavailable"
                        : counts.Summary;
                    var problem = searchDown || PlaylistBatchPolicy.ShouldAlert(type, counts);
                    var failed = results.Where(r => r.Failed).Select(r => r.Message).ToList();

                    AdminMonitor.CompleteTask(
                        !problem,
                        $"{summary}. Results: {string.Join("\t", results.Select(r => r.Message))}, " +
                        $"Skipped: {string.Join("\t", skipped)}{missing}");

                    if (failed.Count > 0 || skipped.Count > 0)
                    {
                        Logger.LogWarning(
                            "Playlist batch {Type}: {Summary}. Failed: {Failed}. Skipped: {Skipped}",
                            type, summary, string.Join(" | ", failed), string.Join(", ", skipped));
                    }

                    if (scheduled && problem)
                    {
                        await AlertBatchFailure(type,
                            searchDown ? "stopped" : "had failures",
                            searchDown
                                ? $"{summary}. None of the rest were attempted. Rerun the batch once the search service is back."
                                : $"{summary}.\n\nFailed:\n{string.Join("\n", failed)}" +
                                  (skipped.Count == 0 ? "" : $"\n\nSkipped (owner not found):\n{string.Join("\n", skipped)}"));
                    }
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(
                        false, $"UpdateAll Playlists failed: {e.Message}");
                    Logger.LogError(e, "Playlist batch {Type} failed", type);

                    if (scheduled && e is not SpotifyAuthExpiredException)
                    {
                        await AlertBatchFailure(type, "stopped", $"The batch stopped: {e.Message}");
                    }

                    // The service account's token was rejected (and marked invalid): alert now
                    // rather than at the next songstats run
                    if (e is SpotifyAuthExpiredException && serviceAccountMonitor != null)
                    {
                        await CheckServiceAccount(serviceAccountMonitor);
                    }
                }
                finally
                {
                    dms.Dispose();
                }
            });
    }

    // Soft-deletes SongsFromSpotify playlists that have stayed missing on Spotify (see
    // MissingPlaylistPolicy) and returns a summary for the batch status
    private async Task<string> ApplyMissingPlaylistPolicy(
        DanceMusicCoreService dms, IReadOnlyCollection<PlayList> notFound, int attempted)
    {
        var now = DateTime.Now;
        var outcome = MissingPlaylistPolicy.Apply(notFound, attempted, now);

        if (outcome.MassFailure)
        {
            var firstDeletion = notFound.Where(p => !p.Deleted).Min(p => p.NotFoundSince)
                + MissingPlaylistPolicy.MassFailureGracePeriod;
            Logger.LogError(
                "Playlist batch: {NotFound} of {Attempted} SongsFromSpotify playlists were not found on Spotify, " +
                "more than dead playlists usually account for. Check the Spotify connection. Any still missing " +
                "after {Days} days will be marked deleted, the first on {FirstDeletion:d}. Ids: {Ids}",
                notFound.Count, attempted, MissingPlaylistPolicy.MassFailureGracePeriod.Days, firstDeletion,
                string.Join(", ", notFound.Select(p => p.Id)));
        }

        foreach (var playlist in outcome.Deleted)
        {
            Logger.LogWarning(
                "Playlist batch: marked SongsFromSpotify playlist {Id} ({Name}) deleted, not found on Spotify since {Since}",
                playlist.Id, playlist.Name, playlist.NotFoundSince);
        }

        _ = await dms.SaveChanges();

        return $"Not found: {notFound.Count} of {attempted}{(outcome.MassFailure ? " (too many, see the error log)" : "")} " +
            $"({outcome.Started.Count} new, {outcome.Deleted.Count} marked deleted)";
    }

    // A rejected service-account token isn't sent here: CheckServiceAccount emails about that one
    private async Task AlertBatchFailure(PlayListType type, string what, string details)
    {
        var guide = type == PlayListType.SpotifyFromSearch
            ? "architecture/runbooks/spotify-from-search-maintenance.md (\"a scheduled refresh had failures\")"
            : "architecture/music-services/spotify-playlist-automation.md (\"Failures are reported\"); " +
              "when every import fails, check the Spotify connection first";
        try
        {
            if (ServiceHealth != null)
            {
                _ = await ServiceHealth.SendNotificationAsync(
                    HealthNotificationKind.ScheduledTaskFailed,
                    $"The scheduled {type} playlist update {what}",
                    $"{details}\n\nThe playlists that failed weren't updated. See {guide}, and rerun " +
                    "the batch from its Logic App or /PlayList once the cause is fixed.");
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Unable to send the playlist batch alert");
        }
    }

    private async Task CheckServiceAccount(ServiceAccountMonitor serviceAccountMonitor)
    {
        try
        {
            _ = await serviceAccountMonitor.CheckSpotify();
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Spotify service account check failed");
        }
    }

    private async Task BulkCreateTopN(IReadOnlyDictionary<string, PlaylistMetadata> oldS,
        IReadOnlyDictionary<string, PlayList> oldM, IFileProvider fileProvider)
    {
        foreach (var ds in Database.DanceStats.Dances)
        {
            var dt = ds.DanceType;
            if (dt == null || ds.SongCount < 25)
            {
                continue;
            }

            _ = oldS.TryGetValue(ds.DanceName, out var metadata);
            var m4dExists = oldM.ContainsKey(ds.DanceName);

            if (metadata != null && m4dExists)
            {
                continue;
            }

            // Build name and description
            var name = ds.DanceName;
            var count = 100;

            if (ds.SongCount < 25)
            {
                count = 25;
            }
            else if (ds.SongCount < 50)
            {
                count = 50;
            }

            var description = $"{count} most popular {name} songs from music4dance.net";

            var search = Database.SearchService.GetSongFilter();
            search.Dances = ds.DanceId;
            search.SortOrder = "Dances";
            search.Tags = "-Fake:Tempo";

            Logger.LogInformation($"BulkCreateTopN: {name}, {description}, {search}");

            metadata ??= await MusicServiceManager.CreatePlaylist(
                    MusicService.GetService(ServiceType.Spotify), User,
                    await GetLoginKey("Spotify"), name, description,
                    fileProvider);

            if (metadata == null)
            {
                Logger.LogError($"BulkCreateTopN:Unable to create playlist {name}");
                continue;
            }

            if (m4dExists)
            {
                continue;
            }

            var playlist = Database.PlayLists.Find(metadata.Id);
            var exists = playlist != null;

            if (!exists)
            {
                playlist = new PlayList();
            }

            playlist.Type = PlayListType.SpotifyFromSearch;
            playlist.Id = metadata.Id;
            playlist.Name = name;
            playlist.Description = description;
            playlist.Search = search.ToString();
            playlist.Count = count;
            playlist.Created = DateTime.Now;
            playlist.Updated = DateTime.Now;
            playlist.User = UserName;

            if (!exists)
            {
                _ = Database.PlayLists.Add(playlist);
            }

        }
    }

    private async Task BulkCreateHoliday(IReadOnlyDictionary<string, PlaylistMetadata> oldS,
        IReadOnlyDictionary<string, PlayList> oldM, IFileProvider fileProvider, string occassion)
    {
        var custom = CustomSearch.Find(occassion)
            ?? throw new ArgumentOutOfRangeException(nameof(occassion), occassion, "Not a custom search");
        var title = custom.Title;

        foreach (var ds in Database.DanceStats.Dances)
        {
            var dt = ds.DanceType;
            if (dt == null || ds.SongCount < 25)
            {
                continue;
            }

            // The name is what ties the playlist to its page: see CustomSearch.FromPlaylistName
            var name = custom.PlaylistName(ds.DanceName);

            _ = oldS.TryGetValue(name, out var metadata);
            var m4dExists = oldM.ContainsKey(name);

            if (metadata != null && m4dExists)
            {
                continue;
            }

            var description = $"{ds.DanceName} Dance {title} songs from music4dance.net";

            var search = Database.SearchService.GetSongFilter().CreateCustomSearchFilter(occassion, ds.DanceName);

            Logger.LogInformation($"BulkCreate{title}: {name}, {description}, {search}");

            metadata ??= await MusicServiceManager.CreatePlaylist(
                MusicService.GetService(ServiceType.Spotify),
                User, await GetLoginKey("Spotify"), name, description,
                fileProvider);

            if (metadata == null)
            {
                Logger.LogError($"BulkCreate{title}:Unable to create playlist {name}");
                continue;
            }

            if (m4dExists)
            {
                continue;
            }

            var playlist = Database.PlayLists.Find(metadata.Id);
            var exists = playlist != null;

            if (!exists)
            {
                playlist = new PlayList();
            }

            playlist.Type = PlayListType.SpotifyFromSearch;
            playlist.Id = metadata.Id;
            playlist.Name = name;
            playlist.Description = description;
            playlist.Search = search.ToString();
            playlist.Count = -1;
            playlist.Created = DateTime.Now;
            playlist.Updated = DateTime.Now;
            playlist.User = UserName;

            if (!exists)
            {
                _ = Database.PlayLists.Add(playlist);
            }
        }
    }

    private async Task<PlaylistUpdateResult> DoUpdate(string id, string email, DanceMusicCoreService dms,
        IPrincipal principal)
    {
        var playlist = SafeLoadPlaylist(id, dms);
        return playlist.Type switch
        {
            PlayListType.SongsFromSpotify => await UpdateSongsFromSpotify(playlist, email, dms),
            PlayListType.SpotifyFromSearch => await UpdateSpotifyFromSearch(playlist, dms, principal),
            _ => PlaylistUpdateResult.Failure($"Playlist {id} unsupported type - {playlist.Type}"),
        };
    }

    private async Task<PlaylistUpdateResult> UpdateSongsFromSpotify(PlayList playlist, string email,
        DanceMusicCoreService dms)
    {
        try
        {
            var spl = await LoadServicePlaylist(playlist, email, MusicServiceManager);
            if (spl == null)
            {
                return PlaylistUpdateResult.Failure($"UpdateSongsFromSpotify {playlist.Id}: Unable to load playlist");
            }

            if (playlist.NotFoundSince != null)
            {
                // Back on Spotify, so stop the MissingPlaylistPolicy clock
                playlist.NotFoundSince = null;
                _ = await dms.SaveChanges();
            }

            var tracks = spl.Tracks;
            var renamed = playlist.Name != spl.Name || playlist.Description != spl.Description;
            playlist.Name = spl.Name;
            playlist.Description = spl.Description;

            var oldTrackIds = playlist.SongIds;
            if (oldTrackIds != null)
            {
                tracks = [.. tracks.Where(t => t.TrackId != null && !oldTrackIds.Contains(t.TrackId))];
            }

            if (tracks.Count == 0)
            {
                // No songs to commit, so save a new name or description here or it's lost
                if (renamed)
                {
                    _ = await dms.SaveChanges();
                }
                return PlaylistUpdateResult.Unchanged($"UpdateSongsFromSpotify {playlist.Id}: Empty Playlist");
            }

            var (danceTags, songTags) = playlist.SplitTags();
            var newSongs = await dms.SongIndex.SongsFromTracks(
                await dms.FindUser(playlist.User), tracks, danceTags, songTags, playlist.Id);

            // A track that makes no song (no title or no artist) is recorded as seen, or every
            // later run would find it "new" again and count the playlist as updated
            var unusable = UnusableTrackIds(tracks, newSongs);
            if (unusable.Count > 0)
            {
                _ = playlist.AddSongs(unusable);
                _ = await dms.SaveChanges();
            }

            if (newSongs.Count == 0)
            {
                if (renamed && unusable.Count == 0)
                {
                    _ = await dms.SaveChanges();
                }
                return PlaylistUpdateResult.Unchanged(
                    $"UpdateSongsFromSpotify {playlist.Id}: No new tracks that make songs");
            }

            AdminMonitor.UpdateTask("Starting Merge");
            var results = await dms.SongIndex.MatchSongs(
                newSongs, DanceMusicCoreService.MatchMethod.Merge);
            var succeeded = await CommitCatalog(
                dms,
                new Review { PlayList = playlist.Id, Merge = results },
                await dms.FindUser(playlist.User));
            return PlaylistUpdateResult.Updated($"UpdateSongsFromSpotify {playlist.Id}: Succeeded with {succeeded} songs.");
        }
        // The playlist itself missing goes to the batch, which decides with MissingPlaylistPolicy;
        // a 404 anywhere else is an ordinary failure
        catch (Exception e) when (e is not PlaylistNotFoundException)
        {
            // The batch summary keeps only the message; log the exception so the stack trace
            // reaches the production logs
            Logger.LogWarning(e, "UpdateSongsFromSpotify {PlaylistId} failed", playlist.Id);
            return PlaylistUpdateResult.Failure($"UpdateSongsFromSpotify {playlist.Id}: Failed={e.Message}");
        }
    }

    private async Task<PlaylistUpdateResult> UpdateSpotifyFromSearch(PlayList playlist,
        DanceMusicCoreService dms,
        IPrincipal principal)
    {
        try
        {
            var spotify = MusicService.GetService(ServiceType.Spotify);
            var count = playlist.Count == -1 ? 100 : playlist.Count;

            // Check if search service is available
            if (!ServiceHealth.IsServiceHealthy("SearchService"))
            {
                Logger.LogWarning("UpdateSpotifyFromSearch requested but SearchService is unavailable");
                return PlaylistUpdateResult.SearchUnavailable($"UpdateSpotifyFromSearch {playlist.Id}: Search service unavailable");
            }

            IReadOnlyList<Song> songs;
            try
            {
                songs = await FindPlaylistSongs(playlist, dms, count);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Azure Search service is unavailable") ||
                                                       ex.Message.Contains("Client registration requires a TokenCredential"))
            {
                Logger.LogError(ex, "Search service unavailable in UpdateSpotifyFromSearch");
                ServiceHealth.MarkUnavailable("SearchService", $"Client error: {ex.Message}");
                return PlaylistUpdateResult.SearchUnavailable($"UpdateSpotifyFromSearch {playlist.Id}: Search service unavailable");
            }

            if (songs.Count == 0)
            {
                // BulkCreateHoliday's 25-song gate counts all of a dance's songs, not its seasonal
                // ones, so a seasonal search can come up empty by design; a Top 100 one shouldn't
                return playlist.IsSeasonal
                    ? PlaylistUpdateResult.Unchanged(
                        $"UpdateSpotifyFromSearch {playlist.Id}: Empty Playlist (no seasonal songs on Spotify)")
                    : PlaylistUpdateResult.Failure($"UpdateSpotifyFromSearch {playlist.Id}: Empty Playlist");
            }

            var tracks = songs.Select(s => s.GetPurchaseId(ServiceType.Spotify));
            if (await MusicServiceManager.SetPlaylistTracks(spotify, principal, playlist.Id, tracks))
            {
                playlist.Updated = DateTime.Now;
                _ = await dms.SaveChanges();
                return PlaylistUpdateResult.Updated($"UpdateSpotifyFromSearch {playlist.Id}: Succeeded");
            }

            return PlaylistUpdateResult.Failure($"UpdateSpotifyFromSearch {playlist.Id}: Failed to set playlist");
        }
        catch (Exception e) when (e is not SpotifyAuthExpiredException)
        {
            // A rejected refresh token fails every playlist the same way, so that one propagates
            // and ends the batch
            return PlaylistUpdateResult.Failure($"UpdateSpotifyFromSearch {playlist.Id}: Failed={e.Message}");
        }
    }

    /// <summary>
    /// The songs a SpotifyFromSearch playlist should hold, best first. A seasonal playlist that
    /// CustomSearch.FromPlaylistName recognizes (e.g. "Holiday Salsa") mirrors its custom search
    /// page: the same ranking, keeping the songs that are on Spotify, and its stored Search is
    /// ignored. Every other playlist runs its stored Search, sorted by dance votes.
    /// </summary>
    private async Task<IReadOnlyList<Song>> FindPlaylistSongs(PlayList playlist,
        DanceMusicCoreService dms, int count)
    {
        var custom = CustomSearch.FromPlaylistName(playlist.Name);
        if (custom != null)
        {
            return await RankedSearch.CustomSearchTop(dms.SongIndex, custom.Value.Search,
                custom.Value.Dance, count, s => s.GetPurchaseId(ServiceType.Spotify) != null);
        }

        var filter = dms.SearchService.GetSongFilter(playlist.Search);

        // Override sort order to fix incorrect sort orders
        if (filter.IsRaw)
        {
            // For RawSearch filters, modify the SortFields directly
            if (filter.IsSingleDance)
            {
                // Single dance: sort by specific dance votes
                var danceId = filter.RawDanceQuery.DanceIds.FirstOrDefault();
                filter.SortOrder = !string.IsNullOrEmpty(danceId)
                    ? $"dance_{danceId}/Votes desc"
                    : "dance_ALL/Votes desc";
            }
            else
            {
                // Multiple or no specific dances: sort by all dances
                filter.SortOrder = "dance_ALL/Votes desc";
            }
        }
        else
        {
            // For SongFilter, override the SortOrder property
            filter.SortOrder = "Dances";
        }

        filter.Purchase = MusicService.GetService(ServiceType.Spotify).CID.ToString();

        // A stored search's "me" is the playlist's owner
        var userFilter = filter.UserFilter;
        if (userFilter.HasIdentity)
        {
            filter.User = userFilter.MapUsers(u =>
                string.Equals(u, UserQuery.IdentityUser, StringComparison.OrdinalIgnoreCase) ? playlist.User : u).ToString();
        }

        // Background refreshes don't read the UserVotesFilter flag: without it the vote clauses
        // are tested in memory, which finds the same songs
        var predicate = filter.PostPredicate(dms);
        if (predicate != null)
        {
            var request = FilteredSearchRequest.Create(filter.AzureSearchText,
                dms.SongIndex.AzureParmsFromFilter(filter, count, appliesPredicate: true),
                filter.CruftFilter, predicate.Key, predicate.Test, predicate.Users);
            var page = await FilteredSearch.SearchFrom(dms.SongIndex, request, 0, count);
            return [.. page.Songs];
        }

        var sr = await dms.SongIndex.Search(filter, count);
        return [.. sr.Songs];
    }

    // GET: Restore
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> Restore(string id)
    {
        // Validate before taking the AdminMonitor slot so a bad or deleted id doesn't leak it
        var playlist = SafeLoadPlaylist(id, Database);
        if (playlist.Deleted)
        {
            return RedirectToAction("Index", new { playlist.Type });
        }

        var user = await Database.FindUser(playlist.User);
        var email = user.Email;

        if (!AdminMonitor.StartTask("RestorePlayList"))
        {
            throw new AdminTaskException(
                "RestorePlaylist failed to start because there is already an admin task running");
        }

        // Match songs & update
        var dms = Database.GetTransientService();
        _ = Task.Run(
            async () => // Intentionally not awaited; progress is reported through AdminMonitor
            {
                try
                {
                    var result = await DoRestore(
                        id, email, dms, MusicServiceManager);
                    AdminMonitor.CompleteTask(true, result);
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"BatchMusicService: Failed={e.Message}");
                }
                finally
                {
                    dms.Dispose();
                }
            });

        return RedirectToAdminStatus();
    }

    // GET: RestoreAll
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> RestoreAll()
    {
        if (!AdminMonitor.StartTask("RestoreAllPlayLists"))
        {
            throw new AdminTaskException(
                "RestoreAllPlayLists failed to start because there is already an admin task running");
        }

        // TODO:  This code is identical to the code in updateallbase except for the actual DoUpdate/DoRestore call, should be able to do better..
        List<PlayList> playlists;
        Dictionary<string, string> emailMap;
        try
        {
            playlists = [.. Database.PlayLists
                .Where(p => string.IsNullOrEmpty(p.Data2) && p.Updated != null && !p.Deleted)];
            emailMap = await UserEmail(playlists);
        }
        catch (Exception e)
        {
            AdminMonitor.CompleteTask(false, $"RestoreAll Playlists failed to start: {e.Message}", e);
            throw;
        }

        var dms = Database.GetTransientService();
        _ = Task.Run(
            async () => // Intentionally not awaited; progress is reported through AdminMonitor
            {
                try
                {
                    var results = new List<string>();
                    var failures = new List<string>();

                    var i = 0;
                    foreach (var playlist in playlists)
                    {
                        var id = playlist.Id;
                        if (emailMap.TryGetValue(playlist.User, out var email))
                        {
                            try
                            {
                                results.Add(
                                    await DoRestore(id, email, dms, MusicServiceManager));
                                AdminMonitor.UpdateTask($"Playlist {id}", i);
                            }
                            catch (Exception)
                            {
                                failures.Add(id);
                            }
                        }
                        else
                        {
                            failures.Add(id);
                        }

                        i += 1;
                    }

                    AdminMonitor.CompleteTask(
                        true,
                        $"Results: {string.Join("\t", results)}, Failures: {string.Join("\t", failures)}");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(
                        false, $"RestoreAll Playlists failed: {e.Message}");
                }
                finally
                {
                    dms.Dispose();
                }
            });

        return RedirectToAdminStatus();
    }

    private async Task<Dictionary<string, string>> UserEmail(IEnumerable<PlayList> playlists)
    {
        var map = new Dictionary<string, string>();
        foreach (var playlist in playlists)
        {
            if (!map.ContainsKey(playlist.User))
            {
                var user = await Database.FindUser(playlist.User);
                if (user != null)
                {
                    map[playlist.User] = user.Email;
                }
            }
        }

        return map;
    }

    private PlayListIndex GetIndex(PlayListType type, bool showDeleted = false)
    {
        return new()
        {
            Type = type,
            ShowDeleted = showDeleted,
            PlayLists = [.. Database.PlayLists.Where(p => p.Type == type && p.Deleted == showDeleted).OrderBy(p => p.User)]
        };
    }

    private PlayListIndex GetUserIndex(PlayListType type, string user, bool showDeleted = false)
    {
        return new()
        {
            Type = type,
            ShowDeleted = showDeleted,
            FilteredUser = user,
            PlayLists = [.. Database.PlayLists.Where(p => p.Type == type && p.User == user && p.Deleted == showDeleted).OrderBy(p => p.Id)]
        };
    }

    private static async Task<string> DoRestore(string id, string email,
        DanceMusicCoreService dms,
        MusicServiceManager serviceManager)
    {
        try
        {
            var playlist = SafeLoadPlaylist(id, dms);
            if (playlist.Type != PlayListType.SongsFromSpotify)
            {
                throw new Exception(
                    $"Playlist {id} not restored: Unsupported type {playlist.Type}");
            }

            var spl = await LoadServicePlaylist(playlist, email, serviceManager) ?? throw new Exception(
                    $"Playlist {id} not restored: LoadServicePlaylist returned NULL");
            var tracks = spl.Tracks;

            if (tracks.Count == 0)
            {
                throw new Exception($"No new tracks for playlist {playlist.Id}");
            }

            var songs = new List<Song>();
            var service = MusicService.GetService(ServiceType.Spotify);
            foreach (var track in tracks)
            {
                var song = await dms.SongIndex.GetSongFromService(service, track.TrackId);
                if (song?.FindModified(playlist.User) != null)
                {
                    songs.Add(song);
                }
            }

            _ = playlist.AddSongs(songs.Select(s => s.GetPurchaseId(service.Id)));
            _ = await dms.SaveChanges();

            return $"Restore PlayList {playlist.Id} with {songs.Count} songs.  ";
        }
        catch (Exception e)
        {
            throw new Exception($"Restore Playlist {id}: Failed={e.Message}", e);
        }
    }

    /// <summary>
    /// The ids of <paramref name="tracks"/> that didn't become one of <paramref name="songs"/>
    /// (SongsFromTracks drops a track with no title or no artist).
    /// </summary>
    internal static List<string> UnusableTrackIds(IEnumerable<ServiceTrack> tracks, IEnumerable<Song> songs)
    {
        var made = songs
            .Select(song => song.GetPurchaseId(ServiceType.Spotify))
            .Where(id => id != null)
            .ToHashSet();
        return [.. tracks
            .Select(track => track.TrackId)
            .Where(id => id != null && !made.Contains(id))
            .Distinct()];
    }

    private static PlayList SafeLoadPlaylist(string id, DanceMusicCoreService dms)
    {
        // Load the playlist object
        if (id == null)
        {
            throw new ArgumentNullException(nameof(id));
        }

        var playList = dms.PlayLists.Find(id) ?? throw new ArgumentOutOfRangeException(nameof(id));
        return playList;
    }


    private static async Task<GenericPlaylist> LoadServicePlaylist(PlayList playList, string email,
        MusicServiceManager serviceManager)
    {
        var service = MusicService.GetService(ServiceType.Spotify);

        var url = (service?.BuildPlayListLink(playList, playList.User, email)) ?? throw new ArgumentOutOfRangeException(
                nameof(playList.Type),
                $@"Playlists of type ${playList.Type} not not yet supported.");
        return await serviceManager.LookupPlaylist(service, url, playList.SongIdList);
    }

    private HttpStatusCode GetPlaylist(string id, out PlayList playList)
    {
        playList = null;

        if (id == null)
        {
            return HttpStatusCode.BadRequest;
        }

        playList = Database.PlayLists.Find(id);
        if (playList == null)
        {
            return HttpStatusCode.NotFound;
        }

        return HttpStatusCode.OK;
    }


    private async Task SpotifyAuthorization()
    {
        var authResult = await HttpContext.AuthenticateAsync();
        _ = await AdmAuthentication.GetServiceAuthorization(
            Configuration, ServiceType.Spotify, User,
            authResult);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Database.Dispose();
        }

        base.Dispose(disposing);
    }
}
