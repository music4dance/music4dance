using m4d.PublicApi;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.ViewModels;

using System.Linq.Expressions;

using m4dApi;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Controllers;

/// <summary>
/// Partner API keys for the standalone partner API (m4d-api): partner developers generate and
/// revoke their own client's keys, and admins manage clients, their limits and who can issue keys.
/// See architecture/infrastructure/partner-api.md.
/// </summary>
[Authorize]
public class PartnerKeysController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<PartnerKeysController> logger,
    ServiceHealthManager serviceHealth, PartnerKeyService keys)
    : DanceMusicController(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    private const string AdminRole = DanceMusicCoreService.SiteAdminRole;
    private const string DeveloperOrAdmin = "partnerDeveloper," + DanceMusicCoreService.SiteAdminRole;

    //
    // GET: /PartnerKeys
    [Authorize(Roles = DeveloperOrAdmin)]
    public async Task<ActionResult> Index(string message = null, string error = null)
    {
        var user = await GetApplicationUser();
        return View(new PartnerKeysModel
        {
            Clients = await keys.ClientsForUser(user.Id),
            IsLive = keys.IsLive,
            Message = message,
            Error = error
        });
    }

    //
    // POST: /PartnerKeys/Generate
    // Answers with the key itself rather than redirecting, so the key is never stored anywhere to
    // survive a redirect. Reloading the page doesn't show it again.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DeveloperOrAdmin)]
    public async Task<ActionResult> Generate(string clientId, string label, bool fromAdmin = false)
    {
        if (!await CanManage(clientId))
        {
            return Forbid();
        }

        try
        {
            var issued = await keys.Issue(clientId, label, UserName);
            logger.LogInformation("{User} issued partner key {KeyId} for {Client}", UserName, issued.KeyId, clientId);
            Response.Headers.CacheControl = "no-store";
            return View("Issued", new IssuedKeyModel
            {
                Key = issued,
                ReturnAction = fromAdmin ? nameof(Clients) : nameof(Index)
            });
        }
        catch (PartnerKeyException ex)
        {
            return Back(fromAdmin, error: ex.Message);
        }
    }

    //
    // POST: /PartnerKeys/Revoke
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = DeveloperOrAdmin)]
    public async Task<ActionResult> Revoke(string keyId, bool fromAdmin = false)
    {
        var key = await Database.Context.PartnerApiKeys.FindAsync(keyId);
        if (key == null || !await CanManage(key.ClientId))
        {
            return Forbid();
        }

        _ = await keys.Revoke(keyId, UserName);
        logger.LogInformation("{User} revoked partner key {KeyId} for {Client}", UserName, keyId, key.ClientId);
        return Back(fromAdmin, $"Revoked key {keyId}. The API stops accepting it within 5 minutes.");
    }

    //
    // GET: /PartnerKeys/Clients
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> Clients(string message = null, string error = null, string manual = null)
    {
        return View(new PartnerClientsModel
        {
            Clients = await keys.AllClients(),
            VaultConnected = keys.VaultConnected,
            IsLive = keys.IsLive,
            Message = message,
            Error = error,
            ManualCommand = manual
        });
    }

    //
    // GET: /PartnerKeys/Usage?clientId=acme
    // The last 30 UTC days from the API's usage table, for an admin or the client's own developers
    [Authorize(Roles = DeveloperOrAdmin)]
    public async Task<ActionResult> Usage(string clientId, [FromServices] IPartnerUsageReader usage)
    {
        if (!await CanManage(clientId))
        {
            return Forbid();
        }

        var client = await keys.Client(clientId);
        if (client == null)
        {
            return NotFound();
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        IReadOnlyList<PartnerUsageDay> rows = [];
        string error = null;
        if (usage.IsConnected)
        {
            try
            {
                rows = await usage.Days(clientId, today.AddDays(1 - PartnerUsageReport.TrailingDays), today);
            }
            catch (Exception ex) when (ex is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException)
            {
                logger.LogWarning(ex, "Couldn't read partner usage for {Client}", clientId);
                error = "Usage isn't available right now. Try again in a few minutes.";
            }
        }

        return View(new PartnerUsageModel
        {
            Client = client,
            Report = PartnerUsageReport.Trailing(rows, today, client.SoftCap ?? PartnerDefaults.BuiltInSoftCap),
            Connected = usage.IsConnected,
            IsAdmin = User.IsInRole(AdminRole),
            Error = error
        });
    }

    //
    // GET: /PartnerKeys/Lookups?clientId=acme&show=open|resolved|all
    // Read only, for an admin or the client's own developers: the client's lookups that came back
    // fuzzy or not at all, with what music4dance did about each, most requested by the client
    // first. Doesn't drain the queue (the background drain runs every 15 minutes), and shows the
    // client's own counts, not other clients' lookups of the same track.
    [Authorize(Roles = DeveloperOrAdmin)]
    public async Task<ActionResult> Lookups(string clientId, string show = null)
    {
        if (!await CanManage(clientId))
        {
            return Forbid();
        }

        var client = await keys.Client(clientId);
        if (client == null)
        {
            return NotFound();
        }

        var view = show is PartnerLookupsModel.Resolved or PartnerLookupsModel.All ? show : PartnerLookupsModel.Open;
        var links = Database.Context.PartnerUnmatchedClients.AsNoTracking().Where(c => c.ClientId == clientId);
        var filtered = view switch
        {
            PartnerLookupsModel.All => links,
            PartnerLookupsModel.Resolved => links.Where(ResolvedLookup),
            _ => links.Where(OpenLookup),
        };
        var shown = await filtered
            .Include(c => c.Track)
            .OrderByDescending(c => c.Requests).ThenByDescending(c => c.LastSeen)
            .Take(UnmatchedPageSize)
            .ToListAsync();

        // The candidates the latest lookup got back, and the song each lookup now finds (the one
        // the ids went to, or the title-and-artist match): two Search queries for the whole page
        string error = null;
        IReadOnlyDictionary<Guid, Song> songs = new Dictionary<Guid, Song>();
        try
        {
            songs = await Database.SongIndex.FindCurrentSongs(shown.SelectMany(c =>
                c.Track.Candidates.Append(PartnerLookupsModel.SongFor(c.Track) ?? Guid.Empty)));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't load songs for the partner lookups page of {Client}", clientId);
            error = "Songs can't be shown just now. Try again in a few minutes.";
        }

        return View(new PartnerLookupsModel
        {
            Client = client,
            Lookups = shown,
            Songs = songs,
            OpenCount = await links.CountAsync(OpenLookup),
            TotalCount = await links.CountAsync(),
            Show = view,
            IsAdmin = User.IsInRole(AdminRole),
            Error = error
        });
    }

    // PartnerUnmatchedTrack.IsOpen, as queries
    private static readonly Expression<Func<PartnerUnmatchedClient, bool>> OpenLookup = c =>
        c.Track.Status == PartnerUnmatchedStatus.Pending || c.Track.Status == PartnerUnmatchedStatus.Found;

    private static readonly Expression<Func<PartnerUnmatchedClient, bool>> ResolvedLookup = c =>
        c.Track.Status != PartnerUnmatchedStatus.Pending && c.Track.Status != PartnerUnmatchedStatus.Found;

    //
    // POST: /PartnerKeys/SaveClient
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> SaveClient(string id, string name, double? ratePerSecond, int? burst,
        long? dailyCap, long? softCap, bool disabled = false, bool create = false)
    {
        try
        {
            var manual = await keys.SaveClient(id, name, ratePerSecond, burst, dailyCap, disabled, create, softCap);
            return RedirectToAction(nameof(Clients), new
            {
                message = create ? $"Added client {id}." : $"Saved client {id}.",
                manual
            });
        }
        catch (PartnerKeyException ex)
        {
            return RedirectToAction(nameof(Clients), new { error = ex.Message });
        }
    }

    //
    // POST: /PartnerKeys/AddDeveloper
    // Links an account to a client and grants it the partnerDeveloper role
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> AddDeveloper(string clientId, string userName,
        [FromServices] RoleManager<IdentityRole> roleManager)
    {
        var user = string.IsNullOrWhiteSpace(userName)
            ? null
            : await UserManager.FindByNameAsync(userName.Trim()) ?? await UserManager.FindByEmailAsync(userName.Trim());
        if (user == null)
        {
            return RedirectToAction(nameof(Clients), new { error = $"No account named {userName}." });
        }

        try
        {
            await keys.AddDeveloper(clientId, user);
        }
        catch (PartnerKeyException ex)
        {
            return RedirectToAction(nameof(Clients), new { error = ex.Message });
        }

        // Only Development seeds roles (UserManagerHelpers.SeedRoles), so the first developer
        // added on test or production creates the role; AddToRoleAsync throws if it's missing.
        var role = DanceMusicCoreService.PartnerDeveloperRole;
        if (!await roleManager.RoleExistsAsync(role))
        {
            var created = await roleManager.CreateAsync(new IdentityRole { Name = role });
            if (!created.Succeeded && !await roleManager.RoleExistsAsync(role))
            {
                return RedirectToAction(nameof(Clients), new { error = $"Couldn't create the {role} role: {Errors(created)}" });
            }
        }

        if (!await UserManager.IsInRoleAsync(user, role))
        {
            var added = await UserManager.AddToRoleAsync(user, role);
            if (!added.Succeeded)
            {
                return RedirectToAction(nameof(Clients), new { error = $"Couldn't give {user.UserName} the {role} role: {Errors(added)}" });
            }
        }

        return RedirectToAction(nameof(Clients), new { message = $"{user.UserName} can now issue keys for {clientId}." });
    }

    //
    // POST: /PartnerKeys/RemoveDeveloper
    // Keys the account issued stay active; revoke them separately
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> RemoveDeveloper(string clientId, string userId)
    {
        var user = await UserManager.FindByIdAsync(userId);
        if (user == null)
        {
            return RedirectToAction(nameof(Clients), new { error = "No such account." });
        }

        if (!await keys.RemoveDeveloper(clientId, userId) &&
            await UserManager.IsInRoleAsync(user, DanceMusicCoreService.PartnerDeveloperRole))
        {
            _ = await UserManager.RemoveFromRoleAsync(user, DanceMusicCoreService.PartnerDeveloperRole);
        }

        return RedirectToAction(nameof(Clients), new { message = $"{user.UserName} can no longer issue keys for {clientId}." });
    }

    //
    // GET: /PartnerKeys/Unmatched?show=found|all
    // Partner lookups that came back fuzzy or not at all, most requested first: the pending ones,
    // the ones found by title and artist with nothing to attach (show=found), or every one
    // (show=all; the older all=true still works). Drains the API's unmatched queue first, so the
    // list is current; ambiguous lookups go to /SharedIds.
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> Unmatched([FromServices] IPartnerUnmatchedQueue queue, string show = null,
        bool all = false, string message = null, string error = null)
    {
        PartnerDrainResult drained = null;
        if (queue.IsConnected)
        {
            using var dms = Database.GetTransientService();
            try
            {
                drained = await PartnerUnmatchedDrain.ForSongIndex(dms, logger)
                    .Drain(queue, UnmatchedPageBatches, HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                // Storage, SQL or Search trouble, an SDK timeout or the request being aborted:
                // the rows already drained still show, and the messages wait for the next drain
                logger.LogWarning(ex, "Couldn't drain the partner unmatched queue");
                error ??= "Couldn't read the API's unmatched queue just now; this list may be behind.";
            }
        }

        var view = UnmatchedView(all && show == null ? PartnerUnmatchedModel.All : show);
        var tracks = Database.Context.PartnerUnmatchedTracks.AsNoTracking();
        var filtered = view switch
        {
            PartnerUnmatchedModel.All => tracks,
            PartnerUnmatchedModel.Found => tracks.Where(t => t.Status == PartnerUnmatchedStatus.Found),
            _ => tracks.Where(t => t.Status == PartnerUnmatchedStatus.Pending),
        };
        var shown = await filtered
            .OrderByDescending(t => t.Requests).ThenByDescending(t => t.LastSeen)
            .Take(UnmatchedPageSize)
            .ToListAsync();

        // Two Search queries for the whole page, however many candidates
        IReadOnlyDictionary<Guid, Song> songs = new Dictionary<Guid, Song>();
        try
        {
            songs = await Database.SongIndex.FindCurrentSongs(
                shown.SelectMany(t => t.Candidates.Append(t.SongId ?? Guid.Empty)));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't load candidate songs for the partner unmatched page");
            error ??= "Search is unavailable, so candidate songs aren't shown.";
        }

        var source = PartnerUnmatchedDrain.SourcePrefix;
        return View(new PartnerUnmatchedModel
        {
            Tracks = shown,
            Songs = songs,
            PendingCount = await tracks.CountAsync(t => t.Status == PartnerUnmatchedStatus.Pending),
            FoundCount = await tracks.CountAsync(t => t.Status == PartnerUnmatchedStatus.Found),
            PendingPairs = await Database.Context.SharedIdCandidates.CountAsync(
                c => c.Status == SharedIdStatus.Pending && c.Source.StartsWith(source)),
            Show = view,
            Connected = queue.IsConnected,
            Drained = drained,
            Message = message,
            Error = error
        });
    }

    //
    // POST: /PartnerKeys/AttachUnmatched
    // Looks up the partner's Apple Music and Spotify ids on the services and attaches the tracks
    // (with their ISRCs) to the song. AttachTracksToSong runs the shared-id guard, so an id another
    // song holds by now becomes a shared-id candidate instead of a duplicate.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> AttachUnmatched(int id, string songId, string show = null)
    {
        var (track, stale) = await OpenTrack(id, show);
        if (track == null)
        {
            return stale;
        }

        if (!Guid.TryParse(songId?.Trim(), out var gid) ||
            !(await Database.SongIndex.FindCurrentSongs([gid])).TryGetValue(gid, out var song))
        {
            return UnmatchedBack(show, error: $"No song with id {songId}.");
        }

        var tracks = await ServiceTracks(track);
        if (tracks.Count == 0)
        {
            return UnmatchedBack(show, error: "Neither the Apple Music nor the Spotify id found a track to attach.");
        }

        await MusicServiceManager.AttachTracksToSong(Database, song, tracks);
        return await SaveResolution(track, PartnerUnmatchedStatus.Attached, song.SongId, show,
            $"Attached {string.Join(", ", tracks.Select(t => $"{t.Service} {t.TrackId}"))} to {song.Title}.");
    }

    //
    // POST: /PartnerKeys/AttachSameSongs
    // Attach ids for every pending track, most requested first, whose candidates include exactly
    // one song with the same title and artist and a length within MatchEvidence.LengthTolerance
    // (MatchEvidence.SameSong). The ISRC doesn't count against a match: a remaster or a regional
    // release dances the same. A track with two such songs is a duplicate on our side and is left
    // for a person, as is one whose ids find no track on the services.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> AttachSameSongs(string show = null)
    {
        var pending = (await Database.Context.PartnerUnmatchedTracks
                .Where(t => t.Status == PartnerUnmatchedStatus.Pending)
                .OrderByDescending(t => t.Requests).ThenByDescending(t => t.LastSeen)
                .ToListAsync())
            .Where(t => t.HasTrackId && t.Candidates.Count > 0)
            .Take(AttachSameSongsLimit)
            .ToList();
        if (pending.Count == 0)
        {
            return UnmatchedBack(show, "No pending tracks have candidates to attach.");
        }

        IReadOnlyDictionary<Guid, Song> songs;
        try
        {
            songs = await Database.SongIndex.FindCurrentSongs(pending.SelectMany(t => t.Candidates));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't load candidate songs to attach same-song matches");
            return UnmatchedBack(show, error: "Search is unavailable, so nothing was attached.");
        }

        int attached = 0, noTrack = 0, skipped = 0;
        foreach (var track in pending)
        {
            var song = PartnerUnmatchedModel.SameSongCandidate(track, songs);
            if (song == null)
            {
                continue;
            }

            var tracks = await ServiceTracks(track);
            if (tracks.Count == 0)
            {
                noTrack++;
                continue;
            }

            await MusicServiceManager.AttachTracksToSong(Database, song, tracks);
            Resolve(track, PartnerUnmatchedStatus.Attached, song.SongId);
            try
            {
                _ = await Database.Context.SaveChangesAsync();
                attached++;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another admin or the drain changed the row since it was read; the ids are
                // attached either way, and the row shows again on the next pass if it's still open
                Database.Context.Entry(track).State = EntityState.Detached;
                skipped++;
            }
        }

        logger.LogInformation("{User} attached {Attached} same-song partner tracks ({NoTrack} found no service track, {Skipped} changed meanwhile)",
            UserName, attached, noTrack, skipped);
        var notes = new[]
            {
                noTrack > 0 ? $"{noTrack} whose ids found no track on the services" : null,
                skipped > 0 ? $"{skipped} changed by someone else meanwhile" : null,
            }
            .Where(n => n != null)
            .ToArray();
        return UnmatchedBack(show,
            $"Attached ids for {attached} same-song match(es)." +
            (notes.Length > 0 ? $" Skipped {string.Join(" and ", notes)}." : string.Empty));
    }

    //
    // POST: /PartnerKeys/MarkUnmatchedAdded
    // After the song was added on the Add Song page (/Song/Augment?id=…, where the dances are
    // chosen), finds it by the partner's ids and records it. The Apple Music and Spotify ids name
    // one recording; an ISRC is often shared by compilations and remasters, so it's used only when
    // exactly one song holds it.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> MarkUnmatchedAdded(int id, string show = null)
    {
        var (track, stale) = await OpenTrack(id, show);
        if (track == null)
        {
            return stale;
        }

        var trackIds = UnmatchedTracks.Key(null, track.AppleMusicId, track.SpotifyId, null, null);
        var holders = track.HasTrackId
            ? await Database.SongIndex.FindSongsByServiceIds(trackIds.Split(','))
            : [];
        if (holders.Count == 0 && !string.IsNullOrEmpty(track.Isrc))
        {
            holders = await Database.SongIndex.FindSongsByServiceIds([UnmatchedTracks.Key(track.Isrc, null, null, null, null)]);
        }

        switch (holders.Count)
        {
            case 0:
                return UnmatchedBack(show, error: "No song holds this track's ids yet. Add it first, or dismiss it.");
            case > 1:
                return UnmatchedBack(show, error:
                    $"{holders.Count} songs hold this track's ids, so it's not clear which was added. Use Attach with the song's id.");
        }

        var song = holders[0];
        return await SaveResolution(track, PartnerUnmatchedStatus.Added, song.SongId, show,
            $"Recorded {song.Title} by {song.Artist} as added.");
    }

    //
    // POST: /PartnerKeys/CheckUnmatched
    // Confirms that a Found track's title-and-artist match is the right song. Unlike Dismiss, the
    // drain reopens it if a later lookup finds nothing.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> CheckUnmatched(int id, string show = null)
    {
        var (track, stale) = await OpenTrack(id, show);
        if (track == null)
        {
            return stale;
        }

        if (track.Status != PartnerUnmatchedStatus.Found)
        {
            return UnmatchedBack(show, error: $"{track.Title ?? track.TrackKey} isn't a title-and-artist match; nothing changed.");
        }

        var candidate = track.Candidates.Count > 0 ? track.Candidates[0] : (Guid?)null;
        return await SaveResolution(track, PartnerUnmatchedStatus.Checked, candidate, show,
            $"Marked the match for {track.Title ?? track.TrackKey} as checked.");
    }

    //
    // POST: /PartnerKeys/DismissUnmatched
    // Final: not a song we want. A Found track whose match is right is checked instead.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = AdminRole)]
    public async Task<ActionResult> DismissUnmatched(int id, string show = null)
    {
        var (track, stale) = await OpenTrack(id, show);
        if (track == null)
        {
            return stale;
        }

        return await SaveResolution(track, PartnerUnmatchedStatus.Dismissed, null, show,
            $"Dismissed {track.Title ?? track.TrackKey}.");
    }

    // The track, or the response for one that's gone or already resolved (a double submit, or a
    // stale tab after another admin acted), so an action never runs twice. Found is still open.
    private async Task<(PartnerUnmatchedTrack Track, ActionResult Stale)> OpenTrack(int id, string show)
    {
        var track = await Database.Context.PartnerUnmatchedTracks.FindAsync(id);
        if (track == null)
        {
            return (null, NotFound());
        }

        return track.IsOpen ? (track, null) : (null, AlreadyResolved(track, show));
    }

    private RedirectToActionResult AlreadyResolved(PartnerUnmatchedTrack track, string show) =>
        UnmatchedBack(show, error:
            $"{track.Title ?? track.TrackKey} was already marked {track.Status} by {track.ResolvedBy}; nothing changed.");

    // Status is a concurrency token, so a save fails if the drain or another admin changed it since
    // the track was read. The drain only moves an open track between Pending and Found, which
    // doesn't change the admin's decision, so that's applied again; another admin's resolution stands.
    private async Task<ActionResult> SaveResolution(PartnerUnmatchedTrack track, PartnerUnmatchedStatus status,
        Guid? songId, string show, string message)
    {
        Resolve(track, status, songId);
        try
        {
            _ = await Database.Context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            var entry = Database.Context.Entry(track);
            await entry.ReloadAsync();
            if (entry.State == EntityState.Detached)
            {
                return NotFound();
            }

            if (!track.IsOpen)
            {
                return AlreadyResolved(track, show);
            }

            Resolve(track, status, songId);
            _ = await Database.Context.SaveChangesAsync();
        }

        return UnmatchedBack(show, message);
    }

    private static string UnmatchedView(string show) =>
        show is PartnerUnmatchedModel.Found or PartnerUnmatchedModel.All ? show : PartnerUnmatchedModel.Pending;

    // The page drains a few batches; the background drain catches up on anything larger
    private const int UnmatchedPageBatches = 5;

    // Each attach looks up one or two tracks on the services; keep one click under a minute or so
    private const int AttachSameSongsLimit = 100;
    private const int UnmatchedPageSize = 100;

    private async Task<List<ServiceTrack>> ServiceTracks(PartnerUnmatchedTrack track)
    {
        var lookups = new[]
            {
                (Id: track.AppleMusicId, Service: MusicService.GetService(ServiceType.ITunes)),
                (Id: track.SpotifyId, Service: MusicService.GetService(ServiceType.Spotify)),
            }
            .Where(l => !string.IsNullOrEmpty(l.Id));
        var tracks = new List<ServiceTrack>();
        foreach (var (trackId, service) in lookups)
        {
            if (await MusicServiceManager.GetMusicServiceTrack(trackId, service) is { } found)
            {
                tracks.Add(found);
            }
        }

        return tracks;
    }

    private void Resolve(PartnerUnmatchedTrack track, PartnerUnmatchedStatus status, Guid? songId)
    {
        track.Status = status;
        track.SongId = songId;
        track.ResolvedBy = UserName;
        track.ResolvedAt = DateTimeOffset.UtcNow;
    }

    // Back to the view the admin acted from; the default view needs no parameter
    private RedirectToActionResult UnmatchedBack(string show, string message = null, string error = null)
    {
        var view = UnmatchedView(show);
        return RedirectToAction(nameof(Unmatched),
            new { show = view == PartnerUnmatchedModel.Pending ? null : view, message, error });
    }

    private async Task<bool> CanManage(string clientId)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return false;
        }

        if (User.IsInRole(AdminRole))
        {
            return true;
        }

        var user = await GetApplicationUser();
        return user != null && await keys.IsDeveloper(clientId, user.Id);
    }

    private RedirectToActionResult Back(bool fromAdmin, string message = null, string error = null) =>
        RedirectToAction(fromAdmin ? nameof(Clients) : nameof(Index), new { message, error });

    private static string Errors(IdentityResult result) =>
        string.Join(" ", result.Errors.Select(e => e.Description));
}
