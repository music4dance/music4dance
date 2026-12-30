using System.IO.Compression;

using m4d.Services;
using m4d.Utilities;

using m4dModels;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

namespace m4d.Tests.Services;

[TestClass]
public class UsageLogExportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeStore : IUsageLogFileStore
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public bool FailList { get; set; }
        public List<string> Downloads { get; } = [];

        /// <summary>Files another instance wrote after this one listed the store.</summary>
        public HashSet<string> Unlisted { get; } = [];

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken) =>
            FailList
                ? throw new InvalidOperationException("signed out")
                : Task.FromResult<IReadOnlyList<string>>([.. Files.Keys.Except(Unlisted)]);

        public async Task DownloadAsync(string name, Stream destination, CancellationToken cancellationToken)
        {
            Downloads.Add(name);
            await destination.WriteAsync(Files[name], cancellationToken);
        }

        public Task<bool> CreateAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            Task.FromResult(Files.TryAdd(name, content.ToArray()));
    }

    private sealed class ListSink : IUsageLogSink
    {
        public List<UsageLog> Rows { get; } = [];
        public List<int> Batches { get; } = [];

        public Task AddAsync(IReadOnlyList<UsageLog> rows, CancellationToken cancellationToken)
        {
            Rows.AddRange(rows);
            Batches.Add(rows.Count);
            return Task.CompletedTask;
        }
    }

    private static UsageLog Row(long id) => new()
    {
        Id = id,
        UsageId = $"u{id}",
        Date = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero).AddMinutes(id),
        Page = "/song",
        UserAgent = "Mozilla/5.0",
    };

    private static DanceMusicContext Context(params long[] ids)
    {
        var context = new DanceMusicContext(new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"usage-export-{Guid.NewGuid()}").Options);
        context.UsageLog.AddRange(ids.Select(Row));
        _ = context.SaveChanges();
        return context;
    }

    private static UsageLogExportService Service(FakeStore store, int chunkRows = 5000, int fileRows = 100_000) =>
        new(store, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<UsageLogExportService>.Instance, new FixedTime(Now))
        {
            SettleDelay = TimeSpan.Zero,
            ChunkRows = chunkRows,
            FileRows = fileRows,
        };

    private static byte[] Gzip(IEnumerable<UsageLog> rows)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
        using (var writer = new StreamWriter(gzip, UsageLogTsv.FileEncoding))
        {
            _ = UsageLogTsv.Write(writer, rows);
        }
        return buffer.ToArray();
    }

    private static List<UsageLog> Gunzip(byte[] content)
    {
        using var reader = new StreamReader(new GZipStream(new MemoryStream(content), CompressionMode.Decompress));
        return [.. UsageLogTsv.Read(reader)];
    }

    // ---- export ---------------------------------------------------------------------------

    [TestMethod]
    public async Task Export_StartsAfterTheArchivesHighestId()
    {
        var store = new FakeStore();
        store.Files["archive/usage-2026-11-1-3.tsv.gz"] = [];
        store.Files["archive/usage-2026-12-4-5.tsv.gz"] = [];
        // An identity jump: no rows 6 and 7
        using var context = Context(1, 2, 3, 4, 5, 8, 9, 11);

        var exported = await Service(store).ExportAsync(context, CancellationToken.None);

        Assert.AreEqual(3L, exported);
        // Named from the watermark, so it starts where the archive ended
        var name = "daily/usage-2026-12-27-6-11.tsv.gz";
        Assert.IsTrue(store.Files.ContainsKey(name), string.Join(", ", store.Files.Keys));
        var rows = Gunzip(store.Files[name]);
        CollectionAssert.AreEqual(new long[] { 8, 9, 11 }, rows.Select(r => r.Id).ToArray());
        Assert.AreEqual("u9", rows[1].UsageId);
        Assert.AreEqual(Row(9).Date, rows[1].Date);
    }

    [TestMethod]
    public async Task Export_WithNothingNew_WritesNothing()
    {
        var store = new FakeStore();
        store.Files["daily/usage-2026-12-26-1-3.tsv.gz"] = [];
        using var context = Context(1, 2, 3);

        Assert.AreEqual(0L, await Service(store).ExportAsync(context, CancellationToken.None));
        Assert.HasCount(1, store.Files);
    }

    [TestMethod]
    public async Task Export_SplitsALongCatchUpIntoFiles()
    {
        var store = new FakeStore();
        using var context = Context([.. Enumerable.Range(1, 7).Select(i => (long)i)]);

        var exported = await Service(store, chunkRows: 2, fileRows: 3).ExportAsync(context, CancellationToken.None);

        Assert.AreEqual(7L, exported);
        CollectionAssert.AreEquivalent(
            new[] { "daily/usage-2026-12-27-1-3.tsv.gz", "daily/usage-2026-12-27-4-6.tsv.gz", "daily/usage-2026-12-27-7-7.tsv.gz" },
            store.Files.Keys.ToArray());
        // Written a chunk at a time (2, then 1), with one header
        CollectionAssert.AreEqual(new long[] { 4, 5, 6 },
            Gunzip(store.Files["daily/usage-2026-12-27-4-6.tsv.gz"]).Select(r => r.Id).ToArray());
    }

    [TestMethod]
    public async Task Export_StopsWhenTheFileAlreadyExists()
    {
        var store = new FakeStore();
        using var context = Context(1, 2, 3, 4);
        store.Files["daily/usage-2026-12-27-1-2.tsv.gz"] = [];
        // Another instance wrote 3-4 after this one listed the store
        store.Files["daily/usage-2026-12-27-3-4.tsv.gz"] = [1];
        _ = store.Unlisted.Add("daily/usage-2026-12-27-3-4.tsv.gz");

        Assert.AreEqual(0L, await Service(store, fileRows: 2).ExportAsync(context, CancellationToken.None));
        CollectionAssert.AreEqual(new byte[] { 1 }, store.Files["daily/usage-2026-12-27-3-4.tsv.gz"]);
    }

    [TestMethod]
    public void UntilNextRun_IsTheNextTenOClockUtc()
    {
        Assert.AreEqual(TimeSpan.FromHours(1),
            UsageLogExportService.UntilNextRun(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero)));
        Assert.AreEqual(TimeSpan.FromHours(23),
            UsageLogExportService.UntilNextRun(new DateTimeOffset(2026, 12, 27, 11, 0, 0, TimeSpan.Zero)));
        Assert.AreEqual(TimeSpan.FromDays(1),
            UsageLogExportService.UntilNextRun(new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero)));
    }

    // ---- trim -----------------------------------------------------------------------------

    /// <summary>A row written <paramref name="monthsAgo"/> months before Now.</summary>
    private static UsageLog Aged(long id, int monthsAgo, int minutes = 0) => new()
    {
        Id = id,
        UsageId = $"u{id}",
        Date = Now.AddMonths(-monthsAgo).AddMinutes(minutes),
        Page = "/song",
        UserAgent = "Mozilla/5.0",
    };

    private static DanceMusicContext Context(IEnumerable<UsageLog> rows)
    {
        var context = new DanceMusicContext(new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"usage-trim-{Guid.NewGuid()}").Options);
        context.UsageLog.AddRange(rows);
        _ = context.SaveChanges();
        return context;
    }

    private static UsageLogExportService Trimmer(FakeStore store, int retentionMonths = 13, int deleteRows = 500) =>
        new(store, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<UsageLogExportService>.Instance, new FixedTime(Now))
        {
            RetentionMonths = retentionMonths,
            DeleteRows = deleteRows,
            DeletePause = TimeSpan.Zero,
        };

    private static long[] Ids(DanceMusicContext context) =>
        [.. context.UsageLog.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id)];

    [TestMethod]
    [DataRow(new[] { "archive/usage-2026-11-1-3.tsv.gz", "daily/usage-2026-12-26-4-9.tsv.gz" }, 9L)]
    [DataRow(new[] { "daily/usage-2026-12-26-4-9.tsv.gz", "archive/usage-2026-11-1-3.tsv.gz" }, 9L)]
    [DataRow(new[] { "archive/usage-2026-11-1-3.tsv.gz", "daily/usage-2026-12-26-5-9.tsv.gz" }, 3L)]
    [DataRow(new[] { "archive/usage-2026-11-2-3.tsv.gz" }, 0L)]
    [DataRow(new[] { "daily/usage-2026-12-26-1-6.tsv.gz", "daily/usage-2026-12-26-4-8.tsv.gz", "x.txt" }, 8L)]
    public void ExportedThrough_StopsAtTheFirstGap(string[] names, long expected)
    {
        Assert.AreEqual(expected, UsageLogExportService.ExportedThrough(names));
    }

    [TestMethod]
    public async Task Trim_DeletesExportedRowsPastTheRetention_InBatches()
    {
        var store = new FakeStore();
        store.Files["archive/usage-2025-10-1-5.tsv.gz"] = [];
        store.Files["daily/usage-2026-12-26-6-8.tsv.gz"] = [];
        using var context = Context([
            Aged(1, 15), Aged(2, 14), Aged(3, 14, 1), Aged(4, 13, 1), Aged(5, 12), Aged(6, 1),
            // Sent late: an old Date on a new row
            Aged(7, 14), Aged(8, 0),
        ]);

        var deleted = await Trimmer(store, deleteRows: 2).TrimAsync(context, CancellationToken.None);

        Assert.AreEqual(4L, deleted);
        // Row 4 is 13 months less a minute old: still kept
        CollectionAssert.AreEqual(new long[] { 4, 5, 6, 8 }, Ids(context));
    }

    /// <summary>Fails every async save after the first <paramref name="succeed"/>.</summary>
    private sealed class FailingSaves(int succeed) : SaveChangesInterceptor
    {
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ++_saves > succeed
                ? throw new TimeoutException("Execution Timeout Expired")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>The log entries written to a mock logger (as in TimedTokenCredentialTests).</summary>
    private static List<(LogLevel Level, string Message, Exception Exception)> Entries(
        Mock<ILogger<UsageLogExportService>> logger) =>
    [
        .. logger.Invocations
            .Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => (i.Arguments[0] is LogLevel level ? level : LogLevel.None,
                $"{i.Arguments[2]}", (i.Arguments[3] as Exception)!)),
    ];

    [TestMethod]
    public async Task Trim_AFailedBatch_KeepsTheEarlierBatches_AndSaysHowFarItGot()
    {
        var store = new FakeStore();
        store.Files["archive/usage-2025-10-1-3.tsv.gz"] = [];
        var name = $"usage-trim-{Guid.NewGuid()}";
        using (var seed = Context(name))
        {
            seed.UsageLog.AddRange(Aged(1, 15), Aged(2, 15, 1), Aged(3, 15, 2));
            _ = await seed.SaveChangesAsync();
        }
        var logger = new Mock<ILogger<UsageLogExportService>>();
        var trimmer = new UsageLogExportService(store,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            logger.Object, new FixedTime(Now))
        {
            RetentionMonths = 13,
            DeleteRows = 1,
            DeletePause = TimeSpan.Zero,
        };

        using var context = Context(name, new FailingSaves(succeed: 1));
        var deleted = await trimmer.TrimAsync(context, CancellationToken.None);

        Assert.AreEqual(1L, deleted);
        using (var check = Context(name))
        {
            CollectionAssert.AreEqual(new long[] { 2, 3 }, Ids(check));
        }
        var warning = Entries(logger).Single(e => e.Level == LogLevel.Warning);
        Assert.IsInstanceOfType<TimeoutException>(warning.Exception);
        Assert.Contains("Trim batch 2 failed after 1 rows", warning.Message);
    }

    private static DanceMusicContext Context(string name, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<DanceMusicContext>().UseInMemoryDatabase(name)
            .AddInterceptors(interceptors).Options);

    [TestMethod]
    public async Task Trim_KeepsRowsNoFileHas()
    {
        var store = new FakeStore();
        // Ids 4 and 5 are in no file
        store.Files["archive/usage-2025-10-1-3.tsv.gz"] = [];
        store.Files["daily/usage-2026-12-26-6-8.tsv.gz"] = [];
        using var context = Context([Aged(1, 15), Aged(4, 15), Aged(6, 15), Aged(9, 15)]);

        Assert.AreEqual(1L, await Trimmer(store).TrimAsync(context, CancellationToken.None));
        CollectionAssert.AreEqual(new long[] { 4, 6, 9 }, Ids(context));
    }

    [TestMethod]
    public async Task Trim_WithNoRetention_DeletesNothing()
    {
        var store = new FakeStore();
        store.Files["archive/usage-2025-10-1-3.tsv.gz"] = [];
        using var context = Context([Aged(1, 40), Aged(2, 30)]);

        Assert.AreEqual(0L, await Trimmer(store, retentionMonths: 0).TrimAsync(context, CancellationToken.None));
        Assert.HasCount(2, Ids(context));
    }

    [TestMethod]
    public async Task TryExport_TrimsOnlyWhenAsked()
    {
        var store = new FakeStore();
        store.Files["archive/usage-2025-10-1-2.tsv.gz"] = [];
        var name = $"trim-scope-{Guid.NewGuid()}";
        var services = new ServiceCollection()
            .AddDbContext<DanceMusicContext>(o => o.UseInMemoryDatabase(name))
            .BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DanceMusicContext>();
            context.UsageLog.AddRange(Aged(1, 20), Aged(2, 20), Aged(3, 1));
            _ = await context.SaveChangesAsync();
        }
        var service = new UsageLogExportService(store, services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<UsageLogExportService>.Instance, new FixedTime(Now))
        {
            SettleDelay = TimeSpan.Zero,
            RetentionMonths = 13,
            DeletePause = TimeSpan.Zero,
        };

        await service.TryExportAsync(trim: false, CancellationToken.None);
        using (var scope = services.CreateScope())
        {
            Assert.HasCount(3, Ids(scope.ServiceProvider.GetRequiredService<DanceMusicContext>()));
        }
        // Row 3 went into a daily file, so the next export finds nothing new
        Assert.HasCount(2, store.Files);

        await service.TryExportAsync(trim: true, CancellationToken.None);
        using (var scope = services.CreateScope())
        {
            CollectionAssert.AreEqual(new long[] { 3 },
                Ids(scope.ServiceProvider.GetRequiredService<DanceMusicContext>()));
        }
    }

    // ---- loader ---------------------------------------------------------------------------

    [TestMethod]
    public async Task Loader_SkipsIdsAlreadyLoadedAndBatches()
    {
        var sink = new ListSink();
        var (added, lastId) = await UsageLogLoader.LoadAsync(
            [Row(2), Row(3), Row(4), Row(4), Row(1), Row(5), Row(6)], afterId: 2, sink, batchSize: 2, null,
            CancellationToken.None);

        Assert.AreEqual(4L, added);
        Assert.AreEqual(6L, lastId);
        CollectionAssert.AreEqual(new long[] { 3, 4, 5, 6 }, sink.Rows.Select(r => r.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 2, 2 }, sink.Batches);
    }

    // ---- pull -----------------------------------------------------------------------------

    private string _folder = "";

    [TestInitialize]
    public void CreateFolder()
    {
        _folder = Path.Combine(Path.GetTempPath(), "m4d-usage-pull-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private void WriteLocal(string name, params long[] ids)
    {
        var path = Path.Combine(_folder, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Gzip(ids.Select(Row)));
    }

    [TestMethod]
    public async Task Pull_ReadsLocalFilesAndDownloadsTheRest()
    {
        var store = new FakeStore();
        store.Files["archive/usage-2026-11-1-3.tsv.gz"] = Gzip([Row(1), Row(2), Row(3)]);
        store.Files["archive/usage-2026-12-4-5.tsv.gz"] = Gzip([Row(4), Row(5)]);
        store.Files["daily/usage-2026-12-27-6-8.tsv.gz"] = Gzip([Row(6), Row(8)]);
        WriteLocal("archive/usage-2026-12-4-5.tsv.gz", 4, 5);
        var sink = new ListSink();

        var result = await new UsageLogPull(_folder, store).PullAsync(afterId: 2, sink, 1000, null, CancellationToken.None);

        CollectionAssert.AreEqual(new long[] { 3, 4, 5, 6, 8 }, sink.Rows.Select(r => r.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "archive/usage-2026-11-1-3.tsv.gz", "daily/usage-2026-12-27-6-8.tsv.gz" },
            store.Downloads);
        Assert.AreEqual(new UsageLogPull.Result(3, 2, 5, 8, null, null), result);
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "daily", "usage-2026-12-27-6-8.tsv.gz")));
    }

    [TestMethod]
    public async Task Pull_SkipsWhatOverlappingFilesRepeat()
    {
        var store = new FakeStore();
        store.Files["daily/usage-2026-12-27-1-4.tsv.gz"] = Gzip([Row(1), Row(2), Row(4)]);
        store.Files["daily/usage-2026-12-27-3-6.tsv.gz"] = Gzip([Row(3), Row(4), Row(6)]);
        var sink = new ListSink();

        var result = await new UsageLogPull(_folder, store).PullAsync(0, sink, 1000, null, CancellationToken.None);

        CollectionAssert.AreEqual(new long[] { 1, 2, 4, 6 }, sink.Rows.Select(r => r.Id).ToArray());
        Assert.AreEqual(6L, result.LastId);
    }

    [TestMethod]
    public async Task Pull_WhenTheStoreFails_LoadsTheLocalFiles()
    {
        var store = new FakeStore { FailList = true };
        WriteLocal("daily/usage-2026-12-27-1-2.tsv.gz", 1, 2);
        var sink = new ListSink();

        var result = await new UsageLogPull(_folder, store).PullAsync(0, sink, 1000, null, CancellationToken.None);

        Assert.AreEqual(2L, result.Rows);
        Assert.AreEqual("signed out", result.StoreError);
    }

    [TestMethod]
    public async Task Pull_StopsBeforeIdsNoFileHas()
    {
        // Signed out, with the first archive file and a daily file on disk, but not the file between
        var store = new FakeStore { FailList = true };
        WriteLocal("archive/usage-2026-11-1-3.tsv.gz", 1, 2, 3);
        WriteLocal("daily/usage-2026-12-27-6-8.tsv.gz", 6, 8);
        var sink = new ListSink();

        var result = await new UsageLogPull(_folder, store).PullAsync(0, sink, 1000, null, CancellationToken.None);

        CollectionAssert.AreEqual(new long[] { 1, 2, 3 }, sink.Rows.Select(r => r.Id).ToArray());
        Assert.AreEqual(3L, result.LastId);
        Assert.IsNotNull(result.Gap);
        StringAssert.Contains(result.Gap, "4 to 5");
    }

    [TestMethod]
    public async Task Pull_ContinuesPastTheIdsAFileCoversWithoutRows()
    {
        // The first file's range ends at 4, but its last row is 3 (Id 4 was never used)
        var store = new FakeStore();
        store.Files["daily/usage-2026-12-26-1-4.tsv.gz"] = Gzip([Row(1), Row(3)]);
        store.Files["daily/usage-2026-12-27-5-6.tsv.gz"] = Gzip([Row(5), Row(6)]);
        var sink = new ListSink();

        var result = await new UsageLogPull(_folder, store).PullAsync(0, sink, 1000, null, CancellationToken.None);

        CollectionAssert.AreEqual(new long[] { 1, 3, 5, 6 }, sink.Rows.Select(r => r.Id).ToArray());
        Assert.IsNull(result.Gap);
    }

    [TestMethod]
    public async Task Pull_WithNothingNewer_LoadsNothing()
    {
        var store = new FakeStore();
        store.Files["daily/usage-2026-12-27-1-2.tsv.gz"] = Gzip([Row(1), Row(2)]);
        var sink = new ListSink();

        var result = await new UsageLogPull(_folder, store).PullAsync(2, sink, 1000, null, CancellationToken.None);

        Assert.AreEqual(0, result.Files);
        Assert.IsEmpty(store.Downloads);
    }
}
