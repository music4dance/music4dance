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
