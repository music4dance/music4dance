using m4d.Controllers;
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
/// Upload Catalog: paste or upload a list of songs, review how they match the catalog, optionally
/// preview the merged songs, then commit them. Each upload is held in memory (a Review) between
/// those steps.
/// </summary>
public class UploadCatalogController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<UploadCatalogController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/UploadCatalog[?preset=dwts]
    // The form's fields start from the preset (UploadCatalogPreset), and any field given here
    // overrides it
    [HttpGet]
    public ActionResult Index(string preset = null, string separator = null,
        string headers = null, string dances = null, string artist = null, string album = null,
        string user = null, string tags = null)
    {
        var selected = UploadCatalogPreset.Find(preset);
        ViewBag.Preset = selected;
        if (selected != null)
        {
            separator ??= selected.Separator;
            headers ??= selected.Headers;
            user ??= selected.User;
            tags ??= selected.Tags;
        }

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
    // POST: /Admin/UploadCatalog
    // Parses the songs and matches them against the catalog, then shows the review
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Index(IFormFile file, string songs,
        string separator,
        string headers, string user, string dances, string artist, string album, string tags,
        int? season = null, int? episode = null)
    {
        ViewBag.Name = "Upload Catalog";

        // The DWTS preset's Season and Episode fields become tags of their own
        tags = UploadCatalogPreset.AddSeasonAndEpisode(tags, season, episode);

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

        // ReSharper disable once InvertIf
        if (newSongs.Count > 0)
        {
            var results =
                await SongIndex.MatchSongs(newSongs, DanceMusicCoreService.MatchMethod.Merge);
            var review = new Review { Merge = results };
            ViewBag.FileId = CacheReview(review);
            return View("Review", review.Merge);
        }

        ViewBag.ErrorMessage = "No songs were found in the upload.";
        return View("Error");
    }

    //
    // POST: /Admin/UploadCatalog/Commit
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Commit(int fileId, string userName,
        string danceIds,
        string headers, string separator)
    {
        var initial = GetReviewById(fileId);
        if (initial == null)
        {
            return ReviewMissing();
        }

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

        if (!initial.TryBeginCommit())
        {
            return AlreadyCommitted(initial);
        }

        var count = 0;
        try
        {
            count = await CommitCatalog(
                Database, initial,
                commitUser, danceIds);
        }
        finally
        {
            initial.EndCommit(count > 0);
        }

        if (count == 0)
        {
            ViewBag.ErrorMessage = "Nothing was saved: the upload had no songs to merge.";
            return View("Error");
        }

        initial.UserName = userName;
        ViewBag.UserName = userName;
        return View("Committed", (IEnumerable<LocalMerger>)initial.Merge);
    }

    //
    // POST: /Admin/UploadCatalog/Preview
    // Runs the full merge + service enrichment pipeline but stops before SaveSongs.
    // The resulting songs are cached in the Review so CommitPreview can save them directly.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Preview(int fileId, string userName,
        string danceIds,
        string headers, string separator)
    {
        var review = GetReviewById(fileId);
        if (review == null)
        {
            return ReviewMissing();
        }

        if (review.IsCommitted)
        {
            return AlreadyCommitted(review);
        }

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
            ViewBag.ErrorMessage = "Nothing to preview: the upload had no songs to merge.";
            return View("Error");
        }

        review.Songs = songs;
        review.UserName = userName;

        return View("Preview", songs);
    }

    //
    // POST: /Admin/UploadCatalog/CommitPreview
    // Saves the pre-merged songs that were produced by Preview.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> CommitPreview(int fileId)
    {
        var review = GetReviewById(fileId);
        if (review == null)
        {
            return ReviewMissing();
        }

        // Claim the commit first, so a second post of this form (a double-click, a refresh, or
        // Back and resubmit) shows the earlier results instead of an error or a second save
        if (!review.TryBeginCommit())
        {
            return AlreadyCommitted(review);
        }

        if (review.Songs == null || review.Songs.Count == 0)
        {
            review.EndCommit(false);
            ViewBag.ErrorMessage = "There are no previewed songs to commit. Run Preview Properties again.";
            return View("Error");
        }

        var saved = false;
        try
        {
            await Database.SongIndex.SaveSongs(review.Songs);
            saved = true;
        }
        finally
        {
            review.EndCommit(saved);
        }

        var mergeResults = review.Merge;
        review.Songs = null;  // free memory — songs are now in the index

        ViewBag.UserName = review.UserName;
        return View("Committed", (IEnumerable<LocalMerger>)mergeResults);
    }

    private static IList<string> HeaderFromList(IList<string> songs)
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

    private static int CacheReview(Review review)
    {
        lock (Reviews)
        {
            Reviews.Add(review);
            return Reviews.Count - 1;
        }
    }

    // Null when the id isn't in the cache, e.g. after the server restarted
    private static Review GetReviewById(int id)
    {
        lock (Reviews)
        {
            return id >= 0 && id < Reviews.Count ? Reviews[id] : null;
        }
    }

    private ActionResult ReviewMissing()
    {
        ViewBag.ErrorMessage =
            "This upload is no longer available, probably because the server restarted. " +
            "<a href=\"/Admin/UploadCatalog\">Upload the catalog again</a>.";
        return View("Error");
    }

    // A second commit of the same upload: show the earlier results rather than saving again
    private ActionResult AlreadyCommitted(Review review)
    {
        if (!review.IsCommitted)
        {
            ViewBag.ErrorMessage =
                "This upload is still being committed by an earlier request. " +
                "Wait a moment, then check the songs before trying again.";
            return View("Error");
        }

        ViewBag.AlreadyCommitted = true;
        ViewBag.UserName = review.UserName;
        return View("Committed", (IEnumerable<LocalMerger>)review.Merge);
    }

    // This is pretty kludgy as this is a basically a temporary
    //  store that only gets recycled on restart - but since
    //  for now it's being using primarily on the short running
    //  dev instance, it doesn't seem worthwhile to do anything
    //  more sophisticated
    private static readonly IList<Review> Reviews = [];
}
