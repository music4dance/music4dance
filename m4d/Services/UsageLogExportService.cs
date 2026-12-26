using System.IO.Compression;

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

using m4d.Utilities;

using m4dModels;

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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstDelay, timeProvider, stoppingToken);
            while (true)
            {
                await TryExportAsync(stoppingToken);
                await Task.Delay(UntilNextRun(timeProvider.GetUtcNow()), timeProvider, stoppingToken);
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

    /// <summary><see cref="ExportAsync"/> on a scope of its own, with any failure other than shutdown logged.</summary>
    public async Task TryExportAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            _ = await ExportAsync(scope.ServiceProvider.GetRequiredService<DanceMusicContext>(), stoppingToken);
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "[UsageExport] Export failed; retrying at the next run");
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
