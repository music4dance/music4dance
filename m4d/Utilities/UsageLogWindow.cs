using Microsoft.EntityFrameworkCore;

namespace m4d.Utilities;

/// <summary>
/// Turns a date range on UsageLog into an Id range, so the admin pages read a clustered range of
/// the table instead of all of it. There's no index on Date, but Id is an identity column and so
/// rises with insert time: a binary search over Id finds where the window starts in a few dozen
/// small seeks.
/// </summary>
public static class UsageLogWindow
{
    /// <summary>The window choices the admin pages offer, in days. 0 means everything.</summary>
    public static readonly IReadOnlyList<int> DayChoices = [7, 30, 90, 365];

    public const int DefaultDays = 30;

    /// <summary>
    /// Date is the client's event time, and an anonymous visitor's queue can wait in localStorage
    /// for days before it's sent. The search starts this much earlier than the window, and the
    /// queries keep their own Date condition to be exact.
    /// </summary>
    public static readonly TimeSpan Slack = TimeSpan.FromDays(3);

    /// <summary>
    /// Each probe takes the latest Date among this many consecutive rows. A late-sent row has an
    /// old Date, but rows sent around the same time sit next to it, so the maximum tracks insert
    /// time. That holds while late rows come in runs shorter than this. A run is one client's
    /// queue, sent together with consecutive Ids, and a queue holds at most 100 events (the
    /// client's maxQueueSize and LogBatch's limit), so this leaves room for several at once.
    /// </summary>
    public const int ProbeRows = 500;

    /// <summary>
    /// A days value the pages accept: one of <see cref="DayChoices"/>, or 0 (everything) where
    /// <paramref name="allowAll"/> is true. Anything else becomes the default; 0 in Production
    /// becomes the longest choice.
    /// </summary>
    public static int Normalize(int days, bool allowAll)
    {
        if (days <= 0)
        {
            return allowAll ? 0 : DayChoices[^1];
        }

        return DayChoices.Contains(days) ? days : DefaultDays;
    }

    /// <summary>The start of a window of <paramref name="days"/> days ending now; null for 0.</summary>
    public static DateTimeOffset? Start(int days, DateTimeOffset now)
    {
        return days > 0 ? now.AddDays(-days) : null;
    }

    /// <summary>
    /// An Id at or below the first row inserted on or after <paramref name="from"/> less
    /// <see cref="Slack"/>. Every row whose Date is on or after <paramref name="from"/> has an Id
    /// at least this large, unless its client sat on it for longer than the slack. Returns one past
    /// the largest Id when no row is that recent, and 0 for an empty table.
    /// </summary>
    public static Task<long> LowerIdBound(
        IQueryable<UsageLog> log, DateTimeOffset from, CancellationToken cancellationToken = default)
    {
        return FirstProbeReaching(log, from - Slack, cancellationToken);
    }

    /// <summary>
    /// An Id above every row whose Date is before <paramref name="to"/>, unless its client sat on
    /// it for longer than <see cref="Slack"/>: a query for a day long past then reads that day's
    /// rows and not every later one. LogBatch keeps Dates from running ahead of the server's
    /// clock, so a row's Date is never after its insert time, and every row past the probe that
    /// found a Date of <paramref name="to"/> plus the slack was inserted later than that.
    /// </summary>
    public static async Task<long> UpperIdBound(
        IQueryable<UsageLog> log, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var first = await FirstProbeReaching(log, to + Slack, cancellationToken);

        // The probe is ProbeRows rows, not Ids: identity values have gaps (SQL Server skips ahead
        // after a restart), so end past the probe's last Id rather than at first + ProbeRows.
        var last = await log
            .Where(l => l.Id >= first)
            .OrderBy(l => l.Id)
            .Take(ProbeRows)
            .MaxAsync(l => (long?)l.Id, cancellationToken);
        return (last ?? first) + 1;
    }

    /// <summary>
    /// The smallest Id whose probe (the ProbeRows rows from it on) holds a Date on or after
    /// <paramref name="date"/>: one past the largest Id when none does, and 0 for an empty table.
    /// </summary>
    private static async Task<long> FirstProbeReaching(
        IQueryable<UsageLog> log, DateTimeOffset date, CancellationToken cancellationToken)
    {
        var maxId = await log.MaxAsync(l => (long?)l.Id, cancellationToken);
        if (maxId == null)
        {
            return 0;
        }

        var lo = await log.MinAsync(l => l.Id, cancellationToken);
        var hi = maxId.Value + 1;
        while (lo < hi)
        {
            // There's always a row at or after mid (mid <= maxId), so Max has something to read.
            var mid = lo + (hi - lo) / 2;
            var latest = await log
                .Where(l => l.Id >= mid)
                .OrderBy(l => l.Id)
                .Take(ProbeRows)
                .MaxAsync(l => l.Date, cancellationToken);

            if (latest >= date)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }
}
