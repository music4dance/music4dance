using m4d.Utilities;

using m4dModels;

using Microsoft.EntityFrameworkCore;

namespace m4d.Tests.Utilities;

[TestClass]
public class UsageLogWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static DanceMusicContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"usage-log-window-{Guid.NewGuid()}")
            .Options;
        return new DanceMusicContext(options);
    }

    /// <summary>One row an hour for <paramref name="days"/> days ending at Now, Id 1 the oldest.</summary>
    private static async Task<DanceMusicContext> Hourly(int days)
    {
        var context = CreateContext();
        var hours = days * 24;
        context.UsageLog.AddRange(Enumerable.Range(1, hours).Select(i => new UsageLog
        {
            Id = i,
            UsageId = "u",
            Page = "/",
            UserAgent = "agent",
            Date = Now.AddHours(i - hours),
        }));
        await context.SaveChangesAsync();
        return context;
    }

    [TestMethod]
    public async Task LowerIdBound_EmptyTable_IsZero()
    {
        await using var context = CreateContext();
        Assert.AreEqual(0, await UsageLogWindow.LowerIdBound(context.UsageLog, Now));
    }

    [TestMethod]
    public async Task LowerIdBound_StartsTheSlackBeforeTheWindow()
    {
        await using var context = await Hourly(60);

        var from = Now.AddDays(-30);
        var lo = await UsageLogWindow.LowerIdBound(context.UsageLog, from);

        // Each probe reads ProbeRows rows, so the bound can be up to that many rows early, never
        // late.
        var exact = await context.UsageLog
            .Where(l => l.Date >= from - UsageLogWindow.Slack)
            .MinAsync(l => l.Id);
        Assert.IsTrue(lo <= exact, $"bound {lo} is after the first row in the window, {exact}");
        Assert.IsTrue(lo > exact - UsageLogWindow.ProbeRows, $"bound {lo} is far before {exact}");
    }

    [TestMethod]
    public async Task LowerIdBound_NothingThatRecent_IsPastTheLastId()
    {
        await using var context = await Hourly(10);
        Assert.AreEqual(241, await UsageLogWindow.LowerIdBound(context.UsageLog, Now.AddDays(5)));
    }

    [TestMethod]
    public async Task LowerIdBound_WholeTableInWindow_IsTheFirstId()
    {
        await using var context = await Hourly(10);
        Assert.AreEqual(1, await UsageLogWindow.LowerIdBound(context.UsageLog, Now.AddDays(-30)));
    }

    [TestMethod]
    public async Task LowerIdBound_LateSentRowsWithOldDates_DoNotPushTheBoundPastTheWindow()
    {
        // A sixty-day table where every other row was sent late, carrying a Date 20 days old:
        // a probe that landed only on such a row would put the window's start too late.
        await using var context = CreateContext();
        var hours = 60 * 24;
        context.UsageLog.AddRange(Enumerable.Range(1, hours).Select(i => new UsageLog
        {
            Id = i,
            UsageId = "u",
            Page = "/",
            UserAgent = "agent",
            Date = Now.AddHours(i - hours).AddDays(i % 2 == 0 ? -20 : 0),
        }));
        await context.SaveChangesAsync();

        var from = Now.AddDays(-30);
        var lo = await UsageLogWindow.LowerIdBound(context.UsageLog, from);

        var missed = await context.UsageLog.CountAsync(l => l.Id < lo && l.Date >= from);
        Assert.AreEqual(0, missed);
    }

    [TestMethod]
    [DataRow(60)]
    [DataRow(100)]
    [DataRow(400)]
    public async Task LowerIdBound_LateSentBlocks_DoNotPushTheBoundPastTheWindow(int blockSize)
    {
        // Sixty days of rows, with a block of late-sent rows after every 1000: one client's queue
        // flushed at once, all dated 40 days before they were written. A probe that saw only such
        // a block would take it for old rows and skip everything in the window before it. The
        // search's first probe is at the middle of the table, Id 15001, the start of a block: in
        // a 50-day window that's well inside, with 10,000 in-window rows before it.
        await using var context = CreateContext();
        const int rows = 30_000;
        var step = TimeSpan.FromDays(60) / rows;
        context.UsageLog.AddRange(Enumerable.Range(1, rows).Select(i => new UsageLog
        {
            Id = i,
            UsageId = "u",
            Page = "/",
            UserAgent = "agent",
            Date = Now - step * (rows - i) - (i % 1000 < blockSize ? TimeSpan.FromDays(40) : TimeSpan.Zero),
        }));
        await context.SaveChangesAsync();

        foreach (var days in new[] { 7, 30, 50 })
        {
            var from = Now.AddDays(-days);
            var lo = await UsageLogWindow.LowerIdBound(context.UsageLog, from);

            var missed = await context.UsageLog.CountAsync(l => l.Id < lo && l.Date >= from);
            Assert.AreEqual(0, missed, $"{days} days");
        }
    }

    [TestMethod]
    public async Task UpperIdBound_CoversTheDay_AndStopsSoonAfter()
    {
        await using var context = await Hourly(60);

        var to = Now.AddDays(-30);
        var hi = await UsageLogWindow.UpperIdBound(context.UsageLog, to);

        var lastBefore = await context.UsageLog.Where(l => l.Date < to).MaxAsync(l => l.Id);
        var firstPastSlack = await context.UsageLog
            .Where(l => l.Date >= to + UsageLogWindow.Slack)
            .MinAsync(l => l.Id);
        Assert.IsTrue(hi > lastBefore, $"bound {hi} is at or before the last row before {to}, {lastBefore}");
        Assert.IsTrue(hi <= firstPastSlack + UsageLogWindow.ProbeRows, $"bound {hi} is far past {firstPastSlack}");
    }

    [TestMethod]
    public async Task UpperIdBound_LateSentRowsWithinTheSlack_AreBelowTheBound()
    {
        // Every other row was sent two days late, so rows dated before the end of the day were
        // written after it.
        await using var context = CreateContext();
        var hours = 60 * 24;
        context.UsageLog.AddRange(Enumerable.Range(1, hours).Select(i => new UsageLog
        {
            Id = i,
            UsageId = "u",
            Page = "/",
            UserAgent = "agent",
            Date = Now.AddHours(i - hours).AddDays(i % 2 == 0 ? -2 : 0),
        }));
        await context.SaveChangesAsync();

        var to = Now.AddDays(-30);
        var hi = await UsageLogWindow.UpperIdBound(context.UsageLog, to);

        var missed = await context.UsageLog.CountAsync(l => l.Id >= hi && l.Date < to);
        Assert.AreEqual(0, missed);
    }

    [TestMethod]
    public async Task UpperIdBound_IdGaps_StillCoverTheDay()
    {
        // SQL Server's identity skips ahead (by 1000) after a restart: a probe's rows then span
        // more Ids than it has rows.
        await using var context = CreateContext();
        var hours = 60 * 24;
        context.UsageLog.AddRange(Enumerable.Range(1, hours).Select(i => new UsageLog
        {
            Id = i + i / 10 * 1000,
            UsageId = "u",
            Page = "/",
            UserAgent = "agent",
            Date = Now.AddHours(i - hours),
        }));
        await context.SaveChangesAsync();

        var to = Now.AddDays(-30);
        var hi = await UsageLogWindow.UpperIdBound(context.UsageLog, to);

        var missed = await context.UsageLog.CountAsync(l => l.Id >= hi && l.Date < to + UsageLogWindow.Slack);
        Assert.AreEqual(0, missed);
    }

    [TestMethod]
    public async Task UpperIdBound_NothingThatRecent_IsPastTheLastId()
    {
        await using var context = await Hourly(10);
        Assert.IsTrue(await UsageLogWindow.UpperIdBound(context.UsageLog, Now) > 240);
    }

    [TestMethod]
    [DataRow(7, false, 7)]
    [DataRow(365, false, 365)]
    [DataRow(12, false, UsageLogWindow.DefaultDays)]
    [DataRow(0, true, 0)]
    [DataRow(0, false, 365)]
    [DataRow(-5, false, 365)]
    public void Normalize_KeepsTheChoicesOnly(int days, bool allowAll, int expected)
    {
        Assert.AreEqual(expected, UsageLogWindow.Normalize(days, allowAll));
    }
}
