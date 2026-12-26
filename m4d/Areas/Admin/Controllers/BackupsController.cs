using m4d.Areas.Identity;
using m4d.Configuration;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Azure.Identity;
using Azure.Storage.Blobs;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

using System.IO.Compression;
using System.Net.Mime;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// Backup &amp; Restore (architecture/infrastructure/data-layer.md § Admin backup files): back up
/// the SQL tables and the search index, and load them back. The reload-local-data skill drives
/// ReloadDatabase and LoadIndex.
/// </summary>
public class BackupsController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<BackupsController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    /// <summary>The per-table flags BackupDatabase used to take, now refused</summary>
    private static readonly string[] LegacyBackupParameters =
        ["users", "dances", "tags", "playlists", "searches", "songs", "useLookupHistory"];

    /// <summary>The tables BackupDatabase can write, in the order a backup file holds them</summary>
    public static IReadOnlyList<string> BackupTables { get; } =
        ["users", "dances", "tags", "playlists", "searches"];

    //
    // GET: /Admin/Backups
    public ActionResult Index()
    {
        return View();
    }

    //
    // GET: /Admin/Backups/BackupDatabase[?tables=users,playlists]
    // Writes the SQL tables (users, dances, tags, playlists and searches) to App_Data and
    // downloads the file. With no tables named it's the full backup, backup-YYYY-MM-DD.txt, that
    // ReloadDatabase restores; with some, the file name lists them (backup-YYYY-MM-DD-users.txt)
    // so a partial backup can't be mistaken for a full one. Songs live in the search index:
    // BackupIndex backs those up.
    public ActionResult BackupDatabase([FromServices] AppDataPaths appDataPaths, string tables = null)
    {
        // The old per-table flags (users=false, ...) would otherwise be ignored, and a request
        // meant as a partial backup would quietly download everything, user accounts included
        var legacy = LegacyBackupParameters
            .Where(p => Request?.Query.ContainsKey(p) == true)
            .ToList();
        if (legacy.Count > 0)
        {
            return BadRequest(
                $"BackupDatabase no longer takes {string.Join(", ", legacy)}. " +
                $"Name the tables instead: tables={string.Join(",", BackupTables)}.");
        }

        var requested = (tables ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        var unknown = requested
            .Where(t => !BackupTables.Contains(t, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (unknown.Count > 0)
        {
            return BadRequest(
                $"Unknown backup table(s): {string.Join(", ", unknown)}. " +
                $"Use any of: {string.Join(", ", BackupTables)}.");
        }

        // In the order ReloadDatabase reads them, whatever order they were asked for in
        IReadOnlyList<string> selected = requested.Count == 0
            ? BackupTables
            : [.. BackupTables.Where(t => requested.Contains(t, StringComparer.OrdinalIgnoreCase))];

        try
        {
            StartAdminTask("Backup");

            var dt = DateTime.Now;
            var suffix = requested.Count == 0 ? string.Empty : "-" + string.Join("-", selected);
            var fname = $"backup-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}{suffix}.txt";
            var path = Path.Combine(EnsureAppData(appDataPaths), fname);

            Database.Context.Database.SetCommandTimeout(new TimeSpan(0, 5, 0));

            using (var file = System.IO.File.CreateText(path))
            {
                foreach (var table in selected)
                {
                    var lines = table switch
                    {
                        "users" => Database.SerializeUsers(),
                        "dances" => Database.SerializeDances(),
                        "tags" => Database.SerializeTags(),
                        "playlists" => Database.SerializePlaylists(),
                        "searches" => Database.SerializeSearches(),
                        _ => throw new InvalidOperationException($"No serializer for {table}")
                    };

                    var n = 0;
                    AdminMonitor.UpdateTask(table);
                    foreach (var line in lines)
                    {
                        file.WriteLine(line);
                        AdminMonitor.UpdateTask(table, ++n);
                    }
                }
            }

            AdminMonitor.CompleteTask(true, "Backup complete to: " + path);
            return PhysicalFile(path, MediaTypeNames.Text.Plain, fname);
        }
        catch (Exception e)
        {
            return FailAdminTask("Failed to backup database", e);
        }
    }

    //
    // GET: /Admin/Backups/BackupIndex[?name=SongIndexTest]
    // Streams every song in the index to App_Data as index-YYYY-MM-DD.txt and downloads it
    public async Task<ActionResult> BackupIndex(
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
    // POST: /Admin/Backups/ReloadDatabase
    //  Reload: wipe the database and load the file
    //  Update: load the file's rows over the existing ones
    //  Admin:  like Update, but a song section is applied through AdminEditSong
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = int.MaxValue)]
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

    private async Task RestoreDb(UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager, string targetMigration = null,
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

            if (delete)
            {
                // The request-scoped context still tracks the rows read before the wipe, notably
                // the signed-in user (DanceMusicController.OnActionExecutionAsync loads it). EF's
                // FindAsync checks the tracker first, so LoadUsers' FindByIdAsync would return that
                // stale user for its backup line, take the update path, and fail on SaveChanges
                // with an FK violation inserting its logins or roles. Forget them all.
                context.ChangeTracker.Clear();
            }
        }

        await UserManagerHelpers.SeedData(userManager, roleManager, Configuration);

        Logger.LogInformation("Exiting RestoreDB");
    }

    //
    // POST: /Admin/Backups/LoadIndex
    // Loads an index backup into idxName. With reset (the default, which reload-local-data
    // relies on) the index is emptied first; without it the backup's songs are merged in.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = int.MaxValue)]
    public async Task<ActionResult> LoadIndex(IFormFile fileUpload, string idxName = "default",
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
    // POST: /Admin/Backups/LoadUsage (incremental - appends to existing data)
    [HttpPost]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(ValueLengthLimit = int.MaxValue, MultipartBodyLengthLimit = int.MaxValue)]
    public async Task<ActionResult> LoadUsage(IFormFile fileUpload, int batchSize = 5000, bool keepId = false)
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

            await using var stream = OpenUsageFile(fileUpload.OpenReadStream(), fileUpload.FileName);
            using var tr = new StreamReader(stream);

            var count = keepId
                ? await LoadUsageKeepingIdsAsync(UsageLogTsv.Read(tr), validBatchSize, truncate: false)
                : await LoadUsageRecordsAsync(UsageLogTsv.Read(tr), validBatchSize);

            return CompleteAdminTask(true, $"Usage Loaded (incremental{(keepId ? ", keeping Ids" : "")}): {count} records");
        }
        catch (Exception e)
        {
            return FailAdminTask($"UploadUsage: {e.Message}", e);
        }
    }

    //
    // POST: /Admin/Backups/LoadUsageFromAppData (streams large file from AppData directory)
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> LoadUsageFromAppData(
        [FromServices] AppDataPaths appDataPaths,
        string fileName = "usage.tsv",
        int batchSize = 5000,
        bool truncate = true,
        bool keepId = false)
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

            if (truncate && !keepId)
            {
                AdminMonitor.UpdateTask("Truncating table");
                _ = await Database.Context.Database.ExecuteSqlRawAsync("TRUNCATE TABLE UsageLog");
            }

            AdminMonitor.UpdateTask("Streaming file");

            // Use large buffer for efficient streaming of large files
            await using var stream = OpenUsageFile(new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                useAsync: true), safeFileName);

            using var tr = new StreamReader(stream, bufferSize: 65536);

            var count = keepId
                ? await LoadUsageKeepingIdsAsync(UsageLogTsv.Read(tr), validBatchSize, truncate)
                : await LoadUsageRecordsAsync(UsageLogTsv.Read(tr), validBatchSize);

            return CompleteAdminTask(true, $"Usage Loaded from AppData: {count:N0} records");
        }
        catch (Exception e)
        {
            return FailAdminTask($"LoadUsageFromAppData: {e.Message}", e);
        }
    }

    //
    // POST: /Admin/Backups/PullUsage (not in Production)
    // Loads the usage export files (container usage-logs in m4dlogs: the archive and the nightly
    // UsageLogExportService files) whose rows are newer than the local table's, keeping
    // production's Ids. Files already in local/logs/usage (fetch_logs.py usage) are read from
    // there; the rest are downloaded into it. Signs in as you (az login, or Visual Studio / VS
    // Code), which needs Storage Blob Data Reader on m4dlogs.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult PullUsage([FromServices] IWebHostEnvironment environment, bool truncate = false)
    {
        if (environment.IsProduction())
        {
            return NotFound();
        }

        var container = new Uri(Configuration["UsageLog:PullContainer"] ?? UsageLogExportSetup.DefaultPullContainer);
        var folder = Configuration["UsageLog:LocalFolder"]
            ?? Path.GetFullPath(Path.Combine(environment.ContentRootPath, "..", "local", "logs", "usage"));
        return RunAdminTask("PullUsage", async dms =>
        {
            // Your own sign-in, not the app's: a service principal in AZURE_* settings may not
            // have a role on m4dlogs
            var credential = new ChainedTokenCredential(new AzureCliCredential(), new DefaultAzureCredential(
                new DefaultAzureCredentialOptions
                {
                    ExcludeEnvironmentCredential = true,
                    ExcludeManagedIdentityCredential = true,
                    ExcludeWorkloadIdentityCredential = true,
                }));
            var pull = new UsageLogPull(folder, new BlobUsageLogFileStore(new BlobContainerClient(container, credential)));

            await using var connection = new SqlConnection(dms.Context.Database.GetConnectionString());
            await connection.OpenAsync();
            if (truncate)
            {
                AdminMonitor.UpdateTask("Truncating table");
                await SqlUsageLogSink.TruncateAsync(connection, CancellationToken.None);
            }
            var afterId = await SqlUsageLogSink.MaxIdAsync(connection, CancellationToken.None);
            var result = await pull.PullAsync(afterId, new SqlUsageLogSink(connection), 5000,
                (phase, rows) => AdminMonitor.UpdateTask(phase, (int)Math.Min(rows, int.MaxValue)),
                CancellationToken.None);

            var message = result.Files == 0
                ? $"nothing newer than Id {afterId:N0}"
                : $"{result.Rows:N0} rows from {result.Files} file(s) ({result.Downloaded} downloaded), "
                    + $"Id {afterId + 1:N0} to {result.LastId:N0}";
            return result.StoreError == null
                ? message
                : $"{message}. Only the files in {folder} were read: couldn't list {container} ({result.StoreError})";
        });
    }

    /// <summary>A usage file's stream, decompressed when the name ends in .gz.</summary>
    private static Stream OpenUsageFile(Stream stream, string name) =>
        name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(stream, CompressionMode.Decompress)
            : stream;

    /// <summary>
    /// Loads <paramref name="records"/> keeping their Ids (production's, in an export file),
    /// skipping those at or below the table's highest Id, so a rerun adds nothing twice.
    /// </summary>
    private async Task<long> LoadUsageKeepingIdsAsync(IEnumerable<UsageLog> records, int batchSize, bool truncate)
    {
        await using var connection = new SqlConnection(Database.Context.Database.GetConnectionString());
        await connection.OpenAsync();
        if (truncate)
        {
            AdminMonitor.UpdateTask("Truncating table");
            await SqlUsageLogSink.TruncateAsync(connection, CancellationToken.None);
        }
        var afterId = await SqlUsageLogSink.MaxIdAsync(connection, CancellationToken.None);
        AdminMonitor.UpdateTask($"Loading records after Id {afterId:N0}");
        var (added, _) = await UsageLogLoader.LoadAsync(records, afterId, new SqlUsageLogSink(connection), batchSize,
            n => AdminMonitor.UpdateTask("Loading records", (int)Math.Min(n, int.MaxValue)), CancellationToken.None);
        return added;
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
}
