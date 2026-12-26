using m4dModels;

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace m4d.Utilities;

/// <summary>
/// Turns a date range on UsageLog into the exact range of Ids its rows have, from a seek on
/// <see cref="DateIndex"/>, so the admin pages read a clustered range of the table instead of all
/// of it.
/// </summary>
public static class UsageLogWindow
{
    /// <summary>The window choices the admin pages offer, in days. 0 means everything.</summary>
    public static readonly IReadOnlyList<int> DayChoices = [7, 30, 90, 365];

    public const int DefaultDays = 30;

    /// <summary>The index on UsageLog.Date (migration UsageLogDate).</summary>
    public const string DateIndex = "IX_UsageLog_Date";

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
    /// The smallest and largest Id among the rows dated on or after <paramref name="from"/> and,
    /// when given, before <paramref name="to"/>; null when there are none. Exact, late-sent rows
    /// (a client's queue can wait days to be sent) included: a query that adds
    /// <c>Id BETWEEN Lo AND Hi</c> to its own date condition reads a clustered range and misses
    /// nothing.
    /// </summary>
    public static async Task<(long Lo, long Hi)?> IdRange(DanceMusicContext context, DateTimeOffset from,
        DateTimeOffset? to = null, CancellationToken cancellationToken = default)
    {
        IdBounds bounds;
        if (context.Database.IsSqlServer())
        {
            // The hint is needed. Without it SQL Server can answer MIN(Id) by reading the
            // clustered index in Id order until a row matches, costed on the assumption that
            // matches are spread evenly; they're all at the end, so that reads nearly the whole
            // table. The Date index holds Id as its row locator, so the seek covers the query.
            var sql = $"SELECT MIN([Id]) AS [Lo], MAX([Id]) AS [Hi] FROM dbo.UsageLog WITH (INDEX({DateIndex})) "
                + "WHERE [Date] >= @from" + (to == null ? "" : " AND [Date] < @to");
            var parameters = new List<SqlParameter> { new("@from", from) };
            if (to != null)
            {
                parameters.Add(new SqlParameter("@to", to.Value));
            }
            bounds = (await context.Database.SqlQueryRaw<IdBounds>(sql, [.. parameters])
                .ToListAsync(cancellationToken))[0];
        }
        else
        {
            // Other providers (the tests' in-memory database) have no hints, and no plans to fear.
            var rows = context.UsageLog.Where(l => l.Date >= from);
            if (to != null)
            {
                var end = to.Value;
                rows = rows.Where(l => l.Date < end);
            }
            bounds = new IdBounds
            {
                Lo = await rows.MinAsync(l => (long?)l.Id, cancellationToken),
                Hi = await rows.MaxAsync(l => (long?)l.Id, cancellationToken),
            };
        }

        return bounds.Lo == null ? null : (bounds.Lo.Value, bounds.Hi.Value);
    }
}

/// <summary>The row <see cref="UsageLogWindow.IdRange"/> reads; both null when no row matched.</summary>
public sealed class IdBounds
{
    public long? Lo { get; set; }
    public long? Hi { get; set; }
}
