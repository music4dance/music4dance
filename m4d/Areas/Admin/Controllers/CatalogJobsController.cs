using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// Catalog Jobs: batch jobs that edit every song in an index (individual artists, seasonal tag
/// cleanup). The filter-driven batch tools live in the song list's admin footer instead.
/// </summary>
public class CatalogJobsController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<CatalogJobsController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/CatalogJobs
    public ActionResult Index()
    {
        return View();
    }

    //
    // POST: /Admin/CatalogJobs/Artists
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
    public async Task<ActionResult> Artists(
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

            return RedirectToAdminStatus();
        }
        catch (Exception e)
        {
            return FailAdminTask($"BatchArtists ({idxName}, {mode}): {e.Message}", e);
        }
    }

    //
    // POST: /Admin/CatalogJobs/SeasonalCleanup
    // Removes the song tags Spotify-generated mix playlists added on import, and Spotify artist
    // genres for holidays that nothing else supports (SeasonalTagCleanup;
    // architecture/plans/genre-tag-quality.md). Each removal is a Tag- edit by the user that added
    // the tag. Modes:
    //   Report - no song writes; logs each removal and reports the counts
    //   Apply  - appends the Tag- edits and re-saves the changed songs
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> SeasonalCleanup(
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
                        batch.Clear();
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

            return RedirectToAdminStatus();
        }
        catch (Exception e)
        {
            return FailAdminTask($"BatchSeasonalCleanup ({idxName}, {mode}): {e.Message}", e);
        }
    }
}
