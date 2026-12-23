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
    /// Each probe takes the latest Date among this many consecutive rows. One late-sent row has an
    /// old Date, but its neighbors were sent when it was, so the maximum tracks insert time.
    /// </summary>
    public const int ProbeRows = 50;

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
    public static async Task<long> LowerIdBound(
        IQueryable<UsageLog> log, DateTimeOffset from, CancellationToken cancellationToken = default)
    {
        var start = from - Slack;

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

            if (latest >= start)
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
