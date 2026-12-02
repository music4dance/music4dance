using m4d.Areas.Identity;
using m4d.Configuration;
using m4d.Security;
using m4d.Services;
using m4d.Services.Diagnostics;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using m4dModels;
using m4dModels.Utilities;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement;

using System.Globalization;
using System.Net;
using System.Net.Mime;
using System.Security.Claims;
using System.Text;

namespace m4d.Controllers;

public class Review
{
    public string PlayList { get; set; }
    public IList<LocalMerger> Merge { get; set; }
    /// <summary>
    /// The username attributed to this upload (from the TSV USER column or the logged-in admin).
    /// Stored here so CommitPreview can set ViewBag.UserName without needing it as a form parameter.
    /// </summary>
    public string UserName { get; set; }
    /// <summary>
    /// Populated by PreviewUploadCatalog: the fully-merged songs ready to save.
    /// CommitPreview calls SaveSongs on this list directly, then clears it to free memory.
    /// </summary>
    public IList<Song> Songs { get; set; }
}

public class SetupDiagnosticsAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        // Set up static diagnostic data before the action executes
        if (context.Controller is AdminController controller)
        {
            controller.SetupDiagnosticAttributes();
        }
    }

    public override void OnResultExecuting(ResultExecutingContext context)
    {
        // Set up GC/dump data after action completes, but only for Diagnostics view
        // and only if not already set by the action
        if (context.Result is ViewResult viewResult &&
            (viewResult.ViewName == "Diagnostics" || viewResult.ViewName == null && context.RouteData.Values["action"]?.ToString() == "Diagnostics") &&
            context.Controller is AdminController controller)
        {
            controller.ViewBag.GcSnapshot ??= GcDiagnostics.CaptureSnapshot();
            controller.ViewBag.RecentDumps ??= GcDiagnostics.GetRecentDumps();
        }
    }
}


[Authorize]
[SetupDiagnostics]
public class AdminController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<AdminController> logger,
    IOptionsMonitor<LoggerFilterOptions> loggerFilterOptions,
    ServiceHealthManager serviceHealth,
    AuthenticationTracker authTracker,
    RateLimitingTracker rateLimitingTracker,
    Http4xxTracker http4xxTracker
) : DanceMusicController(context, userManager, searchService, danceStatsManager, configuration,
    fileProvider, backroundTaskQueue, featureManager, logger, serviceHealth)
{
    private readonly AuthenticationTracker _authTracker = authTracker;
    private readonly RateLimitingTracker _rateLimitingTracker = rateLimitingTracker;
    private readonly Http4xxTracker _http4xxTracker = http4xxTracker;

    #region Commands

    //
    // GET: /Admin/
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Index()
    {
        // The page list lives in ClientApp/src/config/adminNav.ts, shared with the Admin menu
        return Vue3("Administration", "Admin: index of admin pages", "admin-index");
    }

    //
    // GET: /Admin/Tags
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Tags()
    {
        return View();
    }

    //
    // GET: /Admin/ExpireMySpotifyConnection
    // Test hook for the Spotify refresh-token expiration recovery path (see
    // architecture/music-services/music-service-api-calls.md § Spotify Refresh-Token Expiration
    // Handling). Corrupts the current signed-in user's Spotify tokens - both the cached
    // AdmAuthentication instance and the tokens stored in the auth cookie - so the very next real
    // Spotify call (e.g. opening "Add to Playlist", or /song/createspotify) fails against the real
    // Spotify token endpoint exactly the way it will once a genuine refresh token expires, letting
    // you manually verify the reconnect UI without waiting 6 months for a real token to expire.
    // Reconnecting Spotify afterward (the normal "Reconnect Spotify Account" link) issues a
    // fresh cookie and clears the corruption.
    // Blocked only in true Production - allowed in Development and Staging (the "m4d-test"
    // cloud instance) so it can be exercised there too. Only ever touches the calling admin's
    // own cookie; clearing AdmAuthentication's cache is harmless for other users - it just
    // forces their next request to rebuild their cached auth from their own still-valid cookie.
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> ExpireMySpotifyConnection(
        [FromServices] IWebHostEnvironment environment)
    {
        if (environment.IsProduction())
        {
            return NotFound();
        }

        var authResult = await HttpContext.AuthenticateAsync();
        if (!authResult.Succeeded || authResult.Properties == null || authResult.Principal == null)
        {
            return BadRequest("Not signed in.");
        }

        authResult.Properties.StoreTokens(
        [
            new AuthenticationToken { Name = "access_token", Value = "dev-expired-access-token" },
            new AuthenticationToken { Name = "refresh_token", Value = "dev-corrupted-refresh-token" },
            new AuthenticationToken
            {
                Name = "expires_at", Value = DateTime.UtcNow.AddHours(-1).ToString("o")
            }
        ]);

        await HttpContext.SignInAsync(
            IdentityConstants.ApplicationScheme, authResult.Principal, authResult.Properties);

        // Also forget any already-cached, still-working AdmAuthentication instance for this
        // session - otherwise SetupService's cache-hit path would keep using it and never
        // re-read the (now-corrupted) cookie.
        AdmAuthentication.Clear();

        ViewBag.Title = "Spotify connection expired (test)";
        ViewBag.Message =
            "Your Spotify connection has been corrupted for testing. The next Spotify " +
            "action (Add to Playlist, Create Spotify Playlist, etc.) should now fail and " +
            "show the reconnect flow.";
        return View("Info");
    }

    //
    // GET: /Admin/SpotifyServiceAccount
    // The connection that lets the scheduled UpdateBatch?type=SpotifyFromSearch runs write to the
    // music4dance Spotify account's playlists - see
    // architecture/music-services/spotify-playlist-automation.md
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> SpotifyServiceAccount(
        [FromServices] IServiceAccountTokenStore store, string message = null)
    {
        ViewBag.Message = message;
        return View(await store.Get(ServiceType.Spotify));
    }

    //
    // GET: /Admin/ConnectSpotifyServiceAccount
    // Runs the normal Spotify OAuth handshake, but returns to SpotifyServiceAccountCallback
    // instead of signing in, so the admin's own site login doesn't change. Spotify shows its
    // account dialog so the admin can sign in to Spotify as the music4dance account.
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ConnectSpotifyServiceAccount()
    {
        var properties = new AuthenticationProperties
        {
            RedirectUri = Url.Action(nameof(SpotifyServiceAccountCallback))
        };
        properties.Items[AuthenticationBuilderExtensions.ServiceAccountItem] = "true";
        return Challenge(properties, AspNet.Security.OAuth.Spotify.SpotifyAuthenticationDefaults.AuthenticationScheme);
    }

    //
    // GET: /Admin/SpotifyServiceAccountCallback
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> SpotifyServiceAccountCallback(
        [FromServices] IServiceAccountTokenStore store)
    {
        // The Spotify handler signs the result in to the external cookie; take it and clear it
        var result = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

        var refreshToken = result.Properties?.GetTokenValue("refresh_token");
        if (!result.Succeeded ||
            result.Properties?.Items.ContainsKey(AuthenticationBuilderExtensions.ServiceAccountItem) != true ||
            string.IsNullOrEmpty(refreshToken))
        {
            Logger.LogWarning("Spotify service account connection failed: {Failure}", result.Failure?.Message);
            return RedirectToAction(nameof(SpotifyServiceAccount),
                new { message = "Spotify didn't return a usable connection; nothing was changed." });
        }

        var accountId = result.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var accountName = result.Principal.FindFirstValue(ClaimTypes.Name);
        _ = result.Properties.Items.TryGetValue(
            AuthenticationBuilderExtensions.GrantedScopesItem, out var scopes);

        await store.Connect(ServiceType.Spotify, refreshToken, accountId, accountName, scopes, UserName);

        return RedirectToAction(nameof(SpotifyServiceAccount),
            new { message = $"Connected the Spotify account {accountName} ({accountId})." });
    }

    //
    // GET: /Admin/AdminSearch
    // GET: /Admin/AdminSearch?EditedBy.UserName=dwgray&EditedBy.From=2015-01-01&EditedBy.To=2015-12-31
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> AdminSearch(AdminSearchModel model)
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
    // POST: /Admin/AdminModifyBySearch
    // Executes a SongModifier JSON against all songs matched by the EditedBy criteria,
    // using the same background-task infrastructure as BatchAdminModify.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult AdminModifyBySearch(
        string userName, DateTime? from, DateTime? to, string modifierJson)
    {
        if (string.IsNullOrWhiteSpace(userName) || !from.HasValue || !to.HasValue
            || string.IsNullOrWhiteSpace(modifierJson))
        {
            return RedirectToAction("AdminSearch");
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

            return RedirectToAction("AdminStatus", "Admin", AdminMonitor.Status);
        }
        catch (Exception e)
        {
            return FailAdminTask($"AdminModifyBySearch: {e.Message}", e);
        }
    }

    //
    // POST: /Admin/AdminRefreshBySearch
    // Re-loads each song matched by the EditedBy criteria from its own serialized
    // properties (no edit applied) and re-pushes it to the Azure index, picking up
    // any changes to derived/computed fields since the song was last indexed.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult AdminRefreshBySearch(string userName, DateTime? from, DateTime? to)
    {
        if (string.IsNullOrWhiteSpace(userName) || !from.HasValue || !to.HasValue)
        {
            return RedirectToAction("AdminSearch");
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

            return RedirectToAction("AdminStatus", "Admin", AdminMonitor.Status);
        }
        catch (Exception e)
        {
            return FailAdminTask($"AdminRefreshBySearch: {e.Message}", e);
        }
    }

    //
    // POST: /Admin/ReloadAllSongs
    // Re-loads and re-saves every song in the named index in place, streamed via composite
    // key-set pagination (SongIndex.StreamAllSongsAsync) so it has no 100K-row limit the way
    // BatchReloadSongs (which pages with $skip) does. Used to force every row through the write
    // path — e.g. to pick up a new Properties-field compression format or dictionary version on
    // rows that haven't been edited since.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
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

            return RedirectToAction("AdminStatus", "Admin", AdminMonitor.Status);
        }
        catch (Exception e)
        {
            return FailAdminTask($"ReloadAllSongs ({idxName}): {e.Message}", e);
        }
    }

    //
    // POST: /Admin/AddIndexFields
    // Adds any fields defined in SongIndex.BuildIndex that the named live index doesn't have yet
    // (e.g. Artists). Adding fields is non-breaking, so this doesn't need a versioned migration.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> AddIndexFields(string idxName = "default")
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
    // POST: /Admin/BatchArtists
    // Runs ArtistSplitter over every song in the named index (see
    // architecture/songs/individual-artists.md §6). Every mode first creates the artist-bot pseudo
    // user, which also switches on the artist splitter in the song save hook. Modes:
    //   Report     - no song writes; logs what would change
    //   Apply      - appends artist-bot edits where the individual artists change and re-saves
    //                every song, populating the Artists index field everywhere
    //   ApplyChanged - like Apply but only re-saves songs whose artists changed (for re-runs
    //                after a heuristic update, once the field is already populated), and songs
    //                whose recorded artists name an alias (ArtistAliases), whose index field reads
    //                them under the name to use
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> BatchArtists(
        [FromServices] ArtistIndexCache artistIndexCache,
        string idxName = "default", string mode = "Report", int count = -1)
    {
        try
        {
            StartAdminTask("BatchArtists");
            AdminMonitor.UpdateTask("BatchArtists");

            var apply = mode is "Apply" or "ApplyChanged";
            var saveAll = mode == "Apply";
            if (await Database.FindUser(Song.ArtistBotUser) == null)
            {
                _ = await Database.AddPseudoUser(Song.ArtistBotUser, $"{Song.ArtistBotUser}@music4dance.net");
            }

            var dms = Database.GetTransientService();

            _ = Task.Run(async () =>
            {
                try
                {
                    var idx = dms.GetSongIndex(idxName);

                    AdminMonitor.UpdateTask("Building artist knowledge");
                    var knowledge = await idx.BuildArtistKnowledge();

                    var tried = 0;
                    var changed = 0;
                    var skipped = 0;
                    var aliased = 0;
                    var batch = new List<Song>();
                    const int batchSize = 500;
                    const int logLimit = 200;

                    async Task FlushBatchAsync()
                    {
                        if (batch.Count == 0) return;
                        await idx.UpdateAzureIndex(batch, dms);
                        batch.Clear();
                    }

                    await foreach (var song in idx.StreamAllSongsAsync())
                    {
                        if (song.IsNull)
                        {
                            continue;
                        }

                        tried++;
                        if (song.ArtistsSource is ArtistsSource.User or ArtistsSource.Service)
                        {
                            skipped++;
                        }

                        // As recorded, not under the aliases' names, so an alias shows as a change
                        var before = string.Join(" | ", song.Artists ?? [ArtistSplitter.CleanName(song.Artist)]);
                        var hasAlias = song.HasArtistAlias;
                        var didChange = song.UpdateArtists(knowledge);
                        // A list a person or a service recorded keeps its log, but the index field
                        // has to catch up with the name to use
                        var reindex = !didChange && hasAlias;
                        if (didChange || reindex)
                        {
                            if (didChange)
                            {
                                changed++;
                            }
                            else
                            {
                                aliased++;
                            }

                            if (changed + aliased <= logLimit)
                            {
                                Logger.LogInformation(
                                    "BatchArtists {Mode}: {Title} by {Artist}: [{Before}] -> [{After}]{Note}",
                                    mode, song.Title, song.Artist, before, string.Join(" | ", song.EffectiveArtists),
                                    reindex ? " (alias, index only)" : "");
                            }
                        }

                        if (apply && (saveAll || didChange || reindex))
                        {
                            batch.Add(song);
                            if (batch.Count >= batchSize)
                            {
                                await FlushBatchAsync();
                            }
                        }

                        if (tried % 1000 == 0)
                        {
                            AdminMonitor.UpdateTask($"{mode}: changed {changed}", tried);
                        }

                        if (count > 0 && tried >= count)
                        {
                            break;
                        }
                    }

                    if (apply)
                    {
                        await FlushBatchAsync();

                        // The browsable index is a 6-hour snapshot, so without this the page
                        // keeps serving pre-backfill artists for hours. Only this instance's
                        // copy is dropped; others catch up when their own snapshot expires.
                        artistIndexCache.Invalidate();
                    }

                    AdminMonitor.CompleteTask(true,
                        $"BatchArtists ({idxName}, {mode}, splitter v{ArtistSplitter.Version}): " +
                        $"Tried={tried}, Changed={changed}, AliasesReindexed={aliased}, HumanOrServiceLists={skipped}");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"BatchArtists ({idxName}, {mode}): Failed={e.Message}");
                }
                finally
                {
                    dms.Dispose();
                }
            });

            return RedirectToAction("AdminStatus", "Admin", AdminMonitor.Status);
        }
        catch (Exception e)
        {
            return FailAdminTask($"BatchArtists ({idxName}, {mode}): {e.Message}", e);
        }
    }

    //
    // POST: /Admin/BatchSeasonalCleanup
    // Removes the song tags Spotify-generated mix playlists added on import, and Spotify artist
    // genres for holidays that nothing else supports (SeasonalTagCleanup;
    // architecture/plans/genre-tag-quality.md). Each removal is a Tag- edit by the user that added
    // the tag. Modes:
    //   Report - no song writes; logs each removal and reports the counts
    //   Apply  - appends the Tag- edits and re-saves the changed songs
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> BatchSeasonalCleanup(
        string idxName = "default", string mode = "Report", int count = -1)
    {
        try
        {
            StartAdminTask("BatchSeasonalCleanup");
            AdminMonitor.UpdateTask("BatchSeasonalCleanup");

            var apply = mode == "Apply";

            // Tag lookups match the user name as stored in the song, so resolve each playlist's
            // owner to the account's own spelling ("Spotify" on a playlist is "spotify" in songs)
            var playlists = await Database.PlayLists
                .Where(p => p.Type == PlayListType.SongsFromSpotify).ToListAsync();
            var users = new Dictionary<string, ApplicationUser>(StringComparer.OrdinalIgnoreCase);
            foreach (var owner in playlists.Select(p => p.User).Where(u => u != null).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var user = await Database.FindUser(owner);
                if (user != null)
                {
                    users[owner] = user;
                }
            }

            var spotify = MusicService.GetService(ServiceType.Spotify).ApplicationUser;
            users[spotify.UserName] = spotify;

            var cleanup = new SeasonalTagCleanup(playlists.Select(p =>
                (p, users.TryGetValue(p.User ?? "", out var u) ? u.UserName : null)));
            ApplicationUser FindUser(string name) => users.TryGetValue(name, out var u) ? u : null;

            var dms = Database.GetTransientService();

            _ = Task.Run(async () =>
            {
                try
                {
                    var idx = dms.GetSongIndex(idxName);

                    var tried = 0;
                    var changed = 0;
                    var skipped = 0;
                    var reasons = new Dictionary<string, int>();
                    var batch = new List<Song>();
                    const int batchSize = 500;
                    const int logLimit = 2000;

                    await foreach (var song in idx.StreamAllSongsAsync())
                    {
                        if (song.IsNull)
                        {
                            continue;
                        }

                        tried++;
                        var removals = cleanup.Plan(song);

                        // In Apply mode count and log only what was written: Apply skips a
                        // removal whose user has no account, or whose tag is already gone
                        if (apply && removals.Count > 0)
                        {
                            var planned = removals.Count;
                            removals = SeasonalTagCleanup.Apply(song, removals, FindUser, dms.DanceStats);
                            skipped += planned - removals.Count;
                        }

                        if (removals.Count > 0)
                        {
                            changed++;
                            foreach (var removal in removals)
                            {
                                var reason = removal.Reason.StartsWith(SeasonalTagCleanup.MixReason)
                                    ? SeasonalTagCleanup.MixReason
                                    : removal.Reason;
                                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                            }

                            if (changed <= logLimit)
                            {
                                Logger.LogInformation(
                                    "BatchSeasonalCleanup {Mode}: {SongId} {Title} by {Artist}: {Removals}",
                                    mode, song.SongId, song.Title, song.Artist,
                                    string.Join("; ", removals.Select(r => $"{r.UserName} -[{r.Tags}] ({r.Reason})")));
                            }

                            if (apply)
                            {
                                batch.Add(song);
                                if (batch.Count >= batchSize)
                                {
                                    await idx.UpdateAzureIndex(batch, dms);
                                    batch.Clear();
                                }
                            }
                        }

                        if (tried % 1000 == 0)
                        {
                            AdminMonitor.UpdateTask($"{mode}: changed {changed}", tried);
                        }

                        if (count > 0 && tried >= count)
                        {
                            break;
                        }
                    }

                    if (batch.Count > 0)
                    {
                        await idx.UpdateAzureIndex(batch, dms);
                    }

                    IEnumerable<string> parts =
                    [
                        $"Tried={tried}", $"Songs={changed}",
                        .. skipped > 0 ? [$"Skipped removals={skipped}"] : Array.Empty<string>(),
                        .. reasons.Select(kv => $"{kv.Key}={kv.Value}"),
                        $"Mixes={string.Join("|", cleanup.MixPlaylistIds)}",
                    ];
                    AdminMonitor.CompleteTask(true,
                        $"BatchSeasonalCleanup ({idxName}, {mode}): {string.Join(", ", parts)}");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"BatchSeasonalCleanup ({idxName}, {mode}): Failed={e.Message}");
                }
                finally
                {
                    dms.Dispose();
                }
            });

            return RedirectToAction("AdminStatus", "Admin", AdminMonitor.Status);
        }
        catch (Exception e)
        {
            return FailAdminTask($"BatchSeasonalCleanup ({idxName}, {mode}): {e.Message}", e);
        }
    }

    //
    // GET: /Admin/Diagnostics
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Diagnostics(Http4xxUrlFilter http4xxFilter = Http4xxUrlFilter.All)
    {
        // GcSnapshot and RecentDumps set by filter
        // Add security stats for Phase 1
        ViewBag.AuthStats = _authTracker.GetStats();
        ViewBag.RateLimitStats = _rateLimitingTracker.GetStats();
        ViewBag.Http4xxStats = _http4xxTracker.GetStats(100, http4xxFilter);
        ViewBag.Http4xxFilter = http4xxFilter;
        return View();
    }

    // GET: /Admin/Http4xxExportCsv
    // Full (uncapped) list of unique 4xx URLs, excluding known scanner/exploit-probe
    // patterns (see Http4xxTracker.IsKnownAttackUrl), for offline analysis of real broken
    // links vs. attack noise.
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult Http4xxExportCsv()
    {
        var stats = _http4xxTracker.GetStats(null, Http4xxUrlFilter.ExcludeKnownAttacks);

        using var memoryStream = new MemoryStream();
        using (var writer = new StreamWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
        {
            Http4xxCsv.Write(writer, stats.TopUrls);
        }

        var dt = DateTime.Now;
        return File(
            memoryStream.ToArray(), "text/csv",
            $"4xx-urls-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}.csv");
    }

    //
    // GET: /Admin/CaptureGcSnapshot
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult CaptureGcSnapshot()
    {
        var snapshot = GcDiagnostics.CaptureSnapshot();
        Logger.LogInformation("GC Snapshot captured: TotalMemory={TotalMB:F2}MB, Heap={HeapMB:F2}MB, Fragmented={FragMB:F2}MB, " +
            "Gen0={Gen0}, Gen1={Gen1}, Gen2={Gen2}, WorkingSet={WorkingSetMB:F2}MB, MemoryLoad={LoadPct:F1}%",
            snapshot.TotalMemoryMB, snapshot.HeapSizeMB, snapshot.FragmentedMB,
            snapshot.Gen0Collections, snapshot.Gen1Collections, snapshot.Gen2Collections,
            snapshot.WorkingSetMB, snapshot.MemoryLoadPercent);

        ViewBag.GcSnapshot = snapshot; // Explicit - we want THIS snapshot logged
        ViewBag.Message = $"GC Snapshot captured at {snapshot.CapturedAt:HH:mm:ss.fff} and logged.";
        return View("Diagnostics");
    }

    //
    // POST: /Admin/ForceGarbageCollection
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ForceGarbageCollection()
    {
        var (before, after, memoryDelta) = GcDiagnostics.ForceCollectionWithMetrics();

        var deltaMB = memoryDelta / (1024.0 * 1024.0);
        Logger.LogWarning("Forced GC: Before={BeforeMB:F2}MB, After={AfterMB:F2}MB, Delta={DeltaMB:F2}MB",
            before.TotalMemoryMB, after.TotalMemoryMB, deltaMB);

        // Explicit - we need before/after snapshots for comparison display
        ViewBag.GcSnapshot = after;
        ViewBag.GcBefore = before;
        ViewBag.GcAfter = after;
        ViewBag.MemoryDelta = memoryDelta;

        if (memoryDelta >= 0)
            ViewBag.Message = $"Forced GC completed. Freed {deltaMB:F2} MB.";
        else
            ViewBag.Message = $"Forced GC completed. Memory increased by {-deltaMB:F2} MB.";

        return View("Diagnostics");
    }

    //
    // GET: /Admin/ResetAdmin
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ResetAdmin()
    {
        AdminMonitor.CompleteTask(false, "Force Reset");
        ViewBag.Message = "Admin task reset.";
        // GcSnapshot and RecentDumps set by filter
        return View("Diagnostics");
    }

    //
    // POST: /Admin/CreateMemoryDump
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> CreateMemoryDump(DumpType dumpType = DumpType.Heap, bool download = false)
    {
        Logger.LogWarning("Memory dump requested: Type={DumpType}, Download={Download}", dumpType, download);

        var result = await GcDiagnostics.CreateDumpAsync(dumpType: dumpType);

        if (result.Success && download && result.FilePath != null && System.IO.File.Exists(result.FilePath))
        {
            Logger.LogInformation("Memory dump created and downloading: {FilePath} ({SizeMB:F2} MB)",
                result.FilePath, result.FileSizeMB);

            return PhysicalFile(result.FilePath, "application/octet-stream", result.FileName);
        }

        ViewBag.DumpResult = result;

        if (result.Success)
        {
            Logger.LogInformation("Memory dump created: {FilePath} ({SizeMB:F2} MB)",
                result.FilePath, result.FileSizeMB);
            ViewBag.Message = $"Memory dump created: {result.FilePath} ({result.FileSizeMB:F2} MB)";
            ViewBag.ErrorMessage = null;
        }
        else
        {
            Logger.LogError("Memory dump failed: {Error}", result.ErrorMessage);
            ViewBag.ErrorMessage = $"Memory dump failed: {result.ErrorMessage}";
            ViewBag.Message = null;
        }

        // GcSnapshot and RecentDumps set by filter (will show new dump)
        return View("Diagnostics");
    }

    //
    // GET: /Admin/DownloadDump
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult DownloadDump(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return BadRequest("File name is required");
        }

        // Security: Only allow downloading from the known dump directory
        var dumpDir = GcDiagnostics.DefaultDumpDirectory;
        var filePath = Path.Combine(dumpDir, Path.GetFileName(fileName));

        if (!System.IO.File.Exists(filePath))
        {
            return NotFound($"Dump file not found: {fileName}");
        }

        Logger.LogInformation("Downloading dump file: {FilePath}", filePath);
        return PhysicalFile(filePath, "application/octet-stream", Path.GetFileName(filePath));
    }

    //
    // POST: /Admin/DeleteDump
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult DeleteDump(string fileName)
    {
        if (GcDiagnostics.DeleteDump(fileName))
        {
            Logger.LogInformation("Deleted dump file: {FileName}", fileName);
            ViewBag.Message = $"Deleted dump file: {fileName}";
        }
        else
        {
            Logger.LogWarning("Failed to delete dump file: {FileName}", fileName);
            ViewBag.ErrorMessage = $"Failed to delete dump file: {fileName}";
        }

        // GcSnapshot and RecentDumps set by filter (will show updated list)
        return View("Diagnostics");
    }

    //
    // POST: /Admin/DeleteAllDumps
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult DeleteAllDumps()
    {
        var count = GcDiagnostics.DeleteAllDumps();
        Logger.LogInformation("Deleted {Count} dump files", count);
        ViewBag.Message = $"Deleted {count} dump file(s).";

        // GcSnapshot and RecentDumps set by filter (will show empty list)
        return View("Diagnostics");
    }

    //
    // GET: /Admin/DumpCleanupCount
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult DumpCleanupCount()
    {
        Song.DumpCleanupCount();
        // GcSnapshot and RecentDumps set by filter
        return View("Diagnostics");
    }

    //
    // GET: /Admin/InitializaitonTasks
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> InitializationTasks()
    {
        // Per-index Artists field state, so the rollout's "add the field, then wait for every
        // instance to see it" step (individual-artists.md §5.3) is visible on the page that runs it
        var artistsField = new Dictionary<string, (bool Present, DateTime? RefreshesAt)>();
        var artistsCoverage = new Dictionary<string, (long Total, long? WithArtists)>();
        foreach (var id in Database.SearchService.GetAvailableIds())
        {
            var index = Database.GetSongIndex(id);
            artistsField[id] = await index.ArtistsFieldStatusAsync();
            try
            {
                artistsCoverage[id] = await index.ArtistsCoverageAsync();
            }
            catch (Exception e)
            {
                // Never let a status line take down the page that runs the recovery actions
                Logger.LogWarning(e, "ArtistsCoverage ({Index}) failed", id);
            }
        }

        ViewBag.ArtistsFieldStatus = artistsField;
        ViewBag.ArtistsCoverage = artistsCoverage;
        ViewBag.ArtistIndexEnabled = await FeatureManager.IsEnabledAsync(FeatureFlags.ArtistIndex);

        return View();
    }

    //
    // Get: //UpdateSitemap
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult UpdateSitemap([FromServices] IFileProvider fileProvider,
        [FromServices] AppDataPaths appDataPaths)
    {
        ViewBag.Name = "Update Sitemap";

        SiteMapInfo.ReloadCategories(fileProvider, appDataPaths.AppData, Logger);

        return RedirectToAction("SiteMap", "Home");
    }

    //
    // Get: //UpdateWarning
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult UpdateWarning(
        [FromServices] UpdateMessageService updateMessage, string message = null, bool persist = false)
    {
        if (!updateMessage.Set(message?.CleanWhitespace(), persist, User.Identity?.Name))
        {
            ViewBag.UpdateWarningError =
                "Couldn't save the update message, so it shows on this instance only and won't survive a restart. See the log for details.";
        }
        return View("InitializationTasks");
    }

    //
    // GET: /Admin/RankedSearch[?name=holiday&dance=Salsa&page=2]
    //  The RankedSearchService cache (architecture/search/custom-search-ranking.md), and with a
    //  name, that custom search's ranked list: each song's rank key, votes, and who tagged it.
    //  Viewing a list that isn't cached builds it, as the page would.
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> RankedSearch(
        [FromServices] RankedSearchService rankedSearch,
        string name = null, string dance = null, int page = 1)
    {
        const int pageSize = 100;
        var model = new RankedSearchAdminModel
        {
            Lifetime = rankedSearch.Lifetime,
            MaxLists = rankedSearch.MaxLists,
            MaxSongs = rankedSearch.MaxSongs,
            MaxConcurrentBuilds = rankedSearch.MaxConcurrentBuilds,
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
        return View(model);
    }

    //
    // POST: /Admin/ClearRankedSearch[?key=...]
    //  Drops one ranked list, or all of them, so the next request rebuilds from the index
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ClearRankedSearch([FromServices] RankedSearchService rankedSearch, string key = null)
    {
        if (string.IsNullOrEmpty(key))
        {
            rankedSearch.Clear();
        }
        else
        {
            _ = rankedSearch.Remove(key);
        }

        return RedirectToAction("RankedSearch");
    }

    //
    // POST: /Admin/ToggleTestKeys
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ToggleTestKeys()
    {
        GlobalState.UseTestKeys = !GlobalState.UseTestKeys;
        return View("InitializationTasks");
    }

    //
    // POST: /Admin/ToggleRateLimitLogging
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ToggleRateLimitLogging()
    {
        GlobalState.RateLimitLogging = !GlobalState.RateLimitLogging;
        TempData["Message"] = $"Rate limit logging is now {(GlobalState.RateLimitLogging ? "ON" : "OFF")}";
        return RedirectToAction("Diagnostics");
    }

    //
    // GET: /Admin/RateLimitIpDetail?ip=...
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult RateLimitIpDetail(string ip)
    {
        if (string.IsNullOrEmpty(ip))
        {
            return RedirectToAction("Diagnostics");
        }

        ViewBag.IpAddress = ip;
        ViewBag.Events = _rateLimitingTracker.GetEventsForIp(ip);
        return View();
    }

    //
    // GET: /Admin/UploadBackup
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult UploadBackup()
    {
        return View();
    }

    //
    // Get: //Reseed
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<IActionResult> Reseed([FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] RoleManager<IdentityRole> roleManager)
    {
        ViewBag.Name = "Reseed Database";
        await ReseedDb(userManager, roleManager);
        ViewBag.Success = true;
        ViewBag.Message = "Database was successfully reseeded";

        return View("Results");
    }


    //
    // Get: //ClearSongCache
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> ClearSongCache(bool reloadFromStore = true)
    {
        ViewBag.Name = "ClearSongCache";

        await DanceStatsManager.ClearCache(Database, reloadFromStore);
        DanceMusicController.ClearJsonCache();
        UsersController.ClearCache();

        ViewBag.Success = true;
        ViewBag.Message = "Cache was cleared";

        return View("Results");
    }

    //
    // Get: //ClearSongCache
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> ReloadDances()
    {
        ViewBag.Name = "ReloadDances";

        await DanceStatsManager.ReloadDances(Database);

        ViewBag.Success = true;
        ViewBag.Message = "Dances were loaded";

        return View("Results");
    }

    //
    // Post: //ExportFallbacks
    //
    // Writes the checked-in cold-start snapshots under ClientApp/src/assets/content:
    //   dance-environment-fallback.json - the current in-memory dance stats (DanceStatsManager.Instance)
    //   artist-index-fallback.json      - an artist index built fresh from the search index, not the
    //                                     one ArtistIndexCache holds, which may have been read back
    //                                     from the old fallback itself
    // Run ClearSongCache?reloadFromStore=true first against a production-like DB/index so the
    // snapshots reflect the real catalog, not a sparse local dev dataset.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> ExportFallbacks([FromServices] IWebHostEnvironment environment)
    {
        ViewBag.Name = "ExportFallbacks";

        var content = Path.Combine(environment.ContentRootPath, "ClientApp", "src", "assets", "content");
        var dancePath = Path.Combine(content, "dance-environment-fallback.json");
        var artistPath = Path.Combine(content, "artist-index-fallback.json");

        var missing = new[] { dancePath, artistPath }.Where(p => !System.IO.File.Exists(p)).ToList();
        if (missing.Count > 0)
        {
            ViewBag.Success = false;
            ViewBag.Message = $"Fallback snapshot not found at {string.Join(", ", missing)}";
            return View("Results");
        }

        ArtistIndex artists;
        try
        {
            artists = await ArtistIndex.BuildAsync(SongIndex.StreamSongArtistsAsync(CruftFilter.NoCruft));
        }
        catch (Exception ex)
        {
            ViewBag.Success = false;
            ViewBag.Message = $"Failed to build the artist index: {ex.Message}";
            return View("Results");
        }

        // An index mid-rebuild answers with no songs rather than failing; a blank fallback would
        // leave a fresh deploy with no artist pages, so refuse it rather than write it.
        if (artists.Count == 0)
        {
            ViewBag.Success = false;
            ViewBag.Message = "The artist index came back empty; no snapshots were written";
            return View("Results");
        }

        try
        {
            System.IO.File.WriteAllText(dancePath, DanceStatsManager.Instance.SaveToJson(), Encoding.UTF8);
            // Indented with a trailing newline: prettier owns the format of files under src/
            System.IO.File.WriteAllText(artistPath, artists.SaveToJson(Newtonsoft.Json.Formatting.Indented) + "\n");
            ViewBag.Success = true;
            ViewBag.Message = $"Wrote dance stats snapshot to {dancePath} and " +
                $"{artists.Count:N0} artists to {artistPath}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewBag.Success = false;
            ViewBag.Message = $"Failed to write the fallback snapshots: {ex.Message}";
        }

        return View("Results");
    }

    //
    // Get: //ThrowException
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ThrowException()
    {
        throw new Exception("This is an intentional exception");
    }

    //
    // POST: /Admin/SetLogLevel
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult SetLogLevel(LogLevel level)
    {
        ViewBag.Name = "Set Log Level";
        loggerFilterOptions.CurrentValue.MinLevel = level;
        ViewBag.Success = true;
        ViewBag.Message = $"Log level set: {level}";
        ViewBag.CurrentLogLevel = loggerFilterOptions.CurrentValue.MinLevel.ToString();
        return View("Diagnostics");
    }

    //
    // Get: //TestLog
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult TestLog(string message, LogLevel level)
    {
        ViewBag.Name = "Test Log";

        var logEnabled = Logger.IsEnabled(level);

        Logger.Log(level, $"Test Log via Logger: {level} - {message}");
        Console.WriteLine($"Test Log via Console: {level} - {message}");

        ViewBag.Success = true;
        ViewBag.Message = $"Log message sent: '{message}'. LogLevel is enabled = {logEnabled}";
        ViewBag.CurrentLogLevel = loggerFilterOptions.CurrentValue.MinLevel.ToString();

        return View("Diagnostics");
    }

    //
    // POST: /Admin/SetSearchIdx
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult SetSearchIdx(string id)
    {
        Logger.LogInformation($"Set Search Index: '{id}'");
        SearchService.DefaultId = id;

        _ = DanceStatsManager.LoadFromAzure(Database, id);

        return RedirectToAction("Diagnostics");
    }

    //
    //
    // Get: //AzureFacets
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> AzureFacets(string categories, int count)
    {
        try
        {
            StartAdminTask("BuildFacets");

            var facets = await SongIndex.GetTagFacets(categories, count);

            foreach (var facet in facets)
            {
                Logger.LogInformation($"------------------{facet.Key}----------------");
                foreach (var value in facet.Value)
                {
                    Logger.LogInformation($"{value.Value}: {value.Count}");
                }
            }

            return CompleteAdminTask(true, "Finished rebuilding Dance Tags");
        }
        catch (Exception e)
        {
            return FailAdminTask("Dances Tags failed to rebuild", e);
        }
    }

    //
    // Get: //LoadIdx
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = int.MaxValue)]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> LoadIdx(IFormFile fileUpload, string idxName = "default",
        bool reset = true)
    {
        try
        {
            StartAdminTask("LoadIndex");
            AdminMonitor.UpdateTask("UploadFile");

            if (fileUpload == null || fileUpload.Length == 0)
            {
                return FailAdminTask("Load Index: no file was selected", null);
            }

            AdminMonitor.UpdateTask("LoadIndex");

            var idx = Database.GetSongIndex(idxName);
            if (reset)
            {
                _ = await idx.ResetIndex();
            }

            var c = await idx.UploadIndex(ReadLinesAsync(fileUpload), !reset);

            if (SearchService.GetInfo(idxName).Id == SearchService.GetInfo("default").Id)
            {
                _ = await DanceStatsManager.LoadFromAzure(Database, idxName);
            }

            return CompleteAdminTask(true, $"Index {idxName} loaded with {c} songs");
        }
        catch (Exception e)
        {
            return FailAdminTask($"Load Index ({idxName}): {e.Message}", e);
        }
    }

    //
    // Get: //CloneIdx
    [HttpGet]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> CloneIdx(string id)
    {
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
    // Get: //ReloadDatabase
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = int.MaxValue)]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> ReloadDatabase(
        [FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] RoleManager<IdentityRole> roleManager,
        IFormFile fileUpload, string reloadDatabase, bool? batch)
    {
        try
        {
            StartAdminTask("ReloadDatabase");
            AdminMonitor.UpdateTask("UploadFile");

            var lines = UploadFile(fileUpload);

            AdminMonitor.UpdateTask("Compute Type");

            if (lines.Count > 0)
            {
                var users = TryGetSection(lines, DanceMusicService.IsUserBreak);
                var dances = TryGetSection(lines, DanceMusicService.IsDanceBreak);
                var tags = TryGetSection(lines, DanceMusicService.IsTagBreak);
                var playlists = TryGetSection(lines, DanceMusicService.IsPlaylistBreak);
                var searches = TryGetSection(lines, DanceMusicService.IsSearchBreak);
                var songs = TryGetSection(lines, DanceMusicService.IsSongBreak);

                var admin = string.Equals(
                    reloadDatabase, "admin",
                    StringComparison.InvariantCultureIgnoreCase);
                var reload = false;
                if (string.Equals(
                    reloadDatabase, "reload",
                    StringComparison.InvariantCultureIgnoreCase))
                {
                    reload = true;
                    if (users != null && dances != null && tags != null)
                    {
                        AdminMonitor.UpdateTask("Wipe Database");
                        // Full delete/reload worked locally - the second time???
                        await RestoreDb(userManager, roleManager, delete: true);
                    }
                }

                if (users != null)
                {
                    await Database.LoadUsers(users);
                }

                if (dances != null)
                {
                    await Database.LoadDances(dances);
                }

                if (tags != null)
                {
                    await Database.LoadTags(tags);
                }

                if (playlists != null)
                {
                    await Database.LoadPlaylists(playlists);
                }

                var skippedSearches = 0;
                if (searches != null)
                {
                    skippedSearches = await Database.LoadSearches(searches, reload);
                }

                if (songs != null)
                {
                    if (reload)
                    {
                        await Database.LoadSongs(songs);
                    }
                    else if (admin)
                    {
                        await Database.AdminUpdate(songs);
                    }
                    else
                    {
                        await Database.UpdateSongs(songs);
                    }

                    await DanceStatsManager.ClearCache(Database, true);
                }

                return CompleteAdminTask(
                    true,
                    skippedSearches > 0
                        ? $"Database restored ({skippedSearches} malformed search line(s) skipped)"
                        : "Database restored");
            }

            return CompleteAdminTask(false, "Empty File or Bad File Format");
        }
        catch (Exception e)
        {
            return FailAdminTask($"{reloadDatabase}: {e.Message}", e);
        }
    }

    //
    // Get: //FixupUser
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> FixupUser(IFormFile fileUpload, string user,
        string idxName = "default")
    {
        try
        {
            StartAdminTask("LoadIndex");
            AdminMonitor.UpdateTask("UploadFile");

            var lines = UploadFile(fileUpload);

            AdminMonitor.UpdateTask("LoadIndex");

            var idx = Database.GetSongIndex(idxName);

            var c = await idx.FixupUser(lines, Database, user);

            if (SearchService.GetInfo(idxName).Id == SearchService.GetInfo("default").Id)
            {
                _ = await DanceStatsManager.LoadFromAzure(Database, idxName);
            }

            return CompleteAdminTask(true, $"Index {idxName} fixed {user} in {c} songs");
        }
        catch (Exception e)
        {
            return FailAdminTask($"Fix user {user} Index ({idxName}): {e.Message}", e);
        }
    }

    private static List<string> TryGetSection(List<string> lines, Predicate<string> start)
    {
        var breaks = new Predicate<string>[]
        {
            DanceMusicService.IsDanceBreak, DanceMusicService.IsTagBreak,
            DanceMusicService.IsPlaylistBreak, DanceMusicService.IsSearchBreak,
            DanceMusicService.IsSongBreak
        };

        if (!start(lines[0]))
        {
            return null;
        }

        var i = -1;
        foreach (var b in breaks)
        {
            i = lines.FindIndex(1, b);
            if (i != -1)
            {
                break;
            }
        }

        if (i == -1)
        {
            return lines;
        }

        var ret = lines.GetRange(0, i).ToList();
        lines.RemoveRange(0, i);

        return ret;
    }

    //
    // Post: //LoadUsage (incremental - appends to existing data)
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(ValueLengthLimit = int.MaxValue, MultipartBodyLengthLimit = int.MaxValue)]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> LoadUsage(IFormFile fileUpload, int batchSize = 5000)
    {
        try
        {
            if (fileUpload == null)
            {
                return BadRequest("Usage file is required.");
            }

            if (!TryGetValidUsageBatchSize(batchSize, out var validBatchSize, out var errorMessage))
            {
                return BadRequest(errorMessage);
            }

            StartAdminTask("UploadUsage");
            AdminMonitor.UpdateTask("UploadFile");

            await using var stream = fileUpload.OpenReadStream();
            using var tr = new StreamReader(stream);

            var count = await LoadUsageRecordsAsync(UsageLogTsv.Read(tr), validBatchSize);

            return CompleteAdminTask(true, $"Usage Loaded (incremental): {count} records");
        }
        catch (Exception e)
        {
            return FailAdminTask($"UploadUsage: {e.Message}", e);
        }
    }

    //
    // Post: //LoadUsageFromAppData (streams large file from AppData directory)
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> LoadUsageFromAppData(
        [FromServices] AppDataPaths appDataPaths,
        string fileName = "usage.tsv",
        int batchSize = 5000,
        bool truncate = true)
    {
        try
        {
            if (!TryGetValidUsageBatchSize(batchSize, out var validBatchSize, out var errorMessage))
            {
                return BadRequest(errorMessage);
            }

            StartAdminTask("LoadUsageFromAppData");

            var appDataPath = EnsureAppData(appDataPaths);

            // Normalize and validate the requested file name before constructing the path
            var effectiveFileName = string.IsNullOrWhiteSpace(fileName) ? "usage.tsv" : fileName;

            // Reject filenames that contain invalid characters or path separators
            if (effectiveFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || effectiveFileName.Contains(Path.DirectorySeparatorChar)
                || effectiveFileName.Contains(Path.AltDirectorySeparatorChar)
                || effectiveFileName.Contains("..", StringComparison.Ordinal))
            {
                return BadRequest("Invalid file name.");
            }

            var safeFileName = Path.GetFileName(effectiveFileName);
            var filePath = Path.Combine(appDataPath, safeFileName);

            if (!System.IO.File.Exists(filePath))
            {
                return FailAdminTask($"File not found: {filePath}", null);
            }

            var fileInfo = new FileInfo(filePath);
            AdminMonitor.UpdateTask($"Found file: {fileInfo.Length / (1024.0 * 1024.0):F2} MB");

            if (truncate)
            {
                AdminMonitor.UpdateTask("Truncating table");
                _ = await Database.Context.Database.ExecuteSqlRawAsync("TRUNCATE TABLE UsageLog");
            }

            AdminMonitor.UpdateTask("Streaming file");

            // Use large buffer for efficient streaming of large files
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                useAsync: true);

            using var tr = new StreamReader(stream, bufferSize: 65536);

            var count = await LoadUsageRecordsAsync(UsageLogTsv.Read(tr), validBatchSize);

            return CompleteAdminTask(true, $"Usage Loaded from AppData: {count:N0} records");
        }
        catch (Exception e)
        {
            return FailAdminTask($"LoadUsageFromAppData: {e.Message}", e);
        }
    }

    /// <summary>
    /// Shared helper to load UsageLog records (from <see cref="UsageLogTsv.Read"/>) in batches.
    /// </summary>
    private async Task<int> LoadUsageRecordsAsync(IEnumerable<UsageLog> records, int batchSize)
    {
        var count = 0;
        var batch = new List<UsageLog>(batchSize);

        foreach (var record in records)
        {
            record.Id = 0;
            batch.Add(record);

            if (batch.Count >= batchSize)
            {
                await Database.UsageLog.AddRangeAsync(batch);
                _ = await Database.Context.SaveChangesAsync();
                Database.Context.ChangeTracker.Clear();

                count += batch.Count;
                AdminMonitor.UpdateTask("Loading records", count);
                batch.Clear();
            }
        }

        // Handle remaining records in the final batch
        if (batch.Count > 0)
        {
            await Database.UsageLog.AddRangeAsync(batch);
            _ = await Database.Context.SaveChangesAsync();
            Database.Context.ChangeTracker.Clear();
            count += batch.Count;
            AdminMonitor.UpdateTask("Loading records", count);
        }

        return count;
    }

    private const int MinUsageBatchSize = 100;
    private const int MaxUsageBatchSize = 50000;

    private static bool TryGetValidUsageBatchSize(int requested, out int validBatchSize, out string errorMessage)
    {
        if (requested < MinUsageBatchSize || requested > MaxUsageBatchSize)
        {
            validBatchSize = default;
            errorMessage = $"Batch size must be between {MinUsageBatchSize} and {MaxUsageBatchSize}.";
            return false;
        }

        validBatchSize = requested;
        errorMessage = null;
        return true;
    }

    //
    // Get: //FlushTelemetry
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult FlushTelemetry()
    {
        ViewBag.Name = "Flush Telemetry";


        ViewBag.Success = true;
        ViewBag.Message = "Telemetry has been flushed";

        return View("Results");
    }

    //
    // Get: //AdminStatus
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult AdminStatus()
    {
        return View(AdminMonitor.Status);
    }

    #region Catalog

    //
    // Get: //ReviewBatch
    [HttpGet]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult ReviewBatch(string commit, string title, int fileId, string user = null,
        string dances = null, string tags = null, string headers = null)
    {
        var review = GetReviewById(fileId);

        ViewBag.Action = commit;
        ViewBag.Title = title;
        if (!string.IsNullOrWhiteSpace(user))
        {
            ViewBag.UserName = user;
        }

        if (!string.IsNullOrWhiteSpace(dances))
        {
            ViewBag.Dance = dances;
        }

        if (!string.IsNullOrWhiteSpace(tags))
        {
            ViewBag.Tags = tags;
        }

        if (!string.IsNullOrWhiteSpace(headers))
        {
            ViewBag.Headers = headers;
        }

        if (!string.IsNullOrWhiteSpace(review.PlayList))
        {
            ViewBag.PlayList = review.PlayList;
        }

        ViewBag.FileId = fileId;

        return View(review.Merge);
    }


    //C
    // Get: //UploadCatalog
    [HttpGet]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult UploadCatalog(string separator = null, string headers = null,
        string dances = null, string artist = null, string album = null, string user = null,
        string tags = null)
    {
        // TODO:  This is probably a case where creating a viewmodel would be the right things to do...
        if (!string.IsNullOrEmpty(separator))
        {
            ViewBag.Separator = separator;
        }

        if (!string.IsNullOrEmpty(headers))
        {
            ViewBag.Headers = headers;
        }

        if (!string.IsNullOrEmpty(dances))
        {
            ViewBag.Dances = dances;
        }

        if (!string.IsNullOrEmpty(artist))
        {
            ViewBag.Artist = artist;
        }

        if (!string.IsNullOrEmpty(album))
        {
            ViewBag.Album = album;
        }

        if (!string.IsNullOrEmpty(user))
        {
            ViewBag.User = user;
        }

        if (!string.IsNullOrEmpty(tags))
        {
            ViewBag.Tags = tags;
        }

        return View();
    }

    //
    // Post: //UploadCatalog
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> UploadCatalog(IFormFile file, string songs,
        string separator,
        string headers, string user, string dances, string artist, string album, string tags)
    {
        ViewBag.Name = "Upload Catalog";

        IList<string> lines = null;

        if (string.IsNullOrWhiteSpace(user))
        {
            // No explicit user supplied — fall back to the currently logged-in admin.
            // If the upload data contains a USER column, we'll override attribution
            // below after parsing the songs.
            user = User.Identity?.Name;
        }

        if (string.IsNullOrWhiteSpace(user))
        {
            throw new ArgumentNullException(
                nameof(user), "You must specify a user");
        }

        var appuser = await Database.FindUser(user);

        if (appuser == null)
        {
            throw new ArgumentOutOfRangeException(
                nameof(user), $"'{user}' does not exist.");
        }

        if (string.IsNullOrWhiteSpace(songs) || string.IsNullOrWhiteSpace(separator))
        {
            lines = UploadFile(file);

            if (lines == null || lines.Count < 2)
            {
                // TODO: We should validate this on the client side - only way I know to do this is to have a full on class to
                // represent the fields, is there a lighter way???
                ViewBag.Success = false;
                ViewBag.Message =
                    "Must have non-empty songs and separator fields or a valid file";
                return View("Results");
            }

            if (string.IsNullOrWhiteSpace(separator))
            {
                separator = "\t";
            }
        }

        lines ??= FileToLines(songs);

        var headerList = !string.IsNullOrWhiteSpace(headers)
            ? Song.BuildHeaderMap(headers, ',')
            : HeaderFromList(lines);

        var newSongs = await Song.CreateFromRows(
            appuser, separator, headerList, lines, Database,
            Song.DanceRatingCreate);

        SongProperty artistProp = null;
        var hasArtist = false;
        if (!string.IsNullOrEmpty(artist))
        {
            hasArtist = true;
            artist = artist.Trim();
            artistProp = SongProperty.Create(Song.ArtistField, artist);
        }

        SongProperty albumProp = null;
        var hasAlbum = false;
        if (!string.IsNullOrEmpty(album))
        {
            hasAlbum = true;
            album = album.Trim();
            albumProp = new SongProperty(Song.AlbumField, album, index: 0);
        }

        tags = !string.IsNullOrEmpty(tags) ? tags.Trim() : null;
        m4dModels.TagList tagList = null;
        if (tags != null)
        {
            tagList = newSongs[0].VerifyTags(tags, false);
            if (tagList == null)
            {
                ViewBag.ErrorMessage = $"Invalid Tag List: {tags}";
                return View("Error");
            }
        }


        if (hasArtist || hasAlbum || tagList != null)
        {
            foreach (var sd in newSongs)
            {
                var props = new List<SongProperty>();
                var addHeader = false;
                if (hasArtist && !string.Equals(artist, sd.Artist))
                {
                    addHeader = !string.IsNullOrEmpty(sd.Artist);
                    props.Add(artistProp);
                }

                // We just won't handle the case with album "override" now
                if (hasAlbum && sd.AlbumList.Length == 0)
                {
                    props.Add(albumProp);
                }

                if (tagList != null)
                {
                    var newTags = tagList;
                    var oldTags = sd.GetUserTags(appuser.UserName);
                    if (!oldTags.IsEmpty)
                    {
                        newTags = tagList.Subtract(oldTags);
                    }

                    if (!newTags.IsEmpty)
                    {
                        props.Add(SongProperty.Create(Song.AddedTags, newTags.ToString()));
                    }
                }

                if (props.Count > 0)
                {
                    _ = await sd.AdminAppend(addHeader ? appuser : null, props, Database);
                }
            }
        }

        // If the TSV specifies a USER column, prefer that value for attribution.
        // This takes priority over the form's user field (unless the form user was
        // explicitly provided and the TSV has no USER column).
        // NOTE: We do not require the user to exist in the current DB — a virtual
        // ApplicationUser is created at commit time if needed.
        if (newSongs.Count > 0)
        {
            var tsvUserValue = newSongs[0].FirstProperty(Song.UserField)?.Value;
            if (!string.IsNullOrWhiteSpace(tsvUserValue))
            {
                user = tsvUserValue;
            }
        }

        ViewBag.UserName = user;
        ViewBag.Dances = dances;
        ViewBag.Separator = separator;
        ViewBag.Headers = headers;
        ViewBag.Artist = artist;
        ViewBag.Album = album;
        ViewBag.Tags = tags;
        ViewBag.Action = "CommitUploadCatalog";

        // ReSharper disable once InvertIf
        if (newSongs.Count > 0)
        {
            var results =
                await SongIndex.MatchSongs(newSongs, DanceMusicCoreService.MatchMethod.Merge);
            var review = new Review { Merge = results };
            ViewBag.FileId = CacheReview(review);
            return View("ReviewBatch", review.Merge);
        }

        return View("Error");
    }


    //
    // Post: //CommitUploadCatalog
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> CommitUploadCatalog(int fileId, string userName,
        string danceIds,
        string headers, string separator)
    {
        var initial = GetReviewById(fileId);

        ViewBag.Name = "Upload Catalog";
        ViewBag.FileId = fileId;
        ViewBag.User = userName;
        ViewBag.Dances = danceIds;
        ViewBag.Headers = headers;
        ViewBag.Separator = separator;

        if (string.IsNullOrEmpty(userName))
        {
            userName = UserName;
        }

        // FindUser returns null when the attributed user (e.g. from a TSV USER column)
        // doesn't exist in the current environment's database.  Fall back to a virtual
        // ApplicationUser so the commit is still attributed to the correct name.
        var commitUser = await Database.FindUser(userName) ?? new ApplicationUser(userName);

        var count = await CommitCatalog(
            Database, initial,
            commitUser, danceIds);

        if (count == 0)
        {
            return View("Error");
        }

        ViewBag.UserName = userName;
        return View("UploadCatalogResults", (IEnumerable<m4dModels.LocalMerger>)initial.Merge);
    }

    //
    // Post: //PreviewUploadCatalog
    // Runs the full merge + service enrichment pipeline but stops before SaveSongs.
    // The resulting songs are cached in the Review so CommitPreview can save them directly.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> PreviewUploadCatalog(int fileId, string userName,
        string danceIds,
        string headers, string separator)
    {
        var review = GetReviewById(fileId);

        ViewBag.Name = "Preview Catalog";
        ViewBag.FileId = fileId;

        if (string.IsNullOrEmpty(userName))
        {
            userName = UserName;
        }

        var commitUser = await Database.FindUser(userName) ?? new ApplicationUser(userName);

        var songs = await PreviewCatalog(Database, review, commitUser, danceIds);

        if (songs.Count == 0)
        {
            return View("Error");
        }

        review.Songs = songs;
        review.UserName = userName;

        return View("PreviewBatch", songs);
    }

    //
    // Post: //CommitPreview
    // Saves the pre-merged songs that were produced by PreviewUploadCatalog.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> CommitPreview(int fileId)
    {
        var review = GetReviewById(fileId);

        if (review.Songs == null || review.Songs.Count == 0)
        {
            return View("Error");
        }

        await Database.SongIndex.SaveSongs(review.Songs);
        var mergeResults = review.Merge;
        review.Songs = null;  // free memory — songs are now in the index

        ViewBag.UserName = review.UserName;
        return View("UploadCatalogResults", (IEnumerable<m4dModels.LocalMerger>)mergeResults);
    }

    #endregion


    //
    // Get: //IndexBackup
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> IndexBackup(
        [FromServices] AppDataPaths appDataPaths,
        string name = "default",
        string filter = null,
        int writeBufferSize = 100,
        CancellationToken cancellationToken = default)
    {
        try
        {
            StartAdminTask("Index Backup");

            // Validate writeBufferSize to prevent allocation issues
            writeBufferSize = Math.Clamp(writeBufferSize, 1, 1000);

            var dt = DateTime.Now;
            var fname = $"index-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}.txt";
            var path = Path.Combine(EnsureAppData(appDataPaths), fname);

            var songFilter = filter == null ? null : Database.SearchService.GetSongFilter(filter);

            var n = 0;
            var buffer = new List<string>(writeBufferSize);

            await using (var file = System.IO.File.CreateText(path))
            {
                // Use streaming method with composite key-set pagination (no 100K skip limit)
                await foreach (var line in Database.GetSongIndex(name)
                    .BackupIndexStreamingAsync(songFilter, cancellationToken))
                {
                    buffer.Add(line);
                    n++;

                    // Write in chunks for efficiency
                    if (buffer.Count >= writeBufferSize)
                    {
                        await file.WriteAsync(string.Join(Environment.NewLine, buffer));
                        await file.WriteAsync(Environment.NewLine);
                        await file.FlushAsync(cancellationToken);

                        AdminMonitor.UpdateTask("writeSongs", n);
                        buffer.Clear();
                    }
                }

                // Write remaining buffer
                if (buffer.Count > 0)
                {
                    await file.WriteAsync(string.Join(Environment.NewLine, buffer));
                    await file.WriteAsync(Environment.NewLine);
                }
            }

            AdminMonitor.CompleteTask(true, $"Backup ({n} songs) complete to: {path}");
            return PhysicalFile(path, MediaTypeNames.Text.Plain, fname);
        }
        catch (OperationCanceledException)
        {
            return FailAdminTask("Backup cancelled by user", null);
        }
        catch (Exception e)
        {
            return FailAdminTask("Failed to backup index", e);
        }
    }

    //
    // Get: //BackupDatabase
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BackupDatabase([FromServices] AppDataPaths appDataPaths,
        bool users = true, bool tags = true, bool dances = true, bool playlists = true,
        bool searches = true, bool songs = true, string useLookupHistory = null)
    {
        try
        {
            StartAdminTask("Backup");

            var history = !string.IsNullOrWhiteSpace(useLookupHistory);

            var dt = DateTime.Now;
            var h = history ? "-lookup" : string.Empty;
            var fname = $"backup-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}{h}.txt";
            var path = Path.Combine(EnsureAppData(appDataPaths), fname);

            Database.Context.Database.SetCommandTimeout(new TimeSpan(0, 5, 0));

            using (var file = System.IO.File.CreateText(path))
            {
                if (users)
                {
                    var n = 0;
                    AdminMonitor.UpdateTask("users");
                    foreach (var line in Database.SerializeUsers())
                    {
                        file.WriteLine(line);
                        AdminMonitor.UpdateTask("users", ++n);
                    }
                }

                if (dances)
                {
                    var n = 0;
                    AdminMonitor.UpdateTask("dances");
                    foreach (var line in Database.SerializeDances())
                    {
                        file.WriteLine(line);
                        AdminMonitor.UpdateTask("dances", ++n);
                    }
                }

                if (tags)
                {
                    var n = 0;
                    AdminMonitor.UpdateTask("tags");
                    foreach (var line in Database.SerializeTags())
                    {
                        file.WriteLine(line);
                        AdminMonitor.UpdateTask("tags", ++n);
                    }
                }

                if (playlists)
                {
                    var n = 0;
                    AdminMonitor.UpdateTask("playlists");
                    foreach (var line in Database.SerializePlaylists())
                    {
                        file.WriteLine(line);
                        AdminMonitor.UpdateTask("playlists", ++n);
                    }
                }

                if (searches)
                {
                    var n = 0;
                    AdminMonitor.UpdateTask("searches");
                    foreach (var line in Database.SerializeSearches())
                    {
                        file.WriteLine(line);
                        AdminMonitor.UpdateTask("searches", ++n);
                    }
                }

                // DBKILL: Should we enable a way to do this dump from the azure search DB?
                //if (songs)
                //{
                //    Context.Configuration.LazyLoadingEnabled = false;
                //    var n = 0;
                //    AdminMonitor.UpdateTask("songs");
                //    var lines = Database.SerializeSongs(true, history);
                //    AdminMonitor.UpdateTask("writeSongs");
                //    foreach (var line in lines)
                //    {
                //        file.WriteLine(line);
                //        AdminMonitor.UpdateTask("writeSongs", ++n);
                //    }
                //    Context.Configuration.LazyLoadingEnabled = true;
                //}
            }

            AdminMonitor.CompleteTask(true, "Backup complete to: " + path);
            return PhysicalFile(path, MediaTypeNames.Text.Plain, fname);
            //AdminMonitor.CompleteTask(true, "Backup complete to: " + path);
            //var res = new FilePathResult("~/content/" + fname,System.Net.Mime.MediaTypeNames.Text.Plain);
            //res.FileDownloadName = fname;
            //return res;
        }
        catch (Exception e)
        {
            return FailAdminTask("Failed to backup database", e);
            //AdminMonitor.CompleteTask(false, "Failed to backup database", e);

            //var bytes = Encoding.UTF8.GetBytes(e.Message);
            //var stream = new MemoryStream(bytes);

            //var dt = DateTime.Now;
            //return File(stream, "text/plain", string.Format("backup-error-{0:d4}-{1:d2}-{2:d2}.txt", dt.Year, dt.Month, dt.Day));
        }
    }

    //
    // Get: //BackupTail
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BackupTail(int count = 100, DateTime? from = null, string filter = null)
    {
        var users = Database.SerializeUsers(true, from);
        var dances = Database.SerializeDances(true, from);
        var tags = Database.SerializeTags(true, from);
        var playlists = Database.SerializeTags(true, from);
        var searches = Database.SerializeSearches(true, from);

        SongFilter songFilter = null;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            songFilter = Database.SearchService.GetSongFilter(filter);
        }

        var songs = Database.SerializeSongs(true, true, count, from, songFilter);

        var s = string.Empty;
        if (users.Count > 0)
        {
            s += string.Join("\r\n", users) + "\r\n";
        }

        if (dances.Count > 0)
        {
            s += string.Join("\r\n", dances) + "\r\n";
        }

        if (tags.Count > 0)
        {
            s += string.Join("\r\n", tags) + "\r\n";
        }

        if (playlists.Count > 0)
        {
            s += string.Join("\r\n", playlists) + "\r\n";
        }

        if (searches.Count > 0)
        {
            s += string.Join("\r\n", searches) + "\r\n";
        }

        s += string.Join("\r\n", songs);

        var bytes = Encoding.UTF8.GetBytes(s);
        var stream = new MemoryStream(bytes);

        var dt = DateTime.Now;
        return File(stream, "text/plain", $"tail-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}.txt");
    }

    //
    // Get: //BackupDelta
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public ActionResult BackupDelta(IFormFile file)
    {
        var lines = UploadFile(file);

        var exclusions = new HashSet<Guid>();
        foreach (var line in lines)
        {
            if (Guid.TryParse(line, out var guid))
            {
                _ = exclusions.Add(guid);
            }
        }

        var songs = Database.SerializeSongs(true, true, -1, null, null, exclusions);

        var s = string.Join("\r\n", songs);
        var bytes = Encoding.UTF8.GetBytes(s);
        var stream = new MemoryStream(bytes);

        var dt = DateTime.Now;
        return File(stream, "text/plain", $"tail-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}.txt");
    }


    //
    // Get: //BackupTail
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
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

    //
    // Get: //RestoreDatabase
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<IActionResult> RestoreDatabase([FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] RoleManager<IdentityRole> roleManager)
    {
        await RestoreDb(userManager, roleManager);

        ViewBag.Name = "Restore Database";
        ViewBag.Success = true;
        ViewBag.Message = "Database was successfully restored.";

        return View("Results");
    }

    #endregion

    #region Search

    //
    // Get: //ResetSearchIdx
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> ResetSearchIdx(string id = "default")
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
    // Get: UpdateSearchIdx
    [Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
    public async Task<ActionResult> UpdateSearchIdx([FromServices] UpdateMessageService updateMessage)
    {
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

            await Database.UpdateIndex();

            AdminMonitor.UpdateTask("Reloading Stats");

            _ = await DanceStatsManager.LoadFromAzure(Database);

            ViewBag.Name = "Update Index";
            ViewBag.Success = true;
            ViewBag.Message = @"Index Updated";

            _ = updateMessage.Clear("UpdateSearchIdx");

            return CompleteAdminTask(true, @"UpdateSearchIdx");
        }
        catch (Exception e)
        {
            return FailAdminTask($"Reset: {e.Message}", e);
        }
    }


    #endregion

    #region Migration-Restore

    private async Task RestoreDb([FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] RoleManager<IdentityRole> roleManager, string targetMigration = null,
        bool delete = false)
    {
        var context = Database.Context;

        var useCloudDb = Configuration.GetValue<bool>("PROD_DB") || Configuration.GetValue<bool>("TEST_DB");
        if (useCloudDb)
        {
            Logger.LogInformation("Skipping migrations - PROD_DB or TEST_DB is set (schema managed by deployment pipeline)");
        }
        else
        {
            // Use a dedicated context (with PendingModelChangesWarning suppressed) for
            // all migration operations below, rather than the ambient request-scoped
            // ('Database.Context') one that doesn't have that suppression configured.
            var migrationOptions = new DbContextOptionsBuilder<DanceMusicContext>()
                .UseSqlServer(context.Database.GetConnectionString())
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options;
            using var migrationContext = new DanceMusicContext(migrationOptions);
            var migrator = migrationContext.Database.GetService<IMigrator>();

            if (delete)
            {
                // Tear the schema down to empty via down-migrations instead of
                // EnsureDeleted(): dropping and recreating the LocalDB database across
                // two connections intermittently surfaced a misleading SQL "Login
                // failed" error on the recreate. Migrating to "0" (EF Core's reserved
                // target for "before any migration was applied") achieves the same
                // empty-schema result on a single connection that's never invalidated.
                Logger.LogInformation("Clearing database schema (migrating to empty)");
                await migrator.MigrateAsync("0");
            }

            Logger.LogInformation($"Migrating to {targetMigration}");
            await migrator.MigrateAsync(targetMigration);
        }

        await ReseedDb(userManager, roleManager);

        Logger.LogInformation("Exiting RestoreDB");
    }

    private async Task ReseedDb(UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager)
    {
        await UserManagerHelpers.SeedData(userManager, roleManager, Configuration);
    }

    #endregion

    #region Utilities

    internal void SetupDiagnosticAttributes()
    {
        ViewData["CurrentLogLevel"] = loggerFilterOptions.CurrentValue.MinLevel.ToString();
        ViewData["BotReport"] = SpiderManager.CreateBotReport();
        ViewData["SearchIdx"] = SearchService.DefaultId;
        ViewData["StatsUpdateTime"] = DanceStatsManager.LastUpdate;
        ViewData["StatsUpdateSource"] = DanceStatsManager.Source;
#if DEBUG
        ViewData["Debug"] = true;
#else
        ViewData["Debug"] = false;
#endif
    }


    private IList<string> HeaderFromList(IList<string> songs)
    {
        if (songs.Count < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(songs));
        }

        var line = songs[0];

        var map = Song.BuildHeaderMap(line);

        // Kind of kludgy, but temporary build the header
        //  map to see if it's valid then pass back a comma
        // separated list of headers...
        if (map == null || map.All(p => p == null))
        {
            return null;
        }

        songs.RemoveAt(0);
        return map;
    }

    private static IList<string> FileToLines(string file)
    {
        return [.. file.Split(
            Environment.NewLine.ToCharArray(),
            StringSplitOptions.RemoveEmptyEntries)];
    }

    public static int CacheReview(Review review)
    {
        int ret;
        lock (Reviews)
        {
            Reviews.Add(review);
            ret = Reviews.Count - 1;
        }

        return ret;
    }

    private static Review GetReviewById(int id)
    {
        lock (Reviews)
        {
            return Reviews[id];
        }
    }

    // This is pretty kludgy as this is a basically a temporary
    //  store that only gets recycled on restart - but since
    //  for now it's being using primarily on the short running
    //  dev instance, it doesn't seem worthwhile to do anything
    //  more sophisticated
    private static readonly IList<Review> Reviews = [];

    #endregion
}
