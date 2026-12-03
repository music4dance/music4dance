#nullable disable

using m4d.Services;

using m4dModels;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace m4d.Tests.Services;

[TestClass]
public class OfferServiceTests
{
    private const string OfferId = "danzq-3-month";
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now.UtcDateTime);

    private sealed class FakeNotifier : IOfferNotifier
    {
        public List<int> Calls { get; } = [];

        public Task LowStock(Offer offer, int usable)
        {
            Calls.Add(usable);
            return Task.CompletedTask;
        }
    }

    /// <summary>Runs an action once, just before the first save that adds a claim.</summary>
    private sealed class BeforeFirstClaim(Func<Task> action) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done && eventData.Context.ChangeTracker.Entries<OfferClaim>().Any(e => e.State == EntityState.Added))
            {
                _done = true;
                await action();
            }

            return result;
        }
    }

    private sealed class Harness
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"offers-{Guid.NewGuid()}";

        public Harness(IInterceptor interceptor = null)
        {
            Context = NewContext(interceptor);
            Time = new FakeTimeProvider(Now);
            Service = new OfferService(Context, Time, Notifier, NullLogger<OfferService>.Instance);
        }

        public DanceMusicContext Context { get; }
        public OfferService Service { get; }
        public FakeTimeProvider Time { get; }
        public FakeNotifier Notifier { get; } = new();

        // Another request's context on the same database
        public DanceMusicContext NewContext(IInterceptor interceptor = null)
        {
            var builder = new DbContextOptionsBuilder<DanceMusicContext>().UseInMemoryDatabase(_name, _root);
            if (interceptor != null)
            {
                _ = builder.AddInterceptors(interceptor);
            }

            return new DanceMusicContext(builder.Options);
        }

        public async Task<Offer> AddOffer(Action<Offer> configure = null)
        {
            var offer = new Offer
            {
                Id = OfferId,
                Name = "Three months of DanzQ",
                Status = OfferStatus.Active,
                Eligibility = OfferEligibilityRule.PaidSubscriber,
                CodeSource = OfferCodeSource.Imported,
                Redemption = OfferRedemption.External,
                Created = Now
            };
            configure?.Invoke(offer);
            _ = Context.Offers.Add(offer);
            _ = await Context.SaveChangesAsync();
            return offer;
        }

        public async Task AddCodes(string batch, DateOnly? expires, params string[] codes)
        {
            Context.OfferCodes.AddRange(codes.Select(c => new OfferCode
            {
                OfferId = OfferId,
                Code = c,
                Batch = batch,
                ExpiresAt = expires,
                ImportedAt = Now
            }));
            _ = await Context.SaveChangesAsync();
        }

        public async Task<ApplicationUser> AddUser(string name, SubscriptionLevel level = SubscriptionLevel.Basic,
            int daysLeft = 100, DateTime? started = null)
        {
            var user = new ApplicationUser(name, $"{name}@example.com")
            {
                SubscriptionLevel = level,
                SubscriptionStart = started ?? Now.UtcDateTime.AddDays(-30),
                SubscriptionEnd = level == SubscriptionLevel.None ? null : Now.UtcDateTime.AddDays(daysLeft)
            };
            _ = Context.Users.Add(user);
            _ = await Context.SaveChangesAsync();
            return user;
        }

        public Task<OfferCode> Code(string code) => Context.OfferCodes.AsNoTracking().SingleAsync(c => c.Code == code);

        public Task<OfferCode> Code(System.Linq.Expressions.Expression<Func<OfferCode, bool>> predicate) =>
            Context.OfferCodes.AsNoTracking().SingleAsync(predicate);
    }

    #region Eligibility

    [TestMethod]
    public void IsPaidSubscriber_NeedsBasicOrHigherAndAnUnexpiredSubscription()
    {
        var now = Now.UtcDateTime;
        ApplicationUser User(SubscriptionLevel level, int daysLeft) =>
            new("u") { SubscriptionLevel = level, SubscriptionEnd = now.AddDays(daysLeft) };

        Assert.IsTrue(OfferEligibility.IsPaidSubscriber(User(SubscriptionLevel.Basic, 1), now));
        Assert.IsTrue(OfferEligibility.IsPaidSubscriber(User(SubscriptionLevel.Gold, 1), now));
        Assert.IsFalse(OfferEligibility.IsPaidSubscriber(User(SubscriptionLevel.Trial, 30), now), "trial");
        Assert.IsFalse(OfferEligibility.IsPaidSubscriber(User(SubscriptionLevel.Silver, -1), now), "expired");
        Assert.IsFalse(OfferEligibility.IsPaidSubscriber(new ApplicationUser("u"), now), "never subscribed");
        Assert.IsFalse(OfferEligibility.IsPaidSubscriber(null, now));
    }

    [TestMethod]
    public void IsEligible_AppliesMinLevelAndTheSubscribedWindow()
    {
        var now = Now.UtcDateTime;
        var bronze = new ApplicationUser("b")
        {
            SubscriptionLevel = SubscriptionLevel.Bronze, SubscriptionEnd = now.AddDays(10),
            SubscriptionStart = new DateTime(2026, 12, 10)
        };

        Assert.IsTrue(OfferEligibility.IsEligible(new Offer { MinLevel = SubscriptionLevel.Bronze }, bronze, now));
        Assert.IsFalse(OfferEligibility.IsEligible(new Offer { MinLevel = SubscriptionLevel.Silver }, bronze, now));

        var window = new Offer
        {
            Eligibility = OfferEligibilityRule.SubscribedBetween,
            SubscribedFrom = new DateOnly(2026, 12, 1),
            SubscribedTo = new DateOnly(2026, 12, 31)
        };
        Assert.IsTrue(OfferEligibility.IsEligible(window, bronze, now));
        window.SubscribedFrom = new DateOnly(2026, 12, 11);
        Assert.IsFalse(OfferEligibility.IsEligible(window, bronze, now));

        var free = new ApplicationUser("f");
        Assert.IsTrue(OfferEligibility.IsEligible(new Offer { Eligibility = OfferEligibilityRule.SignedIn }, free, now));
        Assert.IsFalse(OfferEligibility.IsEligible(new Offer { Eligibility = OfferEligibilityRule.PaidSubscriber }, free, now));
    }

    [TestMethod]
    public void Check_AMinimumLevelNeedsACurrentSubscriptionWhateverTheRule()
    {
        var now = Now.UtcDateTime;
        // SubscriptionLevel isn't reset when a subscription lapses
        var lapsedSilver = new ApplicationUser("l")
        {
            SubscriptionLevel = SubscriptionLevel.Silver, SubscriptionEnd = now.AddYears(-2)
        };
        var signedInSilver = new Offer { Eligibility = OfferEligibilityRule.SignedIn, MinLevel = SubscriptionLevel.Silver };

        Assert.AreEqual(OfferIneligibility.NotSubscriber, OfferEligibility.Check(signedInSilver, lapsedSilver, now));
        lapsedSilver.SubscriptionEnd = now.AddDays(1);
        Assert.AreEqual(OfferIneligibility.None, OfferEligibility.Check(signedInSilver, lapsedSilver, now));
        Assert.AreEqual(OfferIneligibility.NotSignedIn, OfferEligibility.Check(signedInSilver, null, now));
    }

    [TestMethod]
    public void Check_SaysWhyAndWhetherSubscribingOrUpgradingWouldHelp()
    {
        var now = Now.UtcDateTime;
        var window = new Offer
        {
            Eligibility = OfferEligibilityRule.SubscribedBetween,
            MinLevel = SubscriptionLevel.Silver,
            SubscribedFrom = new DateOnly(2027, 1, 1),
            SubscribedTo = new DateOnly(2027, 1, 31)
        };
        var longTimeGold = new ApplicationUser("g")
        {
            SubscriptionLevel = SubscriptionLevel.Gold, SubscriptionEnd = now.AddDays(30),
            SubscriptionStart = new DateTime(2020, 5, 1)
        };
        var newBasic = new ApplicationUser("b")
        {
            SubscriptionLevel = SubscriptionLevel.Basic, SubscriptionEnd = now.AddDays(30),
            SubscriptionStart = new DateTime(2027, 1, 10)
        };
        var neverSubscribed = new ApplicationUser("n");

        var outside = OfferEligibility.Check(window, longTimeGold, now);
        Assert.AreEqual(OfferIneligibility.OutsideWindow, outside);
        Assert.IsFalse(OfferEligibility.CanBecomeEligible(window, longTimeGold, outside, now), "upgrading can't help");

        var below = OfferEligibility.Check(window, newBasic, now);
        Assert.AreEqual(OfferIneligibility.BelowLevel, below);
        Assert.IsTrue(OfferEligibility.CanBecomeEligible(window, newBasic, below, now));

        var none = OfferEligibility.Check(window, neverSubscribed, now);
        Assert.AreEqual(OfferIneligibility.NotSubscriber, none);
        Assert.IsTrue(OfferEligibility.CanBecomeEligible(window, neverSubscribed, none, now), "subscribing today is in the window");
        Assert.IsFalse(OfferEligibility.CanBecomeEligible(window, neverSubscribed, none, now.AddMonths(1)), "the window has closed");

        Assert.AreEqual("music4dance Silver subscribers and above who subscribed between January 1, 2027 and January 31, 2027",
            window.AudienceDescription());
        window.SubscribedTo = null;
        Assert.AreEqual("music4dance Silver subscribers and above who subscribed on or after January 1, 2027",
            window.AudienceDescription());
    }

    #endregion

    #region Claiming

    [TestMethod]
    public async Task Claim_GivesACodeAndRecordsTheClaim()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "AAA", "BBB");
        var alice = await h.AddUser("alice");

        var result = await h.Service.Claim(alice, OfferId);

        Assert.AreEqual(ClaimOutcome.Claimed, result.Outcome);
        Assert.AreEqual(alice.Id, result.Claim.UserId);
        Assert.AreEqual(OfferClaim.OncePerUserKey, result.Claim.LimitKey);
        Assert.AreEqual(OfferClaimSource.Profile, result.Claim.Source);
        var code = await h.Context.OfferCodes.AsNoTracking().SingleAsync(c => c.Id == result.Claim.OfferCodeId);
        Assert.AreEqual(OfferCodeStatus.Claimed, code.Status);
        Assert.AreEqual(1, await h.Context.ActivityLog.CountAsync(a => a.Action == "OfferClaim" && a.ApplicationUserId == alice.Id));
        Assert.IsFalse((await h.Context.ActivityLog.SingleAsync()).Details.Contains(code.Code), "the code stays out of the log");
    }

    [TestMethod]
    public async Task Claim_TwiceReturnsTheSameCode()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "AAA", "BBB");
        var alice = await h.AddUser("alice");

        var first = await h.Service.Claim(alice, OfferId);
        var second = await h.Service.Claim(alice, OfferId);

        Assert.AreEqual(ClaimOutcome.AlreadyClaimed, second.Outcome);
        Assert.AreEqual(first.Claim.Id, second.Claim.Id);
        Assert.AreEqual(1, await h.Context.OfferCodes.CountAsync(c => c.Status == OfferCodeStatus.Claimed));
    }

    [TestMethod]
    public async Task Claim_TheLastCodeGoesToOneUserAndTheNextHearsNoneLeft()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "AAA");
        var alice = await h.AddUser("alice");
        var bob = await h.AddUser("bob");

        Assert.AreEqual(ClaimOutcome.Claimed, (await h.Service.Claim(alice, OfferId)).Outcome);
        var result = await h.Service.Claim(bob, OfferId);

        Assert.AreEqual(ClaimOutcome.NoneLeft, result.Outcome);
        Assert.IsNull(result.Claim);
        Assert.AreEqual(1, await h.Context.OfferClaims.CountAsync());
    }

    [TestMethod]
    public async Task Claim_SkipsExpiredCodesAndTakesTheSoonestExpiryFirstAndNeverExpiringLast()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("old", Today.AddDays(-1), "EXPIRED");
        await h.AddCodes("forever", null, "FOREVER");
        await h.AddCodes("late", Today.AddDays(60), "LATE");
        await h.AddCodes("soon", Today, "SOON");

        var codes = new List<string>();
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            var result = await h.Service.Claim(await h.AddUser(name), OfferId);
            codes.Add(result.Claim == null ? null : (await h.Code(c => c.Id == result.Claim.OfferCodeId)).Code);
        }

        CollectionAssert.AreEqual(new[] { "SOON", "LATE", "FOREVER", null }, codes);
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("EXPIRED")).Status);
    }

    [TestMethod]
    public async Task Claim_RefusesWhenNotEligibleOrTheOfferIsntShowing()
    {
        var h = new Harness();
        _ = await h.AddOffer(o => o.EndsAt = Today.AddDays(10));
        await h.AddCodes("launch", null, "AAA");
        var trial = await h.AddUser("trial", SubscriptionLevel.Trial);
        var lapsed = await h.AddUser("lapsed", SubscriptionLevel.Gold, daysLeft: -1);
        var alice = await h.AddUser("alice");

        Assert.AreEqual(ClaimOutcome.NotEligible, (await h.Service.Claim(trial, OfferId)).Outcome);
        Assert.AreEqual(ClaimOutcome.NotEligible, (await h.Service.Claim(lapsed, OfferId)).Outcome);
        Assert.AreEqual(ClaimOutcome.NotAvailable, (await h.Service.Claim(alice, "no-such-offer")).Outcome);

        h.Time.Advance(TimeSpan.FromDays(11));
        Assert.AreEqual(ClaimOutcome.NotAvailable, (await h.Service.Claim(alice, OfferId)).Outcome, "past EndsAt");

        var offer = await h.Context.Offers.SingleAsync();
        offer.EndsAt = null;
        offer.Status = OfferStatus.Paused;
        _ = await h.Context.SaveChangesAsync();
        Assert.AreEqual(ClaimOutcome.NotAvailable, (await h.Service.Claim(alice, OfferId)).Outcome, "paused");

        Assert.AreEqual(0, await h.Context.OfferClaims.CountAsync());
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("AAA")).Status);
    }

    [TestMethod]
    public async Task Claim_WhenSomeoneTakesThePickedCodeFirst_TakesTheNextOne()
    {
        Harness h = null;
        h = new Harness(new BeforeFirstClaim(async () =>
        {
            // Another request claims SOON between this request's pick and its save. On SQL Server
            // the Status concurrency token then fails this save and rolls back the claim insert
            // with it; the in-memory provider isn't transactional, so throw before it writes.
            await using var other = h.NewContext();
            var code = await other.OfferCodes.SingleAsync(c => c.Code == "SOON");
            code.Status = OfferCodeStatus.Claimed;
            _ = await other.SaveChangesAsync();
            throw new DbUpdateConcurrencyException("The database operation was expected to affect 1 row(s)");
        }));
        _ = await h.AddOffer();
        await h.AddCodes("a", Today.AddDays(1), "SOON");
        await h.AddCodes("b", Today.AddDays(30), "LATER");
        var alice = await h.AddUser("alice");

        var result = await h.Service.Claim(alice, OfferId);

        Assert.AreEqual(ClaimOutcome.Claimed, result.Outcome);
        Assert.AreEqual((await h.Code("LATER")).Id, result.Claim.OfferCodeId);
        Assert.AreEqual(1, await h.NewContext().OfferClaims.CountAsync());
        Assert.AreEqual(1, await h.NewContext().ActivityLog.CountAsync(), "the failed attempt logged nothing");
    }

    [TestMethod]
    public void CodeStatus_IsAConcurrencyToken()
    {
        // What makes "take this code if it's still Available" one conditional UPDATE
        using var context = new Harness().Context;
        var status = context.Model.FindEntityType(typeof(OfferCode))!.FindProperty(nameof(OfferCode.Status))!;
        Assert.IsTrue(status.IsConcurrencyToken);
    }

    [TestMethod]
    public async Task Claim_WhenTheSameUserClaimsAtTheSameMoment_ReturnsThatClaim()
    {
        Harness h = null;
        h = new Harness(new BeforeFirstClaim(async () =>
        {
            // A second tab's request saves its claim first; SQL Server's unique claim index then
            // rejects this one
            await using var other = h.NewContext();
            var code = await other.OfferCodes.SingleAsync(c => c.Code == "OTHER");
            code.Status = OfferCodeStatus.Claimed;
            var user = await other.Users.SingleAsync();
            _ = other.OfferClaims.Add(new OfferClaim
            {
                OfferId = OfferId, OfferCodeId = code.Id, UserId = user.Id, ClaimedAt = Now
            });
            _ = await other.SaveChangesAsync();
            throw new DbUpdateException("Cannot insert duplicate key row in object 'dbo.OfferClaims'");
        }));
        _ = await h.AddOffer();
        await h.AddCodes("a", Today.AddDays(1), "MINE");
        await h.AddCodes("b", Today.AddDays(30), "OTHER");
        var alice = await h.AddUser("alice");

        var result = await h.Service.Claim(alice, OfferId);

        Assert.AreEqual(ClaimOutcome.AlreadyClaimed, result.Outcome);
        Assert.AreEqual((await h.Code("OTHER")).Id, result.Claim.OfferCodeId);
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("MINE")).Status, "the failed save took nothing");
    }

    [TestMethod]
    public async Task Claim_OncePerBatch_WhenTheSameUserClaimsAtTheSameMoment_DoesntTakeASecondBatch()
    {
        Harness h = null;
        h = new Harness(new BeforeFirstClaim(async () =>
        {
            // A second tab's request claims from batch a first; the unique index rejects this one
            await using var other = h.NewContext();
            var code = await other.OfferCodes.SingleAsync(c => c.Code == "A2");
            code.Status = OfferCodeStatus.Claimed;
            var user = await other.Users.SingleAsync();
            _ = other.OfferClaims.Add(new OfferClaim
            {
                OfferId = OfferId, OfferCodeId = code.Id, UserId = user.Id, LimitKey = "a", ClaimedAt = Now
            });
            _ = await other.SaveChangesAsync();
            throw new DbUpdateException("Cannot insert duplicate key row in object 'dbo.OfferClaims'");
        }));
        _ = await h.AddOffer(o => o.ClaimLimit = OfferClaimLimit.OncePerUserPerBatch);
        await h.AddCodes("a", Today.AddDays(1), "A1", "A2");
        await h.AddCodes("b", Today.AddDays(30), "B1");
        var alice = await h.AddUser("alice");

        var result = await h.Service.Claim(alice, OfferId);

        Assert.AreEqual(ClaimOutcome.AlreadyClaimed, result.Outcome);
        Assert.AreEqual((await h.Code("A2")).Id, result.Claim.OfferCodeId);
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("B1")).Status, "batch b is still there for later");
    }

    [TestMethod]
    public async Task Claim_OncePerBatch_GivesOneCodeFromEachBatch()
    {
        var h = new Harness();
        _ = await h.AddOffer(o => o.ClaimLimit = OfferClaimLimit.OncePerUserPerBatch);
        await h.AddCodes("2026-Q4", Today.AddDays(5), "Q4-1", "Q4-2");
        await h.AddCodes("2027-Q1", Today.AddDays(90), "Q1-1");
        var alice = await h.AddUser("alice");

        var first = await h.Service.Claim(alice, OfferId);
        var second = await h.Service.Claim(alice, OfferId);
        var third = await h.Service.Claim(alice, OfferId);

        Assert.AreEqual("2026-Q4", first.Claim.LimitKey);
        Assert.AreEqual("2027-Q1", second.Claim.LimitKey);
        Assert.AreEqual(ClaimOutcome.NoneLeft, third.Outcome);
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("Q4-2")).Status);
    }

    [TestMethod]
    public async Task Claim_EmailsTheAdminsAtTheLowStockThresholdAndAtZero()
    {
        var h = new Harness();
        _ = await h.AddOffer(o => o.LowStockThreshold = 2);
        await h.AddCodes("launch", null, "A", "B", "C", "D");

        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            _ = await h.Service.Claim(await h.AddUser(name), OfferId);
        }

        CollectionAssert.AreEqual(new[] { 2, 0 }, h.Notifier.Calls);
    }

    [TestMethod]
    public async Task Claim_EmailsTheAdminsWhenExpiryTakesTheStockPastTheThreshold_AndAgainAfterARestock()
    {
        var h = new Harness();
        _ = await h.AddOffer(o => o.LowStockThreshold = 2);
        await h.AddCodes("forever", null, "A", "B");
        await h.AddCodes("soon", Today.AddDays(1), "C", "D", "E");

        _ = await h.Service.Claim(await h.AddUser("a"), OfferId);
        Assert.AreEqual(0, h.Notifier.Calls.Count, "four left");

        // The other two soon codes expire: the next claim leaves 1, never having landed on 2
        h.Time.Advance(TimeSpan.FromDays(2));
        _ = await h.Service.Claim(await h.AddUser("b"), OfferId);
        _ = await h.Service.Claim(await h.AddUser("c"), OfferId);
        CollectionAssert.AreEqual(new[] { 1, 0 }, h.Notifier.Calls);

        _ = await h.Service.Upload(OfferId, "F\nG\nH", "restock", null, "admin");
        _ = await h.Service.Claim(await h.AddUser("d"), OfferId);
        _ = await h.Service.Claim(await h.AddUser("e"), OfferId);
        CollectionAssert.AreEqual(new[] { 1, 0, 2 }, h.Notifier.Calls, "a restock arms the email again, once");
    }

    #endregion

    #region What the user sees

    [TestMethod]
    public async Task OffersForUser_ShowsEachState()
    {
        var h = new Harness();
        _ = await h.AddOffer(o => o.ShowTeaser = true);
        await h.AddCodes("launch", Today.AddDays(3), "AAA");
        var alice = await h.AddUser("alice");
        var bob = await h.AddUser("bob");
        var free = await h.AddUser("free", SubscriptionLevel.None);

        var before = (await h.Service.OffersForUser(alice)).Single();
        Assert.IsTrue(before.CanClaim);

        _ = await h.Service.Claim(alice, OfferId);
        var claimed = (await h.Service.OffersForUser(alice)).Single();
        Assert.IsFalse(claimed.CanClaim);
        Assert.AreEqual("AAA", claimed.Claims.Single().Code);
        Assert.IsFalse(claimed.Claims.Single().Expired);

        var none = (await h.Service.OffersForUser(bob)).Single();
        Assert.IsTrue(none.NoneLeft);

        var teaser = (await h.Service.OffersForUser(free)).Single();
        Assert.IsTrue(teaser.IsTeaser);

        h.Time.Advance(TimeSpan.FromDays(4));
        Assert.IsTrue((await h.Service.OffersForUser(alice)).Single().Claims.Single().Expired);
    }

    [TestMethod]
    public async Task MinLevel_LimitsClaimsAndTheEligibleListAndTeasesLowerLevels()
    {
        var h = new Harness();
        _ = await h.AddOffer(o =>
        {
            o.MinLevel = SubscriptionLevel.Silver;
            o.ShowTeaser = true;
        });
        await h.AddCodes("launch", null, "A", "B");
        var basic = await h.AddUser("basic");
        var silver = await h.AddUser("silver", SubscriptionLevel.Silver);
        var gold = await h.AddUser("gold", SubscriptionLevel.Gold);

        Assert.AreEqual(ClaimOutcome.NotEligible, (await h.Service.Claim(basic, OfferId)).Outcome);
        CollectionAssert.AreEqual(new[] { "gold", "silver" },
            (await h.Service.EligibleUnclaimed(OfferId)).Select(u => u.UserName).ToList());
        Assert.AreEqual(ClaimOutcome.Claimed, (await h.Service.Claim(silver, OfferId)).Outcome);
        Assert.AreEqual(ClaimOutcome.Claimed, (await h.Service.Claim(gold, OfferId)).Outcome);

        var teaser = (await h.Service.OffersForUser(basic)).Single();
        Assert.IsTrue(teaser.IsTeaser);
        Assert.AreEqual(OfferIneligibility.BelowLevel, teaser.Reason, "a Basic subscriber is asked to upgrade, not to subscribe");
        Assert.AreEqual("music4dance Silver subscribers and above", teaser.Offer.AudienceDescription());
        Assert.AreEqual("music4dance premium subscribers", new Offer().AudienceDescription());
        Assert.AreEqual("music4dance Gold subscribers", new Offer { MinLevel = SubscriptionLevel.Gold }.AudienceDescription());
    }

    [TestMethod]
    public async Task OffersForUser_TeasesOnlyPeopleWhoCouldStillQualify()
    {
        var h = new Harness();
        _ = await h.AddOffer(o =>
        {
            o.Eligibility = OfferEligibilityRule.SubscribedBetween;
            o.SubscribedFrom = Today.AddDays(-7);
            o.ShowTeaser = true;
        });
        await h.AddCodes("launch", null, "A");
        var longTime = await h.AddUser("longtime", SubscriptionLevel.Gold, started: Now.UtcDateTime.AddYears(-3));
        var newcomer = await h.AddUser("newcomer", started: Now.UtcDateTime.AddDays(-1));
        var free = new ApplicationUser("free", "free@example.com");
        _ = h.Context.Users.Add(free);
        _ = await h.Context.SaveChangesAsync();

        Assert.AreEqual(0, (await h.Service.OffersForUser(longTime)).Count, "subscribing again can't move their start date");
        Assert.IsTrue((await h.Service.OffersForUser(newcomer)).Single().CanClaim);
        var teaser = (await h.Service.OffersForUser(free)).Single();
        Assert.IsTrue(teaser.IsTeaser);
        Assert.AreEqual(OfferIneligibility.NotSubscriber, teaser.Reason);
    }

    [TestMethod]
    public async Task OffersForUser_HidesOffersFromNonSubscribersWithoutATeaser()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "AAA");
        var free = await h.AddUser("free", SubscriptionLevel.None);

        Assert.AreEqual(0, (await h.Service.OffersForUser(free)).Count);
        Assert.AreEqual(0, (await h.Service.OffersForUser(null)).Count);
    }

    [TestMethod]
    public async Task OffersForUser_KeepsAClaimAfterTheSubscriptionLapses()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "AAA");
        var alice = await h.AddUser("alice", daysLeft: 5);
        _ = await h.Service.Claim(alice, OfferId);

        h.Time.Advance(TimeSpan.FromDays(10));
        var offer = (await h.Service.OffersForUser(alice)).Single();

        Assert.IsFalse(offer.Eligible);
        Assert.AreEqual("AAA", offer.Claims.Single().Code);
    }

    [TestMethod]
    public async Task RedeemLink_SubstitutesTheEscapedCode()
    {
        var offer = new Offer { RedeemUrl = "https://apps.apple.com/redeem?ctx=offercodes&id=123&code={code}" };
        Assert.AreEqual("https://apps.apple.com/redeem?ctx=offercodes&id=123&code=A%2BB", offer.RedeemLink("A+B"));
        Assert.IsNull(new Offer().RedeemLink("A"));
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task MarkViewed_CountsViews()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "AAA");
        var alice = await h.AddUser("alice");
        var claim = (await h.Service.Claim(alice, OfferId)).Claim;

        await h.Service.MarkViewed([claim.Id]);
        await h.Service.MarkViewed([claim.Id]);

        var saved = await h.NewContext().OfferClaims.SingleAsync();
        Assert.AreEqual(2, saved.ViewCount);
        Assert.AreEqual(Now, saved.LastViewedAt);
    }

    #endregion

    #region Admin

    [TestMethod]
    public async Task PreviewUpload_SortsLinesIntoAddedDuplicateInvalidAndBlank()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "OLD");

        var preview = await h.Service.PreviewUpload(OfferId,
            "code,expires\r\nNEW1\n\nNEW2,2027-03-31\nOLD\nNEW1\nNEW3,not-a-date\nhas space\nold\nnew2\n",
            Today.AddDays(30));

        CollectionAssert.AreEqual(new[] { "NEW1", "NEW2" }, preview.Added.Select(l => l.Code).ToList());
        Assert.AreEqual(Today.AddDays(30), preview.Added[0].ExpiresAt);
        Assert.AreEqual(new DateOnly(2027, 3, 31), preview.Added[1].ExpiresAt);
        CollectionAssert.AreEqual(new[] { "OLD", "NEW1", "old", "new2" }, preview.Duplicates.Select(l => l.Code).ToList(),
            "the database's unique index ignores case");
        Assert.AreEqual(2, preview.Invalid.Count);
        Assert.AreEqual(2, preview.Blank);
        Assert.AreEqual(1, await h.Context.OfferCodes.CountAsync(), "a preview saves nothing");
    }

    [TestMethod]
    public async Task Upload_AddsTheNewCodesToTheBatch()
    {
        var h = new Harness();
        _ = await h.AddOffer();

        var result = await h.Service.Upload(OfferId, "A\nB\nA", " 2027-Q1 ", null, "admin");

        Assert.AreEqual(2, result.Added.Count);
        var codes = await h.Context.OfferCodes.AsNoTracking().ToListAsync();
        Assert.IsTrue(codes.All(c => c.Batch == "2027-Q1" && c.Status == OfferCodeStatus.Available
            && c.ExpiresAt == null && c.ImportedBy == "admin"));
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() => h.Service.Upload(OfferId, "C", " ", null, "admin"));
    }

    [TestMethod]
    public async Task RetireBatch_VoidsOnlyTheBatchsAvailableCodes()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("old", null, "OLD1", "OLD2");
        await h.AddCodes("new", null, "NEW1");
        var claim = (await h.Service.Claim(await h.AddUser("alice"), OfferId)).Claim;

        var retired = await h.Service.RetireBatch(OfferId, "old");

        Assert.AreEqual(1, retired);
        Assert.AreEqual(OfferCodeStatus.Claimed, (await h.Code(c => c.Id == claim.OfferCodeId)).Status);
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("NEW1")).Status);
        Assert.AreEqual(1, await h.Context.OfferCodes.CountAsync(c => c.Status == OfferCodeStatus.Void));
    }

    [TestMethod]
    public async Task SetBatchExpiry_ChangesEveryCodeInTheBatch()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("q1", null, "A", "B");
        await h.AddCodes("q2", null, "C");

        Assert.AreEqual(2, await h.Service.SetBatchExpiry(OfferId, "q1", Today.AddDays(-1)));

        var batches = await h.Service.Batches(OfferId);
        Assert.AreEqual(2, batches.Single(b => b.Batch == "q1").Counts.ExpiredUnclaimed);
        Assert.AreEqual(0, batches.Single(b => b.Batch == "q1").Counts.Usable);
        Assert.AreEqual(1, batches.Single(b => b.Batch == "q2").Counts.Usable);
        Assert.IsTrue(batches.Single(b => b.Batch == "q2").SomeNeverExpire);
    }

    [TestMethod]
    public async Task RevokeClaim_ReturnsAnUnseenCodeAndVoidsASeenOne_AndTheUserCanClaimAgain()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", Today.AddDays(1), "FIRST");
        await h.AddCodes("launch", Today.AddDays(2), "SECOND");
        await h.AddCodes("launch", Today.AddDays(3), "THIRD");
        var alice = await h.AddUser("alice");

        var unseen = (await h.Service.Claim(alice, OfferId)).Claim;
        _ = await h.Service.RevokeClaim(unseen.Id, "admin", "wrong account");
        Assert.AreEqual(OfferCodeStatus.Available, (await h.Code("FIRST")).Status);
        var revoked = await h.Context.ActivityLog.AsNoTracking().SingleAsync(a => a.Action == "OfferRevoke");
        Assert.AreEqual(alice.Id, revoked.ApplicationUserId);
        StringAssert.Contains(revoked.Details, "\"revokedBy\":\"admin\"");
        Assert.IsFalse(revoked.Details.Contains("FIRST"), "the code stays out of the log");

        var seen = (await h.Service.Claim(alice, OfferId)).Claim;
        Assert.AreEqual((await h.Code("FIRST")).Id, seen.OfferCodeId);
        await h.Service.MarkViewed([seen.Id]);
        _ = await h.Service.RevokeClaim(seen.Id, "admin", null);
        Assert.AreEqual(OfferCodeStatus.Void, (await h.Code("FIRST")).Status);

        var again = await h.Service.Claim(alice, OfferId);
        Assert.AreEqual(ClaimOutcome.Claimed, again.Outcome);
        Assert.AreEqual((await h.Code("SECOND")).Id, again.Claim.OfferCodeId);
        Assert.AreEqual(1, (await h.Service.OffersForUser(alice)).Single().Claims.Count, "revoked claims are hidden");
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() => h.Service.RevokeClaim(seen.Id, "admin", null));
    }

    [TestMethod]
    public async Task Give_GivesAnyoneACodeEvenWhenTheyHaveOne()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "A", "B", "C");
        var alice = await h.AddUser("alice");
        var free = await h.AddUser("free", SubscriptionLevel.None);

        _ = await h.Service.Claim(alice, OfferId);
        var extra = await h.Service.Give(OfferId, alice, "admin", "first one expired");
        var gift = await h.Service.Give(OfferId, free, "admin", null);

        Assert.AreEqual(ClaimOutcome.Claimed, extra.Outcome);
        Assert.AreEqual(OfferClaimSource.Admin, extra.Claim.Source);
        StringAssert.StartsWith(extra.Claim.LimitKey, "admin-");
        StringAssert.Contains(extra.Claim.Note, "first one expired");
        Assert.AreEqual(ClaimOutcome.Claimed, gift.Outcome);
        Assert.AreEqual(OfferClaim.OncePerUserKey, gift.Claim.LimitKey);
        Assert.AreEqual(2, (await h.Service.OffersForUser(alice)).Single().Claims.Count);
        Assert.AreEqual(2, await h.Context.ActivityLog.CountAsync(a => a.Action == "OfferClaim" && a.Details.Contains("\"givenBy\":\"admin\"")));
    }

    [TestMethod]
    public async Task VoidCode_OnlyVoidsAnAvailableCode()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "A", "B");
        var claim = (await h.Service.Claim(await h.AddUser("alice"), OfferId)).Claim;
        var other = await h.Context.OfferCodes.AsNoTracking().SingleAsync(c => c.Id != claim.OfferCodeId);

        await h.Service.VoidCode(other.Id);

        Assert.AreEqual(OfferCodeStatus.Void, (await h.Code(c => c.Id == other.Id)).Status);
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() => h.Service.VoidCode(claim.OfferCodeId!.Value));
    }

    [TestMethod]
    public async Task SaveOffer_ValidatesAndKeepsTheStage1CodeSettings()
    {
        var h = new Harness();
        var offer = await h.Service.SaveOffer(new Offer
        {
            Id = " DanzQ-3-Month ",
            Name = "Three months of DanzQ",
            RedeemUrl = "https://apps.apple.com/redeem?ctx=offercodes&id=1&code={code}",
            MinLevel = SubscriptionLevel.None,
            Status = OfferStatus.Active
        }, create: true, "admin");

        Assert.AreEqual(OfferId, offer.Id);
        Assert.AreEqual(OfferCodeSource.Imported, offer.CodeSource);
        Assert.IsNull(offer.MinLevel);
        Assert.AreEqual("admin", offer.CreatedBy);

        _ = await Assert.ThrowsExactlyAsync<OfferException>(() =>
            h.Service.SaveOffer(new Offer { Id = OfferId, Name = "Again" }, create: true, "admin"));
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() =>
            h.Service.SaveOffer(new Offer { Id = "x", Name = "Bad link", RedeemUrl = "javascript:alert(1)" }, create: true, "admin"));
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() =>
            h.Service.SaveOffer(new Offer { Id = "bad id!", Name = "Bad id" }, create: true, "admin"));
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() =>
            h.Service.SaveOffer(new Offer
            {
                Id = "window", Name = "No window", Eligibility = OfferEligibilityRule.SubscribedBetween
            }, create: true, "admin"));
        _ = await Assert.ThrowsExactlyAsync<OfferException>(() =>
            h.Service.SaveOffer(new Offer
            {
                Id = "window", Name = "Backwards window", Eligibility = OfferEligibilityRule.SubscribedBetween,
                SubscribedFrom = new DateOnly(2027, 1, 31), SubscribedTo = new DateOnly(2026, 12, 1)
            }, create: true, "admin"));
    }

    [TestMethod]
    public async Task EligibleUnclaimed_ListsPaidSubscribersWithoutAClaim()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "A");
        var alice = await h.AddUser("alice");
        _ = await h.AddUser("bob");
        _ = await h.AddUser("trial", SubscriptionLevel.Trial);
        _ = await h.AddUser("lapsed", daysLeft: -1);
        _ = await h.Service.Claim(alice, OfferId);

        var users = await h.Service.EligibleUnclaimed(OfferId);

        CollectionAssert.AreEqual(new[] { "bob" }, users.Select(u => u.UserName).ToList());
    }

    [TestMethod]
    public async Task ExportBatch_ListsCodesWithoutWhoClaimedThem()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("q1", Today.AddDays(-1), "OLD");
        await h.AddCodes("q2", null, "NEW");
        _ = await h.Service.Claim(await h.AddUser("alice"), OfferId);

        var csv = await h.Service.ExportBatch(OfferId, null);

        Assert.AreEqual(
            "code,batch,expires,status,claimed\nOLD,q1,2027-01-14,Expired,\nNEW,q2,,Claimed,2027-01-15\n", csv);
        Assert.IsFalse(csv.Contains("alice"));
    }

    #endregion

    #region Account lifecycle

    [TestMethod]
    public async Task MoveOfferClaims_MovesClaimsAndKeepsBothWhenTheyCollide()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "A", "B");
        var keep = await h.AddUser("keep");
        var merge = await h.AddUser("merge");
        _ = await h.Service.Claim(keep, OfferId);
        var moved = (await h.Service.Claim(merge, OfferId)).Claim;

        await h.Context.MoveOfferClaims(keep.Id, merge.Id);
        _ = await h.Context.SaveChangesAsync();

        var claims = await h.Context.OfferClaims.AsNoTracking().OrderBy(c => c.Id).ToListAsync();
        Assert.IsTrue(claims.All(c => c.UserId == keep.Id));
        Assert.AreEqual(OfferClaim.OncePerUserKey, claims[0].LimitKey);
        Assert.AreEqual($"merged-{moved.Id}", claims[1].LimitKey);
    }

    [TestMethod]
    public async Task DeletingAUser_KeepsTheClaimAndTheCodeUsed()
    {
        var h = new Harness();
        _ = await h.AddOffer();
        await h.AddCodes("launch", null, "A");
        var alice = await h.AddUser("alice");
        var claim = (await h.Service.Claim(alice, OfferId)).Claim;

        _ = h.Context.Users.Remove(alice);
        _ = await h.Context.SaveChangesAsync();

        var saved = await h.NewContext().OfferClaims.SingleAsync();
        Assert.AreEqual(claim.Id, saved.Id);
        Assert.IsNull(saved.UserId);
        Assert.AreEqual(OfferCodeStatus.Claimed, (await h.Code("A")).Status);
    }

    #endregion
}
