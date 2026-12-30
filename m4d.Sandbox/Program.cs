using m4d.Areas.Identity;
using m4d.Configuration;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;
using m4dModels.Sandbox;

using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;

using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.FileProviders;

// The no-external-service local server: builds on the real m4d controllers/views/middleware
// (via the ProjectReference to m4d.csproj) but replaces the SQL Server database and Azure
// Search with in-memory stand-ins from m4dModels.Sandbox, so it needs nothing installed. See
// architecture/dev-testing/contributor-test-environments.md, L1b.

const string SandboxDbName = "m4d-sandbox";
const string DefaultLocalDbConnectionString =
    "Server=(localdb)\\mssqllocaldb;Database=m4d;Trusted_Connection=True;MultipleActiveResultSets=true";

// The same dance catalog the client is built with, so the two agree on every dance and
// competition category
var danceFiles = new LocalDanceStatsFileManager(Path.GetFullPath(Path.Combine(
    Directory.GetCurrentDirectory(), "..", "m4d", "ClientApp", "src", "assets", "content")));

// Resets the static DanceLibrary.Dances registry from that catalog before
// anything touches DanceStatsManager - DanceStats.DanceObject/.DanceName resolve against this
// registry, and without it DanceStatsHostedService fails during its own startup.
await SandboxServiceFactory.LoadDances(danceFiles);

var sandboxOptions = new M4dApplicationOptions { ConfigureDatabase = false, ConfigureSearch = false };

// m4d.Sandbox has no wwwroot of its own - the real static assets (CSS/JS, the Vite manifest,
// content/*.json read via IWebHostEnvironment.WebRootFileProvider) live in m4d/wwwroot. Point
// WebRootPath there explicitly rather than leaving it null (the ASP.NET Core default when the
// convention path doesn't exist), which otherwise breaks Vite.AspNetCore's manifest lookup and
// any static-file serving. ContentRootPath stays m4d.Sandbox's own, so this project's
// appsettings.json is still what gets loaded.
var webRootPath = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "m4d", "wwwroot"));

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = webRootPath
});

builder.AddM4dApplication(connectionString: null, appOptions: sandboxOptions);

// Opt-in (SANDBOX_USE_LOCALDB=true): back this host with the real, persistent SQL LocalDB (the
// same "m4d" database the contributor-setup.md real-app path creates via
// `dotnet ef database update`) instead of the default in-memory provider. Everything else about
// the sandbox is unchanged - still LocalSearchServiceManager, still reseeds the same songs into
// an in-memory search index every run (songs are search-index-backed, never SQL-backed, so this
// doesn't make them persist) - the persistence this buys is for SQL-backed state: user accounts,
// activity log, playlists, saved searches. Requires the real-app path's migrations to already be
// applied; this host doesn't run them itself (ConfigureDatabase: false above skips that).
var useLocalDb = builder.Configuration.GetValue<bool>("SANDBOX_USE_LOCALDB");
var localDbConnectionString =
    builder.Configuration.GetConnectionString("DanceMusicContextConnection") ?? DefaultLocalDbConnectionString;

builder.Services.AddDbContext<DanceMusicContext>(options =>
{
    if (useLocalDb)
    {
        options.UseSqlServer(localDbConnectionString);
    }
    else
    {
        options.UseInMemoryDatabase(SandboxDbName);
    }
});

builder.Services.AddSingleton<ISearchServiceManager, LocalSearchServiceManager>();
builder.Services.AddSingleton<IDanceStatsManager>(new DanceStatsManager(danceFiles));

// The site search's index of the site's own pages (APIControllers/SearchController)
builder.Services.AddSingleton<IAzureClientFactory<SearchClient>, EmptyPageSearch.Factory>();

var mailDirectory = Path.Combine(builder.Environment.ContentRootPath, "..", "local", "mail");
builder.Services.AddTransient<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender>(
    _ => new FileEmailSender(mailDirectory));

// Several controllers/pages read loose content files (content/dances.json, sitemap files) via
// the injected IFileProvider using paths relative to the content root - e.g.
// DanceMusicController.ReadJsonFile's "/wwwroot/content/{name}.json". Those files live in m4d/,
// not m4d.Sandbox/ (which has no wwwroot of its own), so override AddM4dApplication's
// IFileProvider (rooted at m4d.Sandbox's own content root) to point at m4d's directory instead.
// appsettings.json/configuration loading is untouched - only file-serving is redirected.
var m4dContentRoot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "m4d"));
var m4dFileProvider = new CompositeFileProvider(
    new PhysicalFileProvider(m4dContentRoot),
    new EmbeddedFileProvider(typeof(m4d.Utilities.GlobalState).Assembly));
builder.Services.AddSingleton<IFileProvider>(m4dFileProvider);

var app = builder.Build();

var serviceHealth = app.Services.GetRequiredService<ServiceHealthManager>();
serviceHealth.MarkHealthy("Database");

using (var scope = app.Services.CreateScope())
{
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    await UserManagerHelpers.SeedData(userManager, roleManager, builder.Configuration);
}

// Kestrel has to start before the songs can be seeded (see StartAsync below), so answer 503 until
// they are. Otherwise a client that waits for the server, as Playwright's webServer check does,
// would start on an empty song library.
var seeded = false;
app.Use(async (context, next) =>
{
    if (!Volatile.Read(ref seeded))
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";
        // Reloads the page in a browser that a launch profile opened too early
        context.Response.Headers["Refresh"] = "1";
        await context.Response.WriteAsync("The sandbox is still seeding its songs. Try again in a moment.");
        return;
    }

    await next(context);
});

await app.UseM4dPipeline(connectionString: null, useProdDb: false, useTestDb: false, appOptions: sandboxOptions);

// Starts Kestrel and runs every IHostedService.StartAsync - including DanceStatsHostedService,
// which calls IDanceStatsManager.Initialize(). Song seeding needs that to have already happened
// (DanceStats.Instance is null until then), so it can't run before this point, and
// DanceStatsManager.Initialize throws if called twice - so it can't be done manually either.
await app.StartAsync();

List<(Guid Id, string Title)> seededSongs;
using (var scope = app.Services.CreateScope())
{
    var sp = scope.ServiceProvider;

    // dancestatistics.txt (the sandbox's already-public, PII-cleaned dataset) carries a real
    // song history in its "cachedSongs" array - LocalDanceStatsFileManager clears that array
    // before handing the file to DanceStatsManager (so the stats cache starts empty each run),
    // but the same entries are exactly what SeedSongs loads here into the actual song database,
    // via the same Song.Create serialized-format path tests use (see testing-patterns.md /
    // CLAUDE.md).
    var dms = new DanceMusicService(
        sp.GetRequiredService<DanceMusicContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
        sp.GetRequiredService<ISearchServiceManager>(), sp.GetRequiredService<IDanceStatsManager>());

    // Not with LocalDB: that database is persistent, and usually loaded with its own dances and users
    if (!useLocalDb)
    {
        await SeedDances(dms);
    }
    seededSongs = await SeedSongs(dms, seedVoters: !useLocalDb);
}

Volatile.Write(ref seeded, true);

PrintStartupBanner(app, builder.Configuration, seededSongs, useLocalDb);

await app.WaitForShutdownAsync();

static async Task<List<(Guid Id, string Title)>> SeedSongs(DanceMusicService dms, bool seedVoters)
{
    var rawSongs = await SandboxServiceFactory.LoadCachedSongs();

    // The artist splitter's save hook stays dormant until this pseudo user exists (so that
    // deploying it to production changes nothing on its own - see individual-artists.md §7).
    // Creating it here means the seeded songs arrive with their individual artists already
    // split, which is what the artist index and artist pages need to show anything.
    if (await dms.FindUser(Song.ArtistBotUser) == null)
    {
        _ = await dms.AddPseudoUser(Song.ArtistBotUser, $"{Song.ArtistBotUser}@music4dance.net");
    }

    var songs = new List<Song>();
    foreach (var raw in rawSongs)
    {
        try
        {
            songs.Add(await Song.Create(raw, dms));
        }
        catch (Exception ex)
        {
            // A handful of historical entries may not survive being replayed against the
            // sandbox's trimmed dance/tag registry - skip and keep going rather than let one
            // bad entry take down every dev's clean-slate startup.
            Console.WriteLine($"WARNING: Skipped a seed song that failed to load: {ex.Message}");
        }
    }

    if (seedVoters)
    {
        await SeedVoters(dms.UserManager, songs);
    }

    await dms.SongIndex.SaveSongs(songs);

    return [.. songs.Select(s => (s.SongId, s.Title))];
}

// The database's side of the dances, which holds what an admin can edit on a dance page: its
// description and links. Without these rows that edit is a 404 (DanceMusicCoreService.EditDance).
static async Task SeedDances(DanceMusicService dms)
{
    var stats = dms.DanceStats;
    dms.Context.Dances.AddRange(stats.Dances.Concat(stats.Groups)
        .GroupBy(d => d.DanceId)
        .Select(g => g.First())
        .Select(d => new Dance
        {
            Id = d.DanceId,
            Description = d.Description ?? "",
            DanceLinks = [.. (d.DanceLinks ?? []).Select(l => new DanceLink
            {
                Id = l.Id, DanceId = d.DanceId, Description = l.Description, Link = l.Link
            })],
        }));
    _ = await dms.Context.SaveChangesAsync();
}

// Creates the users that the seeded songs' histories name. A history user the database doesn't know
// is sent to anonymous visitors as *UNAVAILABLE* (UserMapper.AnonymizeAll), and the client then
// counts all of a song's voters as that one user, so its vote totals disagree with the server's.
static async Task SeedVoters(UserManager<ApplicationUser> userManager, IEnumerable<Song> songs)
{
    var voters = songs
        .SelectMany(s => s.SongProperties)
        .Where(p => p.BaseName == Song.UserField && !string.IsNullOrWhiteSpace(p.Value))
        .Select(p => new ModifiedRecord(p.Value))
        .GroupBy(m => m.UserName, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First())
        .ToList();

    foreach (var voter in voters)
    {
        if (await userManager.FindByNameAsync(voter.UserName) != null)
        {
            continue;
        }

        // The email's domain is what marks a pseudo user (ApplicationUser.IsPseudo)
        var result = await userManager.CreateAsync(new ApplicationUser
        {
            UserName = voter.UserName,
            Email = $"{Guid.NewGuid():N}@{(voter.IsPseudo ? "music4dance.net" : "example.com")}",
            EmailConfirmed = true,
            Privacy = (byte)(voter.IsPseudo ? 255 : 0),
        });
        if (!result.Succeeded)
        {
            Console.WriteLine($"WARNING: Skipped the seed user '{voter.UserName}': " +
                string.Join("; ", result.Errors.Select(e => e.Description)));
        }
    }

    // A request that came in while this ran may have cached the user list without them
    UserMapper.Clear();
}

static void PrintStartupBanner(
    WebApplication app, IConfiguration configuration, List<(Guid Id, string Title)> seededSongs, bool useLocalDb)
{
    var addresses = app.Urls.Count > 0 ? string.Join(", ", app.Urls) : "(see 'Now listening on' above)";
    var baseUrl = app.Urls.FirstOrDefault();

    Console.WriteLine();
    Console.WriteLine("========================================================================");
    Console.WriteLine(" music4dance sandbox — no external services, nothing installed");
    Console.WriteLine("========================================================================");
    Console.WriteLine($" Listening on: {addresses}");
    if (useLocalDb)
    {
        Console.WriteLine(" SANDBOX_USE_LOCALDB=true: using the real, persistent SQL LocalDB (\"m4d\")");
        Console.WriteLine(" instead of in-memory - user accounts/activity/playlists persist across");
        Console.WriteLine(" restarts. Songs still reseed fresh each run (they're search-index-backed,");
        Console.WriteLine(" not SQL-backed, so this doesn't change that part).");
    }
    Console.WriteLine();
    Console.WriteLine(" Seeded accounts (see appsettings.json to change, or set the env vars");
    Console.WriteLine(" M4D_ADMIN_USER/M4D_TEST_USER/M4D_EDITOR_USER + _PASSWORD before running):");
    PrintSeededUser(configuration, "admin", "canTag, canEdit, siteAdmin", "M4D_ADMIN_USER");
    PrintSeededUser(configuration, "plain, roleless", "voting/tagging as an ordinary user", "M4D_TEST_USER");
    PrintSeededUser(configuration, "canEdit only", "bulk tag removal / full song edit", "M4D_EDITOR_USER");
    Console.WriteLine();
    Console.WriteLine($" Seeded {seededSongs.Count} songs (here are a few to start with):");
    foreach (var (id, title) in seededSongs.Take(8))
    {
        Console.WriteLine($"   - {baseUrl}/Song/Details/{id}  ({title})");
    }
    if (seededSongs.Count > 8)
    {
        Console.WriteLine($"   ... and {seededSongs.Count - 8} more, through the song library");
    }
    Console.WriteLine();
    Console.WriteLine(" ⚠ Search relevance is NOT representative - SongIndexLocal is an in-memory");
    Console.WriteLine("   stand-in for Azure Search using simple substring/LINQ matching, not real ranking.");
    Console.WriteLine(useLocalDb
        ? " ⚠ Songs are in-memory and reseed fresh every run; SQL-backed state (accounts,"
            + " activity, playlists) persists in the LocalDB."
        : " ⚠ All state is in-memory. Ctrl+C and re-run for a clean slate.");
    Console.WriteLine("========================================================================");
    Console.WriteLine();
}

static void PrintSeededUser(IConfiguration configuration, string role, string covers, string envVarPrefix)
{
    var name = configuration[envVarPrefix];
    if (!string.IsNullOrEmpty(name))
    {
        Console.WriteLine($"   - {name,-10} ({role}) — {covers}");
    }
}

// The sandbox has no index of the site's pages, so a page search finds nothing
internal sealed class EmptyPageSearch : SearchClient
{
    public override Task<Response<SearchResults<T>>> SearchAsync<T>(
        string searchText, SearchOptions options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Response.FromValue(
            SearchModelFactory.SearchResults<T>([], 0, null, null, null), null));

    internal sealed class Factory : IAzureClientFactory<SearchClient>
    {
        public SearchClient CreateClient(string name) => new EmptyPageSearch();
    }
}
