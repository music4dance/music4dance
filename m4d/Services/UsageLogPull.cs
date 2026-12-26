using System.Data;
using System.IO.Compression;

using m4d.Utilities;

using m4dModels;

using Microsoft.Data.SqlClient;

namespace m4d.Services;

/// <summary>Where <see cref="UsageLogLoader"/> puts the rows it reads.</summary>
public interface IUsageLogSink
{
    Task AddAsync(IReadOnlyList<UsageLog> rows, CancellationToken cancellationToken);
}

/// <summary>
/// Inserts rows into dbo.UsageLog with SqlBulkCopy, keeping their Ids (KeepIdentity), so a local
/// copy has production's Ids. The export writes a null as an empty field, so an empty field
/// goes in as null (UsageId, which can't be null, excepted).
/// </summary>
public sealed class SqlUsageLogSink(SqlConnection connection) : IUsageLogSink
{
    public async Task AddAsync(IReadOnlyList<UsageLog> rows, CancellationToken cancellationToken)
    {
        using var table = new DataTable();
        table.Columns.Add(nameof(UsageLog.Id), typeof(long));
        table.Columns.Add(nameof(UsageLog.UsageId), typeof(string));
        table.Columns.Add(nameof(UsageLog.UserName), typeof(string));
        table.Columns.Add(nameof(UsageLog.Date), typeof(DateTimeOffset));
        table.Columns.Add(nameof(UsageLog.Page), typeof(string));
        table.Columns.Add(nameof(UsageLog.Query), typeof(string));
        table.Columns.Add(nameof(UsageLog.Filter), typeof(string));
        table.Columns.Add(nameof(UsageLog.Referrer), typeof(string));
        table.Columns.Add(nameof(UsageLog.UserAgent), typeof(string));
        foreach (var r in rows)
        {
            _ = table.Rows.Add(r.Id, r.UsageId ?? "", Null(r.UserName), r.Date, Null(r.Page), Null(r.Query),
                Null(r.Filter), Null(r.Referrer), Null(r.UserAgent));
        }

        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.KeepIdentity, null)
        {
            DestinationTableName = "dbo.UsageLog",
            BulkCopyTimeout = 0,
        };
        foreach (DataColumn column in table.Columns)
        {
            _ = bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }
        await bulk.WriteToServerAsync(table, cancellationToken);
    }

    private static object Null(string value) => string.IsNullOrEmpty(value) ? DBNull.Value : value;

    /// <summary>
    /// The first Id of the rows a local site writes itself (with UsageLogging on), above any Id
    /// production will reach (it was at 5.4 million in December 2026). Keeping them apart means a
    /// local row never takes an Id a later pull needs, and never counts as a pulled row.
    /// </summary>
    public const long LocalIdBase = 1_000_000_000_000;

    /// <summary>
    /// Gets the table ready for a load that keeps production's Ids: empties it when
    /// <paramref name="truncate"/> is set, and moves its identity up to <see cref="LocalIdBase"/>
    /// (or past the local rows already above it), so that rows the local site writes from now on
    /// land there. Loading lower Ids doesn't move it back down. Returns the highest production
    /// Id in the table (below <see cref="LocalIdBase"/>), or 0, the Id to load after.
    /// </summary>
    public static async Task<long> StartLoadAsync(SqlConnection connection, bool truncate,
        CancellationToken cancellationToken)
    {
        if (truncate)
        {
            await ExecuteAsync(connection, "TRUNCATE TABLE dbo.UsageLog", cancellationToken);
        }
        var local = await ScalarAsync(connection, $"SELECT MAX(Id) FROM dbo.UsageLog WHERE Id >= {LocalIdBase}",
            cancellationToken);
        // DBCC CHECKIDENT takes a constant; the value is a number this method computed
        await ExecuteAsync(connection, $"DBCC CHECKIDENT ('dbo.UsageLog', RESEED, {Math.Max(local, LocalIdBase)})",
            cancellationToken);
        return await ScalarAsync(connection, $"SELECT MAX(Id) FROM dbo.UsageLog WHERE Id < {LocalIdBase}",
            cancellationToken);
    }

    private static async Task<long> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken) is long id ? id : 0;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Loads usage rows that keep their Ids: only rows above the Ids already loaded.</summary>
public static class UsageLogLoader
{
    /// <summary>
    /// Adds the rows of <paramref name="records"/> whose Id is above <paramref name="afterId"/>
    /// and above every row already added, in batches of <paramref name="batchSize"/>. A row at
    /// or below them is skipped, so a rerun, or a file that overlaps another, adds nothing twice.
    /// Returns the rows added and the highest Id loaded so far.
    /// </summary>
    public static async Task<(long added, long lastId)> LoadAsync(IEnumerable<UsageLog> records, long afterId,
        IUsageLogSink sink, int batchSize, Action<long> progress, CancellationToken cancellationToken)
    {
        long added = 0;
        var batch = new List<UsageLog>(batchSize);
        foreach (var record in records)
        {
            if (record.Id <= afterId)
            {
                continue;
            }
            afterId = record.Id;
            batch.Add(record);
            if (batch.Count >= batchSize)
            {
                await sink.AddAsync(batch, cancellationToken);
                added += batch.Count;
                progress?.Invoke(added);
                batch.Clear();
            }
        }
        if (batch.Count > 0)
        {
            await sink.AddAsync(batch, cancellationToken);
            added += batch.Count;
            progress?.Invoke(added);
        }
        return (added, afterId);
    }
}

/// <summary>
/// Pull usage from production (the local Backup &amp; Restore page): loads the export files whose
/// rows are newer than the local table's. A file is read from <paramref name="localFolder"/>
/// (<c>local/logs/usage</c>, where <c>fetch_logs.py usage</c> puts them, under the same
/// <c>archive/</c> and <c>daily/</c> names) when it's there, and otherwise downloaded from
/// <paramref name="store"/> into that folder first. If the store can't be listed (signed out, no
/// network), the files on disk are loaded and the result says why the rest weren't.
/// </summary>
public sealed class UsageLogPull(string localFolder, IUsageLogFileStore store)
{
    /// <summary>
    /// What a pull loaded. <see cref="StoreError"/> says why the store couldn't be listed, and
    /// <see cref="Gap"/> which Ids no file had, where the pull stopped; each is null when it didn't happen.
    /// </summary>
    public sealed record Result(int Files, int Downloaded, long Rows, long LastId, string StoreError, string Gap);

    /// <summary>The files with rows above <paramref name="afterId"/>, in Id order, and why the store couldn't be listed.</summary>
    public async Task<(IReadOnlyList<UsageLogFileName> files, string storeError)> FilesAfterAsync(long afterId,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(LocalNames());
        string storeError = null;
        try
        {
            names.UnionWith(await store.ListAsync(cancellationToken));
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            storeError = e.Message;
        }
        var files = names.Select(UsageLogFileName.Parse)
            .Where(f => f != null && f.LastId > afterId)
            .OrderBy(f => f.FirstId).ThenBy(f => f.LastId)
            .ToList();
        return (files, storeError);
    }

    public async Task<Result> PullAsync(long afterId, IUsageLogSink sink, int batchSize,
        Action<string, long> progress, CancellationToken cancellationToken)
    {
        var (files, storeError) = await FilesAfterAsync(afterId, cancellationToken);
        long rows = 0;
        var downloaded = 0;
        var loaded = 0;
        string gap = null;
        foreach (var file in files)
        {
            if (file.LastId <= afterId)
            {
                continue; // covered by a file that overlapped it
            }
            if (file.FirstId > afterId + 1)
            {
                // The files' ranges touch end to end, so no file has these Ids. Loading past them
                // would leave them out for good: the next pull starts after the highest Id loaded.
                gap = $"no file has Ids {afterId + 1:N0} to {file.FirstId - 1:N0}, so nothing from "
                    + $"{file.Name} on was loaded";
                break;
            }
            var path = LocalPath(file.Name);
            if (!File.Exists(path))
            {
                progress?.Invoke($"Downloading {file.Name}", rows);
                await DownloadAsync(file.Name, path, cancellationToken);
                downloaded++;
            }

            progress?.Invoke($"Loading {file.Name}", rows);
            await using var stream = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var reader = new StreamReader(stream, UsageLogTsv.FileEncoding);
            var before = rows;
            (var added, afterId) = await UsageLogLoader.LoadAsync(UsageLogTsv.Read(reader), afterId, sink, batchSize,
                n => progress?.Invoke($"Loading {file.Name}", before + n), cancellationToken);
            afterId = Math.Max(afterId, file.LastId);
            rows += added;
            loaded++;
        }
        return new Result(loaded, downloaded, rows, afterId, storeError, gap);
    }

    private IEnumerable<string> LocalNames() =>
        Directory.Exists(localFolder)
            ? Directory.EnumerateFiles(localFolder, "usage-*.tsv.gz", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(localFolder, p).Replace('\\', '/'))
            : [];

    private string LocalPath(string name) => Path.Combine(localFolder, name.Replace('/', Path.DirectorySeparatorChar));

    private async Task DownloadAsync(string name, string path, CancellationToken cancellationToken)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        await using (var file = File.Create(part))
        {
            await store.DownloadAsync(name, file, cancellationToken);
        }
        File.Move(part, path, overwrite: true);
    }
}
