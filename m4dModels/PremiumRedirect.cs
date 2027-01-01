namespace m4dModels;

/// <summary>
/// What the RequiresPremium page says. The code that finds a search needs premium picks the reason;
/// ContentController.HandleRedirect adds the link back.
/// </summary>
public class PremiumRedirect
{
    private const string HelpUrl = "https://music4dance.blog/music4dance-help/";

    public string FeatureType { get; init; } = "search";
    public string Reason { get; init; }
    public string FeatureName { get; init; }
    public string InfoUrl { get; init; }
    public string RedirectUrl { get; set; }

    public static PremiumRedirect BonusContent() => new()
    {
        Reason = "Bonus content is part of a premium membership.",
        FeatureName = "bonus content",
        InfoUrl = HelpUrl + "bonus-content/"
    };

    public static PremiumRedirect ExtraActivity() => new()
    {
        Reason = "Searching on more than one user activity is part of a premium membership.",
        FeatureName = "premium memberships",
        InfoUrl = HelpUrl + "subscriptions/"
    };
}
