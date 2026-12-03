namespace m4d.ViewModels;

/// <summary>
/// The numbers the Diagnostics Overview (/Admin/Diagnostics) shows in its "at a glance" row, each
/// linking to the page with the detail, plus the few values the page can't read from a service.
/// </summary>
public class DiagnosticsOverviewModel
{
    public int Http4xxLastHour { get; init; }
    public int RateLimitedLastHour { get; init; }
    public int FailedSignInsLastHour { get; init; }
    public double WorkingSetMB { get; init; }

    public string StatsUpdateSource { get; init; }
    public DateTime StatsUpdateTime { get; init; }

    public bool IsDebug { get; init; }

    /// <summary>The Expire my Spotify connection test hook is refused in Production</summary>
    public bool CanExpireSpotifyConnection { get; init; }
}
