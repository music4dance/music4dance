using System.Globalization;
using System.Text;

using Microsoft.EntityFrameworkCore;

namespace m4d.Services;

/// <summary>Tells the admins that an offer is running out of codes.</summary>
public interface IOfferNotifier
{
    Task LowStock(Offer offer, int usable);
}

/// <summary>A message for the admin about why an offer change was refused.</summary>
public class OfferException(string message) : Exception(message);

/// <summary>Who qualifies for an offer. The one definition of "paid subscriber" for offers.</summary>
public static class OfferEligibility
{
    /// <summary>
    /// Basic or higher, with SubscriptionEnd in the future. Excludes the admin-granted trial role
    /// and the window between expiry and the nightly job that removes the premium role.
    /// </summary>
    public static bool IsPaidSubscriber(ApplicationUser user, DateTime now) =>
        user != null
        && user.SubscriptionLevel >= SubscriptionLevel.Basic
        && user.SubscriptionEnd != null && user.SubscriptionEnd > now;

    public static bool IsEligible(Offer offer, ApplicationUser user, DateTime now) =>
        Check(offer, user, now) == OfferIneligibility.None;

    /// <summary>
    /// Why the user doesn't qualify, or None when they do. A minimum level needs a current paid
    /// subscription whatever the rule: SubscriptionLevel isn't reset when a subscription lapses.
    /// </summary>
    public static OfferIneligibility Check(Offer offer, ApplicationUser user, DateTime now)
    {
        if (user == null)
        {
            return OfferIneligibility.NotSignedIn;
        }

        var needsSubscription = offer.MinLevel != null
            || offer.Eligibility is not (OfferEligibilityRule.Anyone or OfferEligibilityRule.SignedIn);
        if (needsSubscription && !IsPaidSubscriber(user, now))
        {
            return OfferIneligibility.NotSubscriber;
        }

        if (offer.Eligibility == OfferEligibilityRule.SubscribedBetween
            && (user.SubscriptionStart == null || !offer.InSubscribedWindow(user.SubscriptionStart.Value)))
        {
            return OfferIneligibility.OutsideWindow;
        }

        return offer.MinLevel != null && user.SubscriptionLevel < offer.MinLevel
            ? OfferIneligibility.BelowLevel
            : OfferIneligibility.None;
    }

    /// <summary>
    /// Whether subscribing or upgrading could make the user eligible, so a teaser is worth
    /// showing. SubscriptionStart is set once, at the first subscription, so someone outside a
    /// SubscribedBetween window stays outside it.
    /// </summary>
    public static bool CanBecomeEligible(Offer offer, ApplicationUser user, OfferIneligibility reason, DateTime now) =>
        reason switch
        {
            OfferIneligibility.BelowLevel => true,
            OfferIneligibility.NotSubscriber => offer.Eligibility != OfferEligibilityRule.SubscribedBetween
                || offer.InSubscribedWindow(user.SubscriptionStart ?? now),
            _ => false
        };
}

/// <summary>Why a user doesn't qualify for an offer.</summary>
public enum OfferIneligibility
{
    None,
    NotSignedIn,

    // No current paid subscription
    NotSubscriber,

    // Subscribed, but outside a SubscribedBetween offer's window
    OutsideWindow,

    // Subscribed below the offer's minimum level
    BelowLevel
}

public enum ClaimOutcome
{
    Claimed,
    AlreadyClaimed,
    NoneLeft,
    NotEligible,
    NotAvailable
}

public sealed record ClaimResult(ClaimOutcome Outcome, OfferClaim Claim = null)
{
    public bool HasCode => Claim != null;
}

/// <summary>A claim as the user sees it: the code, its expiry and the redeem link.</summary>
public sealed record ClaimView(OfferClaim Claim, string Code, DateOnly? ExpiresAt, bool Expired, string RedeemLink);

/// <summary>An offer as one user sees it.</summary>
public sealed class UserOffer
{
    public Offer Offer { get; init; }
    public bool Eligible => Reason == OfferIneligibility.None;

    // Why they don't qualify: a teaser asks a subscriber below the level to upgrade, anyone
    // else to subscribe
    public OfferIneligibility Reason { get; init; }

    // Eligible, the claim limit allows another, and a code is left
    public bool CanClaim { get; init; }

    // Eligible, the claim limit allows another, and no code is left
    public bool NoneLeft { get; init; }

    public IReadOnlyList<ClaimView> Claims { get; init; } = [];

    // Shown only as a reason to subscribe
    public bool IsTeaser => !Eligible && Claims.Count == 0;
}

public sealed record OfferCounts(
    int Total, int Available, int Claimed, int Redeemed, int Void, int ExpiredUnclaimed, int ClaimedExpired)
{
    // What's left to hand out: Available and not expired
    public int Usable => Available - ExpiredUnclaimed;
}

public sealed record OfferSummary(Offer Offer, OfferCounts Counts);

public sealed record BatchSummary(
    string Batch, OfferCounts Counts, DateOnly? EarliestExpiry, DateOnly? LatestExpiry, bool SomeNeverExpire,
    DateTimeOffset Imported);

public sealed record UploadLine(int Line, string Code, DateOnly? ExpiresAt, string Problem = null);

public sealed record UploadPreview(
    IReadOnlyList<UploadLine> Added, IReadOnlyList<UploadLine> Duplicates, IReadOnlyList<UploadLine> Invalid,
    int Blank);

/// <summary>
/// Offers and their codes: what a user can claim, claiming one, and the admin operations on
/// offers, codes and batches. Stage 1 hands out Imported codes that are redeemed elsewhere (the
/// DanzQ codes). See architecture/users-admin/offers-and-codes.md.
/// </summary>
public class OfferService(
    DanceMusicContext context, TimeProvider time, IOfferNotifier notifier, ILogger<OfferService> logger)
{
    // How many times to pick another code when someone else took the one picked
    private const int ClaimAttempts = 5;

    public DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    // SubscriptionEnd is written in server local time (PaymentController.Success)
    private DateTime LocalNow => time.GetLocalNow().DateTime;

    /// <summary>The offers stage 1 can hand out to users.</summary>
    public static bool IsHandled(Offer offer) =>
        offer.CodeSource == OfferCodeSource.Imported && offer.Redemption == OfferRedemption.External;

    #region What a user sees

    /// <summary>
    /// The live offers the user qualifies for, has claimed, or should see as a teaser, with their
    /// claims (revoked ones left out).
    /// </summary>
    public async Task<List<UserOffer>> OffersForUser(ApplicationUser user)
    {
        if (user == null)
        {
            return [];
        }

        var today = Today;
        var offers = (await context.Offers.AsNoTracking()
                .Where(o => o.Status == OfferStatus.Active)
                .OrderBy(o => o.Name)
                .ToListAsync())
            .Where(o => o.IsLive(today) && IsHandled(o))
            .ToList();
        if (offers.Count == 0)
        {
            return [];
        }

        var offerIds = offers.Select(o => o.Id).ToList();
        var claims = await context.OfferClaims.AsNoTracking()
            .Include(c => c.Code)
            .Where(c => c.UserId == user.Id && offerIds.Contains(c.OfferId) && c.RevokedAt == null)
            .OrderBy(c => c.ClaimedAt)
            .ToListAsync();

        var result = new List<UserOffer>();
        foreach (var offer in offers)
        {
            var mine = claims.Where(c => c.OfferId == offer.Id).ToList();
            var reason = OfferEligibility.Check(offer, user, LocalNow);
            var eligible = reason == OfferIneligibility.None;
            if (!eligible && mine.Count == 0
                && !(offer.ShowTeaser && OfferEligibility.CanBecomeEligible(offer, user, reason, LocalNow)))
            {
                continue;
            }

            var mayClaimAnother = eligible && MayClaimAnother(offer, mine);
            var codesLeft = mayClaimAnother && await UsableCodes(offer, mine).AnyAsync();
            result.Add(new UserOffer
            {
                Offer = offer,
                Reason = reason,
                CanClaim = mayClaimAnother && codesLeft,
                NoneLeft = mayClaimAnother && !codesLeft,
                Claims = [.. mine.Select(c => View(offer, c, today))]
            });
        }

        return result;
    }

    /// <summary>Records that the user was shown these claims' codes.</summary>
    public async Task MarkViewed(IEnumerable<int> claimIds)
    {
        var ids = claimIds.ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var now = time.GetUtcNow();
        foreach (var claim in await context.OfferClaims.Where(c => ids.Contains(c.Id)).ToListAsync())
        {
            claim.ViewCount += 1;
            claim.LastViewedAt = now;
        }

        _ = await context.SaveChangesAsync();
    }

    private static ClaimView View(Offer offer, OfferClaim claim, DateOnly today)
    {
        var code = claim.Code?.Code;
        return new ClaimView(claim, code, claim.Code?.ExpiresAt, claim.Code?.IsExpired(today) ?? false,
            offer.RedeemLink(code));
    }

    #endregion

    #region Claiming

    /// <summary>
    /// Gives the user a code from the offer, or the one they already have. Asking twice is
    /// harmless: the second call returns the first claim.
    /// </summary>
    public async Task<ClaimResult> Claim(ApplicationUser user, string offerId,
        OfferClaimSource source = OfferClaimSource.Profile)
    {
        var offer = await context.Offers.FindAsync(offerId);
        if (user == null || offer == null || !offer.IsLive(Today) || !IsHandled(offer))
        {
            return new ClaimResult(ClaimOutcome.NotAvailable);
        }

        if (!OfferEligibility.IsEligible(offer, user, LocalNow))
        {
            return new ClaimResult(ClaimOutcome.NotEligible);
        }

        return await TakeCode(offer, user, source, null, null);
    }

    /// <summary>
    /// An admin gives the user a code by hand, whatever their eligibility and the offer's status.
    /// A user who already has a code under the claim limit gets another one.
    /// </summary>
    public async Task<ClaimResult> Give(string offerId, ApplicationUser user, string givenBy, string note)
    {
        var offer = await context.Offers.FindAsync(offerId);
        if (user == null || offer == null)
        {
            return new ClaimResult(ClaimOutcome.NotAvailable);
        }

        return await TakeCode(offer, user, OfferClaimSource.Admin, givenBy, Trim(note, 500));
    }

    private async Task<ClaimResult> TakeCode(Offer offer, ApplicationUser user, OfferClaimSource source,
        string givenBy, string note)
    {
        for (var attempt = 0; attempt < ClaimAttempts; attempt++)
        {
            var mine = await context.OfferClaims
                .Where(c => c.OfferId == offer.Id && c.UserId == user.Id && c.RevokedAt == null)
                .OrderBy(c => c.ClaimedAt)
                .ToListAsync();

            if (givenBy == null && !MayClaimAnother(offer, mine))
            {
                return new ClaimResult(ClaimOutcome.AlreadyClaimed, Existing(offer, mine));
            }

            var code = await UsableCodes(offer, givenBy == null ? mine : [])
                .OrderBy(c => c.ExpiresAt == null)
                .ThenBy(c => c.ExpiresAt)
                .ThenBy(c => c.Id)
                .FirstOrDefaultAsync();
            if (code == null)
            {
                return new ClaimResult(ClaimOutcome.NoneLeft);
            }

            var key = LimitKey(offer, code);
            if (mine.Any(c => c.LimitKey == key))
            {
                // Only an admin gets here: an extra code beyond the limit
                key = $"admin-{code.Id}";
            }

            code.Status = OfferCodeStatus.Claimed;
            var claim = new OfferClaim
            {
                OfferId = offer.Id,
                OfferCodeId = code.Id,
                UserId = user.Id,
                LimitKey = key,
                ClaimedAt = time.GetUtcNow(),
                Source = source,
                Note = givenBy == null ? null : $"Given by {givenBy}{(note == null ? "" : ": " + note)}"
            };
            _ = context.OfferClaims.Add(claim);

            // Saved with the claim, so every claim has its activity-log row. The code's id, never
            // the code: codes stay out of logs.
            var activity = Activity("OfferClaim", user.Id, new
            {
                offer = offer.Id, codeId = code.Id, source = claim.Source.ToString(), givenBy
            });

            try
            {
                _ = await context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Someone else took this code first: pick another
                await Undo(code, claim, activity);
                continue;
            }
            catch (DbUpdateException ex)
            {
                // The unique claim index: the same user claimed at the same moment (a double
                // click, a second tab). Return the claim that won, rather than look for another
                // code: under a per-batch limit that would take a second one.
                await Undo(code, claim, activity);
                var winner = await context.OfferClaims.FirstOrDefaultAsync(c =>
                    c.OfferId == offer.Id && c.UserId == user.Id && c.LimitKey == key);
                if (winner == null)
                {
                    throw;
                }

                logger.LogInformation(ex, "Offer {Offer}: a second claim by the same user lost the race", offer.Id);
                return new ClaimResult(ClaimOutcome.AlreadyClaimed, winner);
            }

            logger.LogInformation("Offer {Offer}: claim {Claim} by {User} ({Source})",
                offer.Id, claim.Id, user.UserName, claim.Source);
            await CheckStock(offer);
            return new ClaimResult(ClaimOutcome.Claimed, claim);
        }

        logger.LogWarning("Offer {Offer}: gave up claiming after {Attempts} attempts", offer.Id, ClaimAttempts);
        return new ClaimResult(ClaimOutcome.NoneLeft);
    }

    private async Task Undo(OfferCode code, OfferClaim claim, ActivityLog activity)
    {
        context.Entry(claim).State = EntityState.Detached;
        context.Entry(activity).State = EntityState.Detached;
        await context.Entry(code).ReloadAsync();
    }

    /// <summary>
    /// Adds an activity-log row, saved with the change it records. Offer claims and revocations
    /// are logged whatever the ActivityLogging flag says: they hand out or take back something a
    /// partner gave us.
    /// </summary>
    private ActivityLog Activity(string action, string userId, object details)
    {
        var entry = new ActivityLog(action, null, details) { ApplicationUserId = userId, Date = time.GetUtcNow() };
        _ = context.ActivityLog.Add(entry);
        return entry;
    }

    private static OfferClaim Existing(Offer offer, List<OfferClaim> mine) =>
        offer.ClaimLimit == OfferClaimLimit.OncePerUser
            ? mine.FirstOrDefault(c => c.LimitKey == OfferClaim.OncePerUserKey) ?? mine.LastOrDefault()
            : mine.LastOrDefault();

    private static bool MayClaimAnother(Offer offer, IEnumerable<OfferClaim> mine) =>
        offer.ClaimLimit switch
        {
            OfferClaimLimit.OncePerUser => !mine.Any(c => c.LimitKey == OfferClaim.OncePerUserKey),
            // Whether a batch they haven't claimed from has a code is UsableCodes' question
            OfferClaimLimit.OncePerUserPerBatch => true,
            _ => true
        };

    private static string LimitKey(Offer offer, OfferCode code) =>
        offer.ClaimLimit switch
        {
            OfferClaimLimit.OncePerUser => OfferClaim.OncePerUserKey,
            OfferClaimLimit.OncePerUserPerBatch => code.Batch,
            _ => $"#{code.Id}"
        };

    /// <summary>The codes this user could be given: Available, not expired, and for a
    /// once-per-batch offer, not from a batch they've claimed from.</summary>
    private IQueryable<OfferCode> UsableCodes(Offer offer, IEnumerable<OfferClaim> mine)
    {
        var today = Today;
        var query = context.OfferCodes.Where(c =>
            c.OfferId == offer.Id && c.Status == OfferCodeStatus.Available
            && (c.ExpiresAt == null || c.ExpiresAt >= today));
        if (offer.ClaimLimit == OfferClaimLimit.OncePerUserPerBatch)
        {
            var batches = mine.Select(c => c.LimitKey).ToList();
            query = query.Where(c => !batches.Contains(c.Batch));
        }

        return query;
    }

    /// <summary>
    /// Emails the admins the first time a claim finds the usable codes at or below the offer's
    /// threshold, and again when they run out. Expiry, a retired batch or two claims at once can
    /// skip past the threshold, so this checks "at or below", and LowStockEmailed keeps it to
    /// one email per low point.
    /// </summary>
    private async Task CheckStock(Offer offer)
    {
        if (offer.LowStockThreshold is not { } threshold)
        {
            return;
        }

        try
        {
            var usable = await UsableCodes(offer, []).CountAsync();
            if (usable > threshold)
            {
                return;
            }

            if (offer.LowStockEmailed == null || (usable == 0 && offer.LowStockEmailed > 0))
            {
                offer.LowStockEmailed = usable;
                _ = await context.SaveChangesAsync();
                await notifier.LowStock(offer, usable);
            }
        }
        catch (Exception ex)
        {
            // The claim is saved: a failed email mustn't turn it into an error for the user
            logger.LogError(ex, "Offer {Offer}: couldn't send the low-stock email", offer.Id);
        }
    }

    #endregion

    #region Offers (admin)

    public async Task<List<OfferSummary>> Summaries()
    {
        var offers = await context.Offers.AsNoTracking().Include(o => o.PartnerClient)
            .OrderBy(o => o.Status).ThenBy(o => o.Name).ToListAsync();
        var codes = await CodeFacts(null);
        return [.. offers.Select(o => new OfferSummary(o, Count(codes.Where(c => c.OfferId == o.Id))))];
    }

    public Task<Offer> Offer(string id) =>
        context.Offers.Include(o => o.PartnerClient).FirstOrDefaultAsync(o => o.Id == id);

    public Task<List<PartnerClient>> PartnerClients() =>
        context.PartnerClients.AsNoTracking().OrderBy(c => c.Name).ToListAsync();

    /// <summary>Adds or updates an offer from the admin form, or throws with a message.</summary>
    public async Task<Offer> SaveOffer(Offer input, bool create, string userName)
    {
        var id = input.Id?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
        {
            throw new OfferException("The id must be 1 to 64 lowercase letters, digits and hyphens.");
        }

        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new OfferException("The offer needs a name.");
        }

        if (input.StartsAt != null && input.EndsAt != null && input.EndsAt < input.StartsAt)
        {
            throw new OfferException("The offer ends before it starts.");
        }

        if (input.Eligibility == OfferEligibilityRule.SubscribedBetween)
        {
            if (input.SubscribedFrom == null && input.SubscribedTo == null)
            {
                throw new OfferException("Give the subscription window a start date, an end date or both.");
            }

            if (input.SubscribedFrom != null && input.SubscribedTo != null && input.SubscribedTo < input.SubscribedFrom)
            {
                throw new OfferException("The subscription window ends before it starts.");
            }
        }

        if (input.LowStockThreshold < 0)
        {
            throw new OfferException("The low-stock threshold can't be negative.");
        }

        var redeemUrl = Trim(input.RedeemUrl, 1024);
        if (redeemUrl != null && !(Uri.TryCreate(redeemUrl.Replace("{code}", "CODE"), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps))
        {
            throw new OfferException("The redeem link must be an https link.");
        }

        var partner = Trim(input.PartnerClientId, 40);
        if (partner != null && await context.PartnerClients.FindAsync(partner) == null)
        {
            throw new OfferException($"There's no partner client {partner}.");
        }

        var offer = await context.Offers.FindAsync(id);
        if (create)
        {
            if (offer != null)
            {
                throw new OfferException($"There's already an offer {id}.");
            }

            offer = new Offer { Id = id, Created = time.GetUtcNow(), CreatedBy = userName };
            _ = context.Offers.Add(offer);
        }
        else if (offer == null)
        {
            throw new OfferException($"There's no offer {id}.");
        }

        offer.Name = Trim(input.Name, 100);
        offer.Description = Trim(input.Description, 4000);
        offer.Instructions = Trim(input.Instructions, 4000);
        offer.RedeemUrl = redeemUrl;
        offer.PartnerClientId = partner;
        offer.Eligibility = input.Eligibility;
        offer.MinLevel = input.MinLevel is null or SubscriptionLevel.None ? null : input.MinLevel;
        offer.SubscribedFrom = input.SubscribedFrom;
        offer.SubscribedTo = input.SubscribedTo;
        offer.ClaimLimit = input.ClaimLimit;
        offer.StartsAt = input.StartsAt;
        offer.EndsAt = input.EndsAt;
        offer.Status = input.Status;
        if (offer.LowStockThreshold != input.LowStockThreshold)
        {
            offer.LowStockEmailed = null;
        }

        offer.LowStockThreshold = input.LowStockThreshold;
        offer.ShowTeaser = input.ShowTeaser;

        _ = await context.SaveChangesAsync();
        return offer;
    }

    /// <summary>Paid subscribers who qualify for the offer and haven't claimed it, for telling them.</summary>
    public async Task<List<ApplicationUser>> EligibleUnclaimed(string offerId)
    {
        var offer = await context.Offers.FindAsync(offerId);
        if (offer == null)
        {
            return [];
        }

        var now = LocalNow;
        var claimed = context.OfferClaims.Where(c => c.OfferId == offerId && c.RevokedAt == null && c.UserId != null)
            .Select(c => c.UserId);
        var candidates = await context.Users.AsNoTracking()
            .Where(u => u.SubscriptionLevel >= SubscriptionLevel.Basic && u.SubscriptionEnd > now
                && !claimed.Contains(u.Id))
            .OrderBy(u => u.UserName)
            .ToListAsync();
        return [.. candidates.Where(u => !u.IsPseudo && OfferEligibility.IsEligible(offer, u, now))];
    }

    #endregion

    #region Codes and batches (admin)

    /// <summary>Every code of the offer, with its claims and their users, soonest expiry first.</summary>
    public Task<List<OfferCode>> Codes(string offerId) =>
        context.OfferCodes.AsNoTracking()
            .Include(c => c.Claims).ThenInclude(c => c.User)
            .Where(c => c.OfferId == offerId)
            .OrderBy(c => c.Batch).ThenBy(c => c.Id)
            .AsSplitQuery()
            .ToListAsync();

    public async Task<List<BatchSummary>> Batches(string offerId)
    {
        var codes = await CodeFacts(offerId);
        return [.. codes.GroupBy(c => c.Batch)
            .Select(g => new BatchSummary(g.Key, Count(g),
                g.Min(c => c.ExpiresAt), g.Max(c => c.ExpiresAt), g.Any(c => c.ExpiresAt == null),
                g.Min(c => c.ImportedAt)))
            .OrderBy(b => b.Imported)];
    }

    /// <summary>
    /// Checks pasted codes without saving them. Codes that differ only by case are duplicates:
    /// the database's unique index ignores case.
    /// </summary>
    public async Task<UploadPreview> PreviewUpload(string offerId, string text, DateOnly? defaultExpiry)
    {
        var existing = (await context.OfferCodes.Where(c => c.OfferId == offerId).Select(c => c.Code).ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<UploadLine>();
        var duplicates = new List<UploadLine>();
        var invalid = new List<UploadLine>();
        var blank = 0;

        var lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                blank += 1;
                continue;
            }

            var fields = line.Split([',', '\t', ';']).Select(f => f.Trim().Trim('"')).ToArray();
            var code = fields[0];
            if (i == 0 && string.Equals(code, "code", StringComparison.OrdinalIgnoreCase))
            {
                // A header row
                continue;
            }

            var expires = defaultExpiry;
            if (fields.Length > 1 && fields[1].Length > 0)
            {
                if (!DateOnly.TryParseExact(fields[1], ["yyyy-MM-dd", "yyyy/MM/dd", "M/d/yyyy"],
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    invalid.Add(new UploadLine(i + 1, code, null, $"\"{fields[1]}\" isn't a date (use yyyy-mm-dd)"));
                    continue;
                }

                expires = parsed;
            }

            if (code.Length == 0 || code.Length > 100 || code.Any(char.IsWhiteSpace))
            {
                invalid.Add(new UploadLine(i + 1, code, expires, "A code is 1 to 100 characters with no spaces"));
                continue;
            }

            if (!existing.Add(code))
            {
                duplicates.Add(new UploadLine(i + 1, code, expires));
                continue;
            }

            added.Add(new UploadLine(i + 1, code, expires));
        }

        return new UploadPreview(added, duplicates, invalid, blank);
    }

    /// <summary>Adds the new codes from the pasted text to a batch. Duplicates and invalid lines are skipped.</summary>
    public async Task<UploadPreview> Upload(string offerId, string text, string batch, DateOnly? defaultExpiry,
        string userName)
    {
        batch = Trim(batch, 50) ?? throw new OfferException("Give the batch a name, such as 2027-Q1.");
        var offer = await context.Offers.FindAsync(offerId) ?? throw new OfferException($"There's no offer {offerId}.");
        offer.LowStockEmailed = null;

        var preview = await PreviewUpload(offerId, text, defaultExpiry);
        var now = time.GetUtcNow();
        context.OfferCodes.AddRange(preview.Added.Select(line => new OfferCode
        {
            OfferId = offerId,
            Code = line.Code,
            Batch = batch,
            ExpiresAt = line.ExpiresAt,
            Status = OfferCodeStatus.Available,
            ImportedAt = now,
            ImportedBy = userName
        }));
        _ = await context.SaveChangesAsync();
        logger.LogInformation("Offer {Offer}: {User} added {Count} codes to batch {Batch}",
            offerId, userName, preview.Added.Count, batch);
        return preview;
    }

    /// <summary>Sets (or clears) the expiry of every code in the batch. Returns how many changed.</summary>
    public async Task<int> SetBatchExpiry(string offerId, string batch, DateOnly? expiresAt)
    {
        var codes = await context.OfferCodes.Where(c => c.OfferId == offerId && c.Batch == batch).ToListAsync();
        foreach (var code in codes)
        {
            code.ExpiresAt = expiresAt;
        }

        if (await context.Offers.FindAsync(offerId) is { } offer)
        {
            offer.LowStockEmailed = null;
        }

        _ = await context.SaveChangesAsync();
        return codes.Count;
    }

    /// <summary>Voids every Available code in the batch; claimed codes are untouched.</summary>
    public async Task<int> RetireBatch(string offerId, string batch)
    {
        var codes = await context.OfferCodes
            .Where(c => c.OfferId == offerId && c.Batch == batch && c.Status == OfferCodeStatus.Available)
            .ToListAsync();
        foreach (var code in codes)
        {
            code.Status = OfferCodeStatus.Void;
        }

        _ = await context.SaveChangesAsync();
        return codes.Count;
    }

    /// <summary>Takes an unclaimed code out of the pool.</summary>
    public async Task VoidCode(int codeId)
    {
        var code = await context.OfferCodes.FindAsync(codeId) ?? throw new OfferException("No such code.");
        if (code.Status != OfferCodeStatus.Available)
        {
            throw new OfferException("Only an available code can be voided. Revoke the claim instead.");
        }

        code.Status = OfferCodeStatus.Void;
        _ = await context.SaveChangesAsync();
    }

    /// <summary>
    /// Takes a claim back. The code returns to the pool only if the user was never shown it;
    /// otherwise it's voided. The user can claim again, and an admin can give them a code.
    /// </summary>
    public async Task<OfferClaim> RevokeClaim(int claimId, string revokedBy, string note)
    {
        var claim = await context.OfferClaims.Include(c => c.Code).FirstOrDefaultAsync(c => c.Id == claimId)
            ?? throw new OfferException("No such claim.");
        if (claim.IsRevoked)
        {
            throw new OfferException("That claim is already revoked.");
        }

        claim.RevokedAt = time.GetUtcNow();
        claim.RevokedBy = revokedBy;
        claim.Note = Trim(string.Join(" / ", new[] { claim.Note, Trim(note, 400) }.Where(n => n != null)), 500);
        claim.LimitKey = $"revoked-{claim.Id}";
        if (claim.Code != null && claim.Code.Status == OfferCodeStatus.Claimed)
        {
            claim.Code.Status = claim.ViewCount == 0 ? OfferCodeStatus.Available : OfferCodeStatus.Void;
        }

        _ = Activity("OfferRevoke", claim.UserId, new
        {
            offer = claim.OfferId, claim = claim.Id, codeId = claim.OfferCodeId, revokedBy,
            codeStatus = claim.Code?.Status.ToString()
        });
        _ = await context.SaveChangesAsync();
        return claim;
    }

    /// <summary>A batch as CSV: code, batch, expiry, status and claim date. Nothing about who claimed it.</summary>
    public async Task<string> ExportBatch(string offerId, string batch)
    {
        var today = Today;
        var codes = await context.OfferCodes.AsNoTracking().Include(c => c.Claims)
            .Where(c => c.OfferId == offerId && (batch == null || c.Batch == batch))
            .OrderBy(c => c.Batch).ThenBy(c => c.Id)
            .ToListAsync();
        var csv = new StringBuilder("code,batch,expires,status,claimed\n");
        foreach (var code in codes)
        {
            var claimed = code.Claims.Where(c => !c.IsRevoked).Select(c => (DateTimeOffset?)c.ClaimedAt).FirstOrDefault();
            var status = code.Status == OfferCodeStatus.Available && code.IsExpired(today) ? "Expired" : code.Status.ToString();
            _ = csv.Append(Csv(code.Code)).Append(',').Append(Csv(code.Batch)).Append(',')
                .Append(code.ExpiresAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                .Append(status).Append(',')
                .Append(claimed?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
        }

        return csv.ToString();
    }

    private static string Csv(string value) =>
        value.IndexOfAny([',', '"', '\n']) < 0 ? value : $"\"{value.Replace("\"", "\"\"")}\"";

    private sealed record CodeFact(string OfferId, string Batch, OfferCodeStatus Status, DateOnly? ExpiresAt,
        DateTimeOffset ImportedAt);

    private Task<List<CodeFact>> CodeFacts(string offerId) =>
        context.OfferCodes.AsNoTracking()
            .Where(c => offerId == null || c.OfferId == offerId)
            .Select(c => new CodeFact(c.OfferId, c.Batch, c.Status, c.ExpiresAt, c.ImportedAt))
            .ToListAsync();

    private OfferCounts Count(IEnumerable<CodeFact> codes)
    {
        var today = Today;
        var list = codes.ToList();
        bool Expired(CodeFact c) => c.ExpiresAt != null && c.ExpiresAt < today;
        return new OfferCounts(
            list.Count,
            list.Count(c => c.Status == OfferCodeStatus.Available),
            list.Count(c => c.Status == OfferCodeStatus.Claimed),
            list.Count(c => c.Status == OfferCodeStatus.Redeemed),
            list.Count(c => c.Status == OfferCodeStatus.Void),
            list.Count(c => c.Status == OfferCodeStatus.Available && Expired(c)),
            list.Count(c => c.Status == OfferCodeStatus.Claimed && Expired(c)));
    }

    #endregion

    private static string Trim(string value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        return value.Length <= max ? value : value[..max];
    }
}

/// <summary>Sends the low-stock email through the admin notification path.</summary>
public class OfferNotifier(m4d.Services.ServiceHealth.ServiceHealthManager serviceHealth) : IOfferNotifier
{
    public Task LowStock(Offer offer, int usable) =>
        serviceHealth.SendNotificationAsync(m4d.Services.ServiceHealth.HealthNotificationKind.ActionNeeded,
            $"{offer.Name}: {usable} {(usable == 1 ? "code" : "codes")} left",
            usable == 0
                ? $"Every code for the offer {offer.Name} ({offer.Id}) has been claimed or has expired. Upload the next batch at /Offers/Upload/{offer.Id}."
                : $"The offer {offer.Name} ({offer.Id}) is down to {usable} unclaimed codes. Upload the next batch at /Offers/Upload/{offer.Id} when it arrives.");
}
