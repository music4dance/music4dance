namespace m4d.Utilities;

public static class FeatureFlags
{
    public const string ActivityLogging = "ActivityLogging";
    public const string ArtistIndex = "ArtistIndex";
    public const string Captcha = "Captcha";
    public const string ClientSideUsageLogging = "ClientSideUsageLogging";
    public const string CustomerReminder = "CustomerReminder";
    public const string GoogleTagManager = "GoogleTagManager";
    public const string GoogleTags = "GoogleTags";
    public const string PublicApi = "PublicApi";
    public const string SongPropertyCompression = "SongPropertyCompression";
    public const string UsageLogging = "UsageLogging";

    /// <summary>
    /// Vote clauses in a user filter read the UserVotes index field (exact OData) instead of
    /// testing each song in memory. Turn on only once the field is backfilled; turning it off
    /// again is always safe. See architecture/runbooks/user-votes-index-operations.md.
    /// </summary>
    public const string UserVotesFilter = "UserVotesFilter";
}
