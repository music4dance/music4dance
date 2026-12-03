# Offers and Codes: Partner Codes, Gift Subscriptions, Promo Codes and Perks

**Type:** Plan
**Status:** Partially implemented. Stage 1 (partner codes for subscribers, the DanzQ codes) is
built and described in [users-admin/offers-and-codes](../users-admin/offers-and-codes.md); stages
2 and 3 below are proposed.
**Last verified:** 2026-12-03
**Code (today):** `m4dModels/Offer.cs`, `m4d/Services/OfferService.cs` (stage 1),
`m4dModels/ApplicationUser.cs` (`SubscriptionLevel`, `SubscriptionEnd`),
`m4d/Controllers/PaymentController.cs` (`Success` credits a purchase),
`m4d/Utilities/GlobalState.cs` (`MarketingInfo.Product`, the one existing "perk"),
`m4d/Views/Payment/Success.cshtml`, `m4d/Areas/Identity/Pages/Account/Manage/` (the profile
pages), `m4dModels/PartnerClient.cs`, `m4dModels/DanceMusicService.cs` (`MergeUsers`),
`m4d/Controllers/ApplicationUsersController.cs` (`DeleteConfirmed`)

**Context:** DanzQ, the first partner on the partner API, is going live. Under the agreement, the
partner gives music4dance 25 one-time codes for three months of DanzQ at launch, and 25 more each
quarter, for cross-marketing. Today the only way to hand these out is by email, one at a time.
This plan covers the DanzQ case, which is needed now, and a general design that also covers
the things likely to come later:

1. **Partner codes (now).** A premium subscriber opens their profile, asks for a DanzQ code, and
   sees one if any are left. The code is then theirs, recorded against their account, and they
   can come back and see it again. Codes that expire are tracked.
2. **Other partner deals.** The same thing with another partner's codes, terms and instructions.
3. **Gift subscriptions.** Someone buys a music4dance subscription for someone else, with or
   without an account of their own. A buyer who has an account might get an extra month.
4. **music4dance offer codes.** Unique codes that music4dance issues and someone redeems on
   music4dance to get premium time, much like App Store offer codes. This is the lowest
   priority.
5. **Other perks.** For example, the book download link (a URL and a password) that new
   subscribers got for a limited time, which today is hard-coded in `Configuration:Marketing`.

---

## Summary

- **One model for all five:** an **Offer** (what's given, to whom, when), an optional pool of
  **OfferCodes** (the inventory), and an **OfferClaim** for each time someone receives one. The
  five scenarios differ along three independent settings on the Offer: where the code comes from,
  where it's redeemed, and what redeeming it does. They don't need five code paths.
- **Build in three stages.** The first stage covers only what DanzQ needs: imported codes,
  redeemed at the partner, for paid subscribers, claimed from the profile, with an admin page to
  upload codes and see who has which. It's about one PR. Everything else adds to it without
  changing the schema.
- **Two things must come before any code that grants music4dance premium** (gifts and
  music4dance offer codes): one shared way to grant premium time, with a record of every grant,
  and a Stripe webhook so a paid gift is never lost when the buyer's browser doesn't come back.
  Both are already in the [payments-and-premium](../users-admin/payments-and-premium.md) future
  improvements, for their own reasons.
- **Discounts are a separate case.** A code that takes money off a purchase, rather than giving
  free time, is best done with Stripe promotion codes, tracked as an Offer but redeemed by Stripe.

---

## The three axes

Every scenario is one combination of three settings:

| Axis | Values | Meaning |
| --- | --- | --- |
| **Code source** | `None`, `Shared`, `Imported`, `Generated` | No code at all (a link is the whole perk); one value every claimant sees (the book password); a pool uploaded from a partner (DanzQ); codes music4dance creates (gifts, offer codes). |
| **Redeemed at** | `External`, `Music4dance`, `Stripe` | Someone else honors it (DanzQ, App Store, the book site); music4dance's own `/redeem` page; Stripe Checkout (discounts). |
| **Effect** | `None`, `GrantPremium(months, level)` | What music4dance does when the code is redeemed here. `None` for anything redeemed elsewhere. |

| Scenario | Code source | Redeemed at | Effect | Who claims, how |
| --- | --- | --- | --- | --- |
| DanzQ codes (now) | `Imported` | `External` | `None` | Paid subscriber, from the profile |
| Another partner's codes | `Imported` | `External` | `None` | Whoever the Offer's eligibility allows |
| Book download for new subscribers | `Shared` (or `None` with a link) | `External` | `None` | Subscribers who started in a date window; shown on the payment success page and the profile |
| Gift subscription | `Generated` (one per purchase) | `Music4dance` | `GrantPremium(12, Basic+)` | The buyer receives it by purchase; the recipient redeems it |
| Buyer's bonus month on a gift | `None` | n/a | `GrantPremium(1)` applied at purchase | Automatic, no code |
| music4dance offer codes | `Generated` (a batch) | `Music4dance` | `GrantPremium(n, level)` | Admin exports the batch and hands it out; anyone redeems |
| Codes for a partner's users (a reciprocal deal) | `Generated` (a batch) | `Music4dance` | `GrantPremium(n)` | Exported to the partner as a CSV |
| Percentage-off promotion | `Generated` in Stripe | `Stripe` | n/a (the discount is the effect) | Entered at Stripe Checkout |

---

## Options considered

### Option A: a DanzQ-only table

A `PartnerCode` table (`Code`, `PartnerClientId`, `UserId`, `AllocatedAt`, `ExpiresAt`) and a
profile button. It's the fastest to build, maybe a day less than Option B. But every later
scenario would need its own table and pages, and the book perk would stay in configuration.
**Not recommended.** The difference in effort is small and the rework later isn't.

### Option B: Offer, OfferCode, OfferClaim (recommended)

Three tables, described in [Data model](../users-admin/offers-and-codes.md#data-model). The DanzQ slice uses a subset of each.
Later scenarios add values to existing enums and add pages; the schema stays the same.

### Option C: a full entitlement ledger

Model every right a user has (premium time from purchases, gifts, admin grants and codes;
partner codes; perks) as rows in one append-only ledger, and compute `SubscriptionEnd` from it.
It's the cleanest model in principle, but it changes how premium works today, and the
`ApplicationUser` fields, the nightly expiry job and every gate in
[payments-and-premium](../users-admin/payments-and-premium.md) would move onto it. That's far
more than DanzQ needs. **Take only the part that matters:** a `SubscriptionGrant` record of each
change to premium time, written next to the existing fields (stage 2), without replacing them.

---

## Stage 1 (built)

The data model, claiming, the account Offers page, the admin pages, carry-over and expiry, and
account lifecycle handling are built as described in
[users-admin/offers-and-codes](../users-admin/offers-and-codes.md). Where the build differs from
what this plan proposed:

- **Concurrency token.** `OfferCode.Status` is the concurrency token, instead of a separate
  `RowVersion` column. The claim's update becomes `WHERE Status = Available`, which is exactly the
  condition that matters, and the in-memory test provider honors it too.
- **Field name.** The offer's "redeemed at" axis is `Offer.Redemption` (enum `OfferRedemption`),
  so it doesn't read like `OfferCode.RedeemedAt`, a date. The eligibility enum is
  `OfferEligibilityRule`; `OfferEligibility` is the static helper.
- **Plain text.** Description and instructions are plain text with line breaks kept, not
  Markdown; nothing else on the site renders Markdown on the server.
- **Admin codes list.** A Razor table on the offer's details page, not a Vue list page. At 25
  codes a quarter it stays small.
- **Revoke frees the limit.** A revoked claim is re-keyed `revoked-<id>`, so the user can claim
  again; an admin who doesn't want that voids the code instead.
- **Telling subscribers.** The details page lists the paid subscribers who qualify and haven't
  claimed, with their emails ready for a BCC line. The menu banner and the Contribute page
  teaser aren't built.
- **Activity log always on for offers.** Claims (including an admin's gift) and revocations write
  their activity-log row in the same save as the change, whatever the `ActivityLogging` flag
  says. The row carries the code's id, not the claim id (the claim has no id until the save).
- **Low-stock state.** `Offer.LowStockEmailed` was added so the email fires when the count is at
  or below the threshold, once per low point, instead of only when it lands exactly on it.

Stage 1 defined every enum value the later stages need (`Shared`, `Generated`, `Music4dance`,
`Stripe`, `GrantPremium`, the `Purchase` and `PurchaseSuccess` claim sources), and the fields
for them (`SharedCode`, `SharedLink`, `GrantMonths`, `GrantLevel`, `OfferCode.RedeemedAt`,
`RedeemedByUserId`, `PurchaseSessionId`, `OfferClaim.Email`, `UserMarkedUsed`), so the stages
below add behavior and pages without a schema change. Today `OfferService.IsHandled` shows users
only `Imported` + `External` offers, and the admin form doesn't offer the other code sources.

---

## Later scenarios

### Other partners (works today)

A second partner is a new `Offer` row and an upload, with no code change, as long as their codes
also work at their end. `PartnerClientId` links the offer to their API record, if they have one.
A partner without an API record leaves it null.

### Perks: the book download and the like (stage 2, small)

The current mechanism is `Configuration:Marketing:Product` (`Name`, `Link`, `Password`), shown on
`Payment/Success.cshtml` to anyone who finishes a purchase while the marketing window is open.
As an Offer it's `CodeSource = Shared`, `Eligibility = SubscribedBetween`, `ClaimLimit =
OncePerUser`, with the link and password on the offer. That gains three things over today:

- People who subscribed in the window can find the link again on their Offers page, instead of
  only on the success page they saw once.
- There's a record of who saw it (the claim), which helps if the author asks how many copies went
  out.
- No configuration change and restart to start or end one.

Keep the banner and notice in `Configuration:Marketing`. Only the `Product` part moves.

### Granting premium, and a record of grants (stage 2, required before stage 3)

`PaymentController.Success` currently does the premium arithmetic in place: start from the later
of now and `SubscriptionEnd`, add a year, set the level, add the `premium` role, refresh the
sign-in cookie. Gifts, offer codes, a buyer's bonus month and admin grants all need the same
steps. Move them into one service:

```csharp
// Extends SubscriptionEnd from max(now, SubscriptionEnd), never lowers SubscriptionLevel,
// adds PremiumRole, and records a SubscriptionGrant row.
Task<SubscriptionGrant> GrantPremiumAsync(ApplicationUser user, int months,
    SubscriptionLevel level, GrantSource source, string reference);
```

`SubscriptionGrant` (`UserId`, `Months`, `Level`, `Source` = `Purchase` / `Gift` / `OfferCode` /
`Bonus` / `Admin`, `Reference` = Stripe session or code id, `Granted`, `NewEnd`) answers
"why does this account have premium until next August?". Nothing answers that today. It's the
useful part of Option C, without changing what the gates read.

Open choice: should a gift or code **raise the level** of someone below it? A Basic gift
shouldn't lower a Gold subscriber, but should a Gold gift raise a Basic subscriber? The
signature above says never lower; whether to raise is a decision to make, and Gift purchases
could simply be Basic (or one gift tier).

### Stripe webhook (stage 2, required before gifts)

Premium today is granted when the browser comes back to `/payment/success`. For a purchase, a
lost return is an annoyance the subscriber notices and emails about. For a gift, it means a paid
code nobody ever receives, and a buyer who may not notice for weeks. Add
`checkout.session.completed` handling that runs the same claim-and-credit as `Success` (the
`CheckoutSessions` claim already makes it safe to run twice), before selling gifts.

### Gift subscriptions (stage 3)

- **Buying.** The Contribute page gets "Give a subscription" with a tier and an optional
  recipient email and message. Checkout metadata `kind = Gift`. Unlike `Purchase`, a gift may be
  bought **signed out** (anonymous donations already work that way, with reCAPTCHA when the
  `Captcha` flag is on). The buyer's email comes from `CustomerDetails`.
- **On payment** (webhook or success page): generate one `OfferCode` under the `gift` offer with
  `PurchaseSessionId` set, a claim for the buyer (by user or by email), and send the email. The
  success page shows the code and a printable or forwardable gift card. If the buyer gave a
  recipient email, the code goes to the recipient, with a copy to the buyer.
- **Buyer's bonus month.** If the buyer is signed in, call `GrantPremiumAsync(buyer, 1, ...,
  Bonus, sessionId)`. If they aren't subscribed, decide whether it starts a one-month
  subscription or doesn't apply. A simple rule: it applies only to current subscribers, as a
  thank you, which is what the request describes.
- **Redeeming.** `/redeem` (and `/redeem/<code>` from the email link). The visitor must be signed
  in, and the page sends anyone signed out to register or sign in first and returns them with the
  code filled in, so a recipient with no account ends up with one. Redeeming calls
  `GrantPremiumAsync(recipient, 12, giftLevel, Gift, codeId)` and sets the code to `Redeemed`.
- **Email.** This is the first feature that sends an email the user is waiting for. Email is going
  through the [ACS email migration](acs-email-migration.md); check delivery on whichever provider
  is current, and always show the code on screen too, so email is never the only copy.
- **Refunds.** A refund before redemption voids the code. After redemption, decide case by case;
  an admin can shorten `SubscriptionEnd` by hand as now.

### music4dance offer codes (stage 3, after gifts)

Once `/redeem` and `GrantPremiumAsync` exist, an offer code is an Offer with `CodeSource =
Generated`, `RedeemedAt = Music4dance`, and an admin **Generate codes** button (count, batch,
expiry) next to Upload. Uses:

- Codes for a conference, a studio, or a dance teacher to hand out.
- Codes given to a partner for their users, if a deal runs both ways. The admin page exports the
  batch as CSV, and the partner sees nothing else of music4dance.
- Gifts are the same mechanism with one code per purchase instead of a batch.

Eligibility on these is usually `Anyone`, with the code itself being the permission. Optionally
`NewSubscribersOnly`, to match App Store offer codes that only work for new subscribers.

### Discounts (later, if ever)

A code that takes money off, such as "30% off Silver this month", isn't a grant of time. Stripe
has promotion codes for Checkout (`allow_promotion_codes`, or a discount passed when the session
is created), and handles the code entry, limits and expiry. If music4dance ever wants these,
record them as an Offer with `RedeemedAt = Stripe` so they sit in the same admin list, and let
Stripe do the rest. Building discounting into the price tiers by hand isn't worth it.

---

## Security and privacy

- **Codes are only shown to their owner and to admins.** They never go into logs, URLs other than
  the user's own redeem link, the activity log (store the claim or code id, not the code), or
  analytics.
- **Store codes as is, or hashed?** Partner codes must be stored as is: the user has to be able to
  see theirs again. Each is worth one free trial of someone else's app, and Azure SQL encrypts
  data at rest, so that's acceptable. Generated codes that grant premium are worth money to anyone
  who has them. They could be stored hashed, like partner API keys, but then a buyer who loses a
  gift email can't be shown it again. Recommendation: store them as is too, with high entropy
  (below), and rely on the database's protection, as for every other user record. Revisit if
  gifts become a real revenue line.
- **Generated code format:** 16 random characters of Crockford base32 (no `I`, `L`, `O`, `U`) in
  groups after a fixed prefix, `M4D-XXXX-XXXX-XXXX-XXXX`, from a cryptographic random generator.
  That's 80 bits, so guessing is hopeless. `/redeem` still gets rate limited per user and per IP,
  through the same identity rate limiter that protects sign-in.
- **Admin backup files:** the `BackupDatabase` file holds users, dances, tags, playlists and
  searches. **Leave offer tables out of it**, so live partner codes never end up on a
  development machine through `reload-local-data`. Azure SQL's automated backups cover recovery.
  (Stage 1 does this: the offer tables aren't on the backup list. The sandbox doesn't seed a
  sample offer yet; it could, with fake codes.)
- **What the partner sees:** batch counts (claimed, expired, wasted). Nothing about which user
  claimed which code, unless the agreement says otherwise.

---

## Decisions

Made 2026-12-03, before stage 1. Each can be changed later on the offer's admin page unless it
says otherwise.

| # | Question | Decision |
| --- | --- | --- |
| 1 | Who qualifies for DanzQ codes? | **Paid, unexpired subscribers only:** level Basic or higher and `SubscriptionEnd` in the future. The `trial` role and admin-granted accounts don't qualify, but an admin can give a code to anyone by hand. (A code change to `OfferEligibility.IsPaidSubscriber`, not an admin setting.) |
| 2 | One code per person, or one per quarter? | **One per person** (`OncePerUser`). `OncePerUserPerBatch` stays available per offer if batches go unused. |
| 3 | What happens when codes run out? | **A plain "none left" message** saying more arrive each quarter. The waiting list is deferred until demand exceeds a batch. |
| 4 | A claimed code expired unused: replace it? | **No automatic replacement.** An admin can give one by hand. |
| 5 | Will DanzQ report redemptions? | **Unknown, and possibly never.** Stage 1 records redemption in the schema; the ways to mark codes redeemed (one at a time, by upload, or by the user) are built when they're needed. See [Redemptions](../users-admin/offers-and-codes.md#redemptions). |
| 6 | Teaser for non-subscribers? | **Yes.** The agreement allows music4dance to use DanzQ's name to promote subscriptions. `ShowTeaser` is on for the DanzQ offer. |
| 7 | Do unused codes carry over, and do batches expire? | **Not settled with the partner, and doesn't need to be before building.** Stage 1 handles every variation, set per batch; see [Carry-over and expiry](../users-admin/offers-and-codes.md#carry-over-and-expiry). Settle it, and enter it, before launch. |
| 8 | Are they App Store offer codes? | **Probably**; being confirmed with the partner. Doesn't block building: the redeem link and instructions are per-offer data. See [App Store offer codes](../users-admin/offers-and-codes.md#app-store-offer-codes). |

Still open, for later stages: whether a gift or offer code raises the level of a subscriber who's
below it (stage 2, see [Granting premium](#granting-premium-and-a-record-of-grants-stage-2-required-before-stage-3)),
and whether a buyer's bonus month applies to a buyer who isn't subscribed (stage 3).

---

## Implementation plan

| Stage | PR | What | Depends on |
| --- | --- | --- | --- |
| 1 | 1 | **Built.** Tables and migration, `OfferService`, account Offers page and Profile line, success-page line, admin offers, upload and codes pages, delete, merge and personal data, low-stock email, tests. | Decisions 1 to 4 and 6 (made) |
| 2 | 2 | `Shared` offers. Move the book perk out of `Configuration:Marketing:Product`. | 1 |
| 2 | 3 | `GrantPremiumAsync` and `SubscriptionGrant`; `PaymentController.Success` and the admin user edit use them. | none |
| 2 | 4 | Stripe `checkout.session.completed` webhook. | 3 |
| 3 | 5 | `/redeem`, generated codes, admin Generate. music4dance offer codes work from here. | 1, 3 |
| 3 | 6 | Gift purchase (signed in and anonymous), gift email, buyer's bonus month. | 4, 5, and email delivery |
| later | | Waiting list; mark redeemed, redemption upload and the "I've used it" button; banner; Stripe promotion codes. | as needed |

---

## Related

- [users-admin/offers-and-codes](../users-admin/offers-and-codes.md): stage 1 as built.
- [payments-and-premium](../users-admin/payments-and-premium.md): purchases, tiers, the
  `premium` role and expiry, which gifts and offer codes build on.
- [partner-api-standalone-host](partner-api-standalone-host.md): the DanzQ partner relationship
  and `PartnerClient`.
- [account-management](../users-admin/account-management.md): user deletion and merge, which
  must carry claims.
- [admin-pages](../users-admin/admin-pages.md): admin navigation and the Vue admin-list pattern.
- [visitor-engagement-monetization](../pages/visitor-engagement-monetization.md): upgrade prompts,
  where a "subscribers get…" teaser would fit.
- [acs-email-migration](acs-email-migration.md): the email path gift delivery depends on.
