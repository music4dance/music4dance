using System.IO.Compression;

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

using m4d.Utilities;

using m4dModels;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace m4d.Services;

/// <summary>
/// The usage export files (<see cref="UsageLogFileName"/>) in container <c>usage-logs</c>: read by
/// the local Pull usage from production, written by <see cref="UsageLogExportService"/>.
/// </summary>
public interface IUsageLogFileStore
{
    /// <summary>The names of every stored file, with their folders (<c>archive/</c>, <c>daily/</c>).</summary>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Copies <paramref name="name"/> into <paramref name="destination"/>.</summary>
    Task DownloadAsync(string name, Stream destination, CancellationToken cancellationToken);

    /// <summary>
    /// Stores <paramref name="content"/> as <paramref name="name"/>. Returns false, and changes
    /// nothing, when a file of that name already exists: an export file is never replaced.
    /// </summary>
    Task<bool> CreateAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);
}

public sealed class BlobUsageLogFileStore(BlobContainerClient container) : IUsageLogFileStore
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken)
    {
        var names = new List<string>();
        await foreach (var blob in container.GetBlobsAsync(new GetBlobsOptions(), cancellationToken))
        {
            names.Add(blob.Name);
        }
        return names;
    }

    public async Task DownloadAsync(string name, Stream destination, CancellationToken cancellationToken)
    {
        _ = await container.GetBlobClient(name).DownloadToAsync(destination, cancellationToken);
    }

    public async Task<bool> CreateAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        try
        {
            _ = await container.GetBlobClient(name).UploadAsync(BinaryData.FromBytes(content), new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/gzip" },
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            }, cancellationToken);
            return true;
        }
        catch (RequestFailedException e) when (e.Status == 409 || e.ErrorCode == BlobErrorCode.BlobAlreadyExists)
        {
            return false;
        }
    }
}

/// <summary>
/// Copies new UsageLog rows to blob storage every night, as gzip-compressed TSV files
/// (<see cref="UsageLogTsv.Write"/>) named <c>daily/usage-&lt;yyyy-MM-dd&gt;-&lt;firstId&gt;-&lt;lastId&gt;.tsv.gz</c>,
/// beside the one-time <c>archive/</c> files. Registered only when UsageLog:ExportContainer is
/// set (<see cref="Configuration.UsageLogExportSetup"/>).
/// <list type="bullet">
/// <item>It keeps no state. The watermark is the highest last Id in the stored names, archive
/// included, so a failed or missed night is caught up by the next run.</item>
/// <item>Rows are read by clustered Id range, <see cref="ChunkRows"/> at a time, so a run reads
/// only the new rows. It takes MAX(Id), then waits <see cref="SettleDelay"/> before reading, so
/// an insert that already had an Id below it has committed: an Id passed over is never exported.</item>
/// <item>A file holds at most <see cref="FileRows"/> rows; a long catch-up writes several. Each
/// chunk goes into the gzip stream as it's read, so only one chunk's rows are held at a time.</item>
/// <item>A file's first Id is one past the watermark, not its first row's, so the files' ranges
/// touch end to end (as the archive's do): a gap between them is a missing file.</item>
/// <item>Files are created, never replaced. If a second instance got there first, the run stops
/// and the next one starts from that instance's file. Two instances can still write overlapping
/// files (each reading a different MAX(Id)); the local pull skips the Ids it already has.</item>
/// <item>Nothing a run throws escapes: a failure is a warning, retried at the next run. An
/// exception out of a BackgroundService stops the host by default.</item>
/// <item>After a nightly run's export succeeds, <see cref="TrimAsync"/> deletes the rows older than
/// <see cref="RetentionMonths"/>, but only those the files cover: <see cref="ExportedThrough"/>.
/// Not after the run at startup, which can be at a busy time.</item>
/// </list>
/// See architecture/observability/usage-tracking.md (Export to blob storage).
/// </summary>
public class UsageLogExportService(
    IUsageLogFileStore store, IServiceScopeFactory scopeFactory, ILogger<UsageLogExportService> logger,
    TimeProvider timeProvider) : BackgroundService
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(10);

    /// <summary>The time of day (UTC) of the nightly run: 2 a.m. in the Pacific winter.</summary>
    public static readonly TimeSpan RunAtUtc = TimeSpan.FromHours(10);

    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromMinutes(1);
    public int ChunkRows { get; init; } = 5000;
    public int FileRows { get; init; } = 100_000;

    /// <summary>How long rows stay in the table, in months; 0 keeps them all (UsageLog:RetentionMonths).</summary>
    public int RetentionMonths { get; init; }

    /// <summary>
    /// Rows per DELETE. Each deleted row costs a random page read in IX_UsageLog_UsageId, and the
    /// S0 manages about 100 of those a second (architecture/runbooks/usage-log-purge.md), so a
    /// batch takes a few seconds at most.
    /// </summary>
    public int DeleteRows { get; init; } = 500;

    /// <summary>
    /// The least wait between DELETEs. Each wait is at least as long as the batch before it took,
    /// so the deletes have the database's IO at most half the time.
    /// </summary>
    public TimeSpan DeletePause { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a run deletes for, at most; the next run carries on.</summary>
    public TimeSpan DeleteBudget { get; init; } = TimeSpan.FromMinutes(45);

    private static readonly TimeSpan StatisticsTimeout = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstDelay, timeProvider, stoppingToken);
            await TryExportAsync(trim: false, stoppingToken);
            while (true)
            {
                await Task.Delay(UntilNextRun(timeProvider.GetUtcNow()), timeProvider, stoppingToken);
                await TryExportAsync(trim: true, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; the next process catches up from the watermark.
        }
    }

    /// <summary>The time from <paramref name="now"/> to the next <see cref="RunAtUtc"/>.</summary>
    public static TimeSpan UntilNextRun(DateTimeOffset now)
    {
        var next = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero) + RunAtUtc;
        return (next > now ? next : next.AddDays(1)) - now;
    }

    /// <summary>
    /// <see cref="ExportAsync"/>, then <see cref="TrimAsync"/> if <paramref name="trim"/>, on a
    /// scope of its own, with any failure other than shutdown logged. A failed export skips the
    /// trim.
    /// </summary>
    public async Task TryExportAsync(bool trim, CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<DanceMusicContext>();
            _ = await ExportAsync(context, stoppingToken);
            if (trim)
            {
                _ = await TrimAsync(context, stoppingToken);
            }
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "[UsageExport] Export or trim failed; retrying at the next run");
        }
    }

    /// <summary>Exports every row past the watermark. Returns the number of rows exported.</summary>
    public async Task<long> ExportAsync(DanceMusicContext context, CancellationToken cancellationToken)
    {
        var names = await store.ListAsync(cancellationToken);
        var watermark = names.Select(UsageLogFileName.Parse).Where(f => f != null)
            .Select(f => f.LastId).DefaultIfEmpty(0).Max();

        var through = await context.UsageLog.MaxAsync(u => (long?)u.Id, cancellationToken) ?? 0;
        if (through <= watermark)
        {
            logger.LogInformation("[UsageExport] Nothing new past Id {Watermark}", watermark);
            return 0;
        }
        await Task.Delay(SettleDelay, timeProvider, cancellationToken);

        var day = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var after = watermark;
        long total = 0;
        var files = 0;
        while (after < through)
        {
            using var buffer = new MemoryStream();
            var (count, lastId) = await WriteFileAsync(context, after, through, buffer, cancellationToken);
            if (count == 0)
            {
                break;
            }

            // Named from the watermark, not the first row, so the files' ranges touch end to end
            // (as the archive's do) even across an identity jump: a gap in them is a missing file
            var name = UsageLogFileName.Daily(day, after + 1, lastId);
            var content = new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
            if (!await store.CreateAsync(name, content, cancellationToken))
            {
                logger.LogWarning("[UsageExport] {Name} already exists (another instance?); stopping this run", name);
                break;
            }
            total += count;
            files++;
            after = lastId;
        }
        logger.LogInformation("[UsageExport] Exported {Rows} rows in {Files} file(s), through Id {Last}",
            total, files, after);
        return total;
    }

    /// <summary>
    /// The highest Id such that every Id from 1 to it is in a stored file: the files' ranges,
    /// archive and daily, taken in order until the first gap. Overlapping ranges (two instances'
    /// files) are fine.
    /// </summary>
    public static long ExportedThrough(IEnumerable<string> names)
    {
        var through = 0L;
        foreach (var file in names.Select(UsageLogFileName.Parse).Where(f => f != null).OrderBy(f => f.FirstId))
        {
            if (file.FirstId > through + 1)
            {
                break;
            }
            through = Math.Max(through, file.LastId);
        }
        return through;
    }

    /// <summary>
    /// Deletes the rows dated more than <see cref="RetentionMonths"/> ago whose Ids are in the
    /// stored files (<see cref="ExportedThrough"/>), oldest first, <see cref="DeleteRows"/> at a
    /// time, for up to <see cref="DeleteBudget"/>. Returns the number deleted. A batch that fails
    /// ends the trim with a warning, not an exception: the batches before it stay deleted.
    /// </summary>
    public async Task<long> TrimAsync(DanceMusicContext context, CancellationToken cancellationToken)
    {
        if (RetentionMonths <= 0)
        {
            return 0;
        }

        var names = await store.ListAsync(cancellationToken);
        var through = ExportedThrough(names);
        var watermark = names.Select(UsageLogFileName.Parse).Where(f => f != null)
            .Select(f => f.LastId).DefaultIfEmpty(0).Max();
        if (through < watermark)
        {
            logger.LogWarning(
                "[UsageExport] The files skip Id {Gap} (the highest is {Watermark}): rows past Id {Through} are kept until it's filled",
                through + 1, watermark, through);
        }

        var cutoff = timeProvider.GetUtcNow().AddMonths(-RetentionMonths);
        var started = timeProvider.GetTimestamp();
        long total = 0;
        var batches = 0;
        try
        {
            while (true)
            {
                var batchStarted = timeProvider.GetTimestamp();
                var deleted = await DeleteOldestAsync(context, through, cutoff, cancellationToken);
                total += deleted;
                batches++;
                if (deleted < DeleteRows)
                {
                    break;
                }
                if (timeProvider.GetElapsedTime(started) >= DeleteBudget)
                {
                    logger.LogInformation("[UsageExport] Trim stopped after {Budget}; the next run carries on", DeleteBudget);
                    break;
                }
                var took = timeProvider.GetElapsedTime(batchStarted);
                await Task.Delay(took > DeletePause ? took : DeletePause, timeProvider, cancellationToken);
            }
            logger.LogInformation(
                "[UsageExport] Trimmed {Rows} rows dated before {Cutoff:yyyy-MM-dd} in {Batches} batch(es), in {Elapsed}",
                total, cutoff, batches, timeProvider.GetElapsedTime(started));
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Logged here, not left to TryExportAsync, so the warning says how far the night got:
            // the batches before the failed one are committed, and only it rolls back.
            logger.LogWarning(e,
                "[UsageExport] Trim batch {Batch} failed after {Rows} rows dated before {Cutoff:yyyy-MM-dd} in {Batches} batch(es), in {Elapsed}; the next run carries on",
                batches + 1, total, cutoff, batches, timeProvider.GetElapsedTime(started));
        }
        finally
        {
            // Also after a batch that failed, and on a night with nothing to delete, which retries
            // an update that failed or that a shutdown skipped.
            if (!cancellationToken.IsCancellationRequested)
            {
                await UpdateStatisticsAsync(context, cancellationToken);
            }
        }
        return total;
    }

    /// <summary>
    /// Refreshes the table's statistics after a trim. A failure is only a warning, so it doesn't
    /// hide the trim's own exception. Bulk deletes leave them stale, and SQL Server
    /// then rebuilds them inside the next query that needs them. On the S0 that took longer than
    /// the admin pages' command timeout, which cancelled the rebuild, so the next try started over.
    /// </summary>
    private async Task UpdateStatisticsAsync(DanceMusicContext context, CancellationToken cancellationToken)
    {
        // Other providers (the tests' in-memory database) keep no statistics.
        if (!context.Database.IsSqlServer())
        {
            return;
        }

        var started = timeProvider.GetTimestamp();
        try
        {
            context.Database.SetCommandTimeout(StatisticsTimeout);
            _ = await context.Database.ExecuteSqlRawAsync("UPDATE STATISTICS dbo.UsageLog", cancellationToken);
            logger.LogInformation("[UsageExport] Updated statistics in {Elapsed}", timeProvider.GetElapsedTime(started));
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "[UsageExport] Updating statistics failed; retrying after the next trim");
        }
    }

    private const string DeleteOldestSql =
        "DELETE u FROM dbo.UsageLog AS u " +
        "JOIN (SELECT TOP (@rows) [Id] FROM dbo.UsageLog WITH (INDEX(" + UsageLogWindow.DateIndex + ")) " +
        "WHERE [Date] < @cutoff AND [Id] <= @through ORDER BY [Date]) AS old ON old.[Id] = u.[Id]";

    /// <summary>
    /// Deletes up to <see cref="DeleteRows"/> of the oldest rows dated before
    /// <paramref name="cutoff"/> with Ids at most <paramref name="through"/>, and returns how many.
    /// </summary>
    private async Task<int> DeleteOldestAsync(DanceMusicContext context, long through, DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        if (context.Database.IsSqlServer())
        {
            // The rows are picked from the Date index, oldest first, so a client that sent a
            // long-held queue late doesn't send the search through the rest of the table. The
            // hint keeps it there: SQL Server may otherwise scan the clustered index for the first
            // matches, assuming they're spread evenly (see UsageLogWindow.IdRange).
            return await context.Database.ExecuteSqlRawAsync(DeleteOldestSql,
                [new SqlParameter("@rows", DeleteRows), new SqlParameter("@cutoff", cutoff),
                    new SqlParameter("@through", through)],
                cancellationToken);
        }

        // Other providers (the tests' in-memory database) have no raw SQL.
        var old = await context.UsageLog
            .Where(u => u.Date < cutoff && u.Id <= through)
            .OrderBy(u => u.Date)
            .Take(DeleteRows)
            .ToListAsync(cancellationToken);
        context.UsageLog.RemoveRange(old);
        _ = await context.SaveChangesAsync(cancellationToken);
        return old.Count;
    }

    /// <summary>
    /// Writes up to <see cref="FileRows"/> rows after <paramref name="after"/> into
    /// <paramref name="destination"/>, gzip-compressed, reading and writing <see cref="ChunkRows"/>
    /// at a time so that only one chunk's rows and the compressed file are held in memory (the
    /// production plan is short of it). Returns the rows written and the last one's Id.
    /// </summary>
    private async Task<(int count, long lastId)> WriteFileAsync(DanceMusicContext context, long after, long through,
        Stream destination, CancellationToken cancellationToken)
    {
        var count = 0;
        await using var gzip = new GZipStream(destination, CompressionLevel.Optimal, leaveOpen: true);
        await using var writer = new StreamWriter(gzip, UsageLogTsv.FileEncoding);
        UsageLogTsv.WriteHeader(writer);
        while (count < FileRows)
        {
            var take = Math.Min(ChunkRows, FileRows - count);
            var chunk = await context.UsageLog.AsNoTracking()
                .Where(u => u.Id > after && u.Id <= through)
                .OrderBy(u => u.Id)
                .Take(take)
                .ToListAsync(cancellationToken);
            if (chunk.Count == 0)
            {
                break;
            }
            count += UsageLogTsv.WriteRows(writer, chunk);
            after = chunk[^1].Id;
            if (chunk.Count < take)
            {
                break;
            }
        }
        return (count, after);
    }
}
