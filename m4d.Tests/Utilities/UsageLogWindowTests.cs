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
    public async Task IdRange_EmptyTable_IsNull()
    {
        await using var context = CreateContext();
        Assert.IsNull(await UsageLogWindow.IdRange(context, Now.AddDays(-30)));
    }

    [TestMethod]
    public async Task IdRange_IsTheWindowsFirstAndLastIds()
    {
        await using var context = await Hourly(60);

        // Row i is dated i - 1440 hours from Now, so row 720 is the first within 30 days
        Assert.AreEqual((720L, 1440L), await UsageLogWindow.IdRange(context, Now.AddDays(-30)));
        Assert.AreEqual((720L, 743L), await UsageLogWindow.IdRange(context, Now.AddDays(-30), Now.AddDays(-29)));
    }

    [TestMethod]
    public async Task IdRange_NothingThatRecent_IsNull()
    {
        await using var context = await Hourly(10);
        Assert.IsNull(await UsageLogWindow.IdRange(context, Now.AddDays(5)));
    }

    [TestMethod]
    public async Task IdRange_LateSentRows_AreInside()
    {
        // A sixty-day table where every tenth row was sent late, carrying a Date 20 days old: a
        // window on one old day holds rows written long after it.
        await using var context = CreateContext();
        var hours = 60 * 24;
        context.UsageLog.AddRange(Enumerable.Range(1, hours).Select(i => new UsageLog
        {
            Id = i,
            UsageId = "u",
            Page = "/",
            UserAgent = "agent",
            Date = Now.AddHours(i - hours).AddDays(i % 10 == 0 ? -20 : 0),
        }));
        await context.SaveChangesAsync();

        var from = Now.AddDays(-50);
        var to = from.AddDays(1);
        var range = await UsageLogWindow.IdRange(context, from, to);
        Assert.IsNotNull(range);
        var (lo, hi) = range.Value;

        var inDay = context.UsageLog.Where(l => l.Date >= from && l.Date < to);
        Assert.AreEqual(0, await inDay.CountAsync(l => l.Id < lo || l.Id > hi));
        // The late rows dated that day were written 20 days on, so the range reaches them
        Assert.IsTrue(hi > 720, $"range ends at {hi}");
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
