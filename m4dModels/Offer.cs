using System.Globalization;

namespace m4dModels;

// Offers: partner codes, perks, gifts and offer codes on one model. Stage 1 (the DanzQ codes)
// handles Imported codes redeemed elsewhere with no effect here; the other values are defined so
// later stages add behavior without a schema change. See architecture/users-admin/offers-and-codes.md.

/// <summary>Where an offer's codes come from.</summary>
public enum OfferCodeSource
{
    // No code: a link or message is the whole perk
    None = 0,

    // One value every claimant sees (a download password)
    Shared = 1,

    // A pool uploaded from a partner
    Imported = 2,

    // Codes music4dance creates (gifts, offer codes)
    Generated = 3
}

/// <summary>Where an offer's codes are redeemed.</summary>
public enum OfferRedemption
{
    // Someone else honors it (the partner's app, the App Store, a book site)
    External = 0,

    // music4dance's own redeem page
    Music4dance = 1,

    // Stripe Checkout (discounts)
    Stripe = 2
}

/// <summary>What music4dance does when a code is redeemed here.</summary>
public enum OfferEffect
{
    None = 0,
    GrantPremium = 1
}

/// <summary>Who can claim an offer.</summary>
public enum OfferEligibilityRule
{
    // Anyone signed in (claims always need an account in stage 1)
    Anyone = 0,
    SignedIn = 1,

    // Basic or higher with SubscriptionEnd in the future
    PaidSubscriber = 2,

    // A paid subscriber whose subscription started between SubscribedFrom and SubscribedTo
    SubscribedBetween = 3
}

public enum OfferClaimLimit
{
    OncePerUser = 0,
    OncePerUserPerBatch = 1,
    Unlimited = 2
}

public enum OfferStatus
{
    Draft = 0,
    Active = 1,
    Paused = 2,
    Ended = 3
}

/// <summary>
/// A code's status. Expiry isn't a status: it's worked out from <see cref="OfferCode.ExpiresAt"/>
/// wherever it matters, so no job has to keep it current.
/// </summary>
public enum OfferCodeStatus
{
    Available = 0,
    Claimed = 1,
    Redeemed = 2,
    Void = 3
}

public enum OfferClaimSource
{
    Profile = 0,
    PurchaseSuccess = 1,
    Purchase = 2,
    Admin = 3
}

/// <summary>
/// Something music4dance gives out: what it is, who can have it and when. The id is a slug that
/// doesn't change (danzq-3-month).
/// </summary>
public class Offer
{
    public string Id { get; set; }
    public string Name { get; set; }

    // Plain text; line breaks are kept. What it is and why the user is getting it.
    public string Description { get; set; }

    // Plain text; how to redeem the code
    public string Instructions { get; set; }

    // A link with {code} replaced by the code, e.g. an App Store offer-code redemption link
    public string RedeemUrl { get; set; }

    // The partner the offer comes from, when the partner has a Partner API record
    public string PartnerClientId { get; set; }

    public OfferCodeSource CodeSource { get; set; } = OfferCodeSource.Imported;

    // For Shared offers: the one code and link every claimant sees
    public string SharedCode { get; set; }
    public string SharedLink { get; set; }

    public OfferRedemption Redemption { get; set; } = OfferRedemption.External;
    public OfferEffect Effect { get; set; } = OfferEffect.None;
    public int? GrantMonths { get; set; }
    public SubscriptionLevel? GrantLevel { get; set; }

    public OfferEligibilityRule Eligibility { get; set; } = OfferEligibilityRule.PaidSubscriber;
    public SubscriptionLevel? MinLevel { get; set; }
    public DateOnly? SubscribedFrom { get; set; }
    public DateOnly? SubscribedTo { get; set; }

    public OfferClaimLimit ClaimLimit { get; set; } = OfferClaimLimit.OncePerUser;

    // The dates the offer shows to users, inclusive (UTC)
    public DateOnly? StartsAt { get; set; }
    public DateOnly? EndsAt { get; set; }

    public OfferStatus Status { get; set; } = OfferStatus.Draft;

    // Email the admins when a claim leaves this many usable codes or fewer
    public int? LowStockThreshold { get; set; }

    // The usable count at the last low-stock email; null until the stock is low again. Cleared
    // when codes are added or their expiry changes, so the next low point sends a new email.
    public int? LowStockEmailed { get; set; }

    // Show the offer to people who don't qualify, as a reason to subscribe
    public bool ShowTeaser { get; set; }

    public DateTimeOffset Created { get; set; }
    public string CreatedBy { get; set; }

    public PartnerClient PartnerClient { get; set; }
    public ICollection<OfferCode> Codes { get; set; } = [];
    public ICollection<OfferClaim> Claims { get; set; } = [];

    /// <summary>Active, and today is within its dates.</summary>
    public bool IsLive(DateOnly today) =>
        Status == OfferStatus.Active
        && (StartsAt == null || StartsAt <= today)
        && (EndsAt == null || EndsAt >= today);

    /// <summary>
    /// Who the offer is for, for a teaser: "music4dance Silver subscribers and above", with the
    /// window for a SubscribedBetween offer.
    /// </summary>
    public string AudienceDescription()
    {
        var who = MinLevel is null or <= SubscriptionLevel.Basic
            ? "music4dance premium subscribers"
            : MinLevel == SubscriptionLevel.Gold
                ? "music4dance Gold subscribers"
                : $"music4dance {MinLevel} subscribers and above";
        if (Eligibility != OfferEligibilityRule.SubscribedBetween)
        {
            return who;
        }

        static string Date(DateOnly date) => date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        return (SubscribedFrom, SubscribedTo) switch
        {
            ({ } from, { } to) => $"{who} who subscribed between {Date(from)} and {Date(to)}",
            ({ } from, null) => $"{who} who subscribed on or after {Date(from)}",
            (null, { } to) => $"{who} who subscribed by {Date(to)}",
            _ => who
        };
    }

    /// <summary>Whether a subscription that started on this date falls in the offer's window.</summary>
    public bool InSubscribedWindow(DateTime start)
    {
        var date = DateOnly.FromDateTime(start);
        return (SubscribedFrom == null || date >= SubscribedFrom) && (SubscribedTo == null || date <= SubscribedTo);
    }

    /// <summary>The redeem link for a code, or null when the offer has none.</summary>
    public string RedeemLink(string code) =>
        string.IsNullOrWhiteSpace(RedeemUrl) || string.IsNullOrEmpty(code)
            ? null
            : RedeemUrl.Replace("{code}", Uri.EscapeDataString(code), StringComparison.Ordinal);
}

/// <summary>One code in an offer's pool.</summary>
public class OfferCode
{
    public int Id { get; set; }
    public string OfferId { get; set; }
    public string Code { get; set; }

    // "2026-12 launch", "2027-Q1": for reporting, per-batch limits and per-batch expiry
    public string Batch { get; set; }

    // The last day the code can be used (UTC); null when it doesn't expire
    public DateOnly? ExpiresAt { get; set; }

    // A concurrency token: claiming updates it WHERE it's still Available, so two people can't
    // take the same code
    public OfferCodeStatus Status { get; set; }

    public DateTimeOffset ImportedAt { get; set; }
    public string ImportedBy { get; set; }

    // Set when a redemption is known: here for Music4dance codes, or reported by a partner
    public DateTimeOffset? RedeemedAt { get; set; }
    public string RedeemedByUserId { get; set; }

    // For a gift: the Stripe session that paid for it
    public string PurchaseSessionId { get; set; }

    public Offer Offer { get; set; }
    public ICollection<OfferClaim> Claims { get; set; } = [];

    public bool IsExpired(DateOnly today) => ExpiresAt != null && ExpiresAt < today;

    /// <summary>Available and not expired: a code that can still be handed out.</summary>
    public bool IsUsable(DateOnly today) => Status == OfferCodeStatus.Available && !IsExpired(today);
}

/// <summary>
/// One time someone received an offer. The claim stays when the user is deleted (UserId becomes
/// null), so a code someone has seen never goes back into the pool.
/// </summary>
public class OfferClaim
{
    // The LimitKey of every claim under OncePerUser
    public const string OncePerUserKey = "";

    public int Id { get; set; }
    public string OfferId { get; set; }

    // Null for Shared and None offers
    public int? OfferCodeId { get; set; }

    public string UserId { get; set; }

    // An anonymous gift buyer's address, or a gift recipient's (later stages)
    public string Email { get; set; }

    // What the per-user limit counts: "" for OncePerUser, the batch for OncePerUserPerBatch.
    // Unique with (OfferId, UserId), so a double click or a second tab can't take two codes. A
    // revoked claim, or an extra code an admin gives by hand, gets a key of its own.
    public string LimitKey { get; set; } = OncePerUserKey;

    public DateTimeOffset ClaimedAt { get; set; }
    public OfferClaimSource Source { get; set; }

    // "I've used it", from the user (not built yet)
    public DateTimeOffset? UserMarkedUsed { get; set; }

    // How often the user has been shown the code
    public int ViewCount { get; set; }
    public DateTimeOffset? LastViewedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
    public string RevokedBy { get; set; }
    public string Note { get; set; }

    public Offer Offer { get; set; }
    public OfferCode Code { get; set; }
    public ApplicationUser User { get; set; }

    public bool IsRevoked => RevokedAt != null;
}
