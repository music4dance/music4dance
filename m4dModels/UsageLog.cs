namespace m4dModels;

public class UsageLog
{
    // Column lengths, used by DanceMusicContext.OnModelCreating and by the usage beacon, which
    // clips each value to fit
    public const int UsageIdLength = 40;
    public const int PageLength = 100;
    public const int QueryLength = 256;
    public const int FilterLength = 256;
    public const int ReferrerLength = 1024;
    public const int UserAgentLength = 256;

    // Sent by every browser whose localStorage is unavailable (useUsageTracking.ts), so it
    // doesn't identify a visitor
    public const string FallbackUsageId = "00000000-0000-0000-0000-000000000001";

    public long Id { get; set; }
    public string UsageId { get; set; }
    public string UserName { get; set; }
    public DateTimeOffset Date { get; set; }
    public string Page { get; set; }
    public string Query { get; set; }
    public string Filter { get; set; }
    public string Referrer { get; set; }
    public string UserAgent { get; set; }
}
// One user, across every UsageId they've used, or one UsageId that never signed in.
public class UsageSummary
{
    // A JSON array, most hits first
    public string UsageIds { get; set; }
    public string UserName { get; set; }
    public DateTimeOffset MinDate { get; set; }
    public DateTimeOffset MaxDate { get; set; }
    public int Hits { get; set; }

}
