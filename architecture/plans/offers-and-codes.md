# Offers and Codes: Partner Codes, Gift Subscriptions, Promo Codes and Perks

**Type:** Plan
**Status:** Proposed. Stage 1 decisions made 2026-12-03 (see [Decisions](#decisions)); ready to build.
**Last verified:** 2026-12-03 (against the code paths named below; nothing here is built yet)
**Code (today):** `m4dModels/ApplicationUser.cs` (`SubscriptionLevel`, `SubscriptionEnd`),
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

Three tables, described in [Data model](#data-model). The DanzQ slice uses a subset of each.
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

## Data model

Mapped in `DanceMusicContext.OnModelCreating` with the fluent API, per the project conventions.
Names are proposals.

### `Offer`

| Field | Type | Notes |
| --- | --- | --- |
| `Id` | string, key | A slug that doesn't change: `danzq-3-month`. |
| `Name` | string | Shown to users: "Three months of DanzQ". |
| `Description` | string (Markdown) | What it is and why they're getting it. |
| `Instructions` | string (Markdown) | How to redeem. May contain `{code}` and `{link}`. |
| `RedeemUrl` | string, nullable | Link template, with `{code}` substituted. See [App Store offer codes](#app-store-offer-codes). |
| `PartnerClientId` | string, nullable FK to `PartnerClient` | Ties a partner deal to the partner's API record, for the admin pages and reporting. |
| `CodeSource` | enum | `None`, `Shared`, `Imported`, `Generated`. |
| `SharedCode` / `SharedLink` | string, nullable | For `Shared`: the one password and URL (the book). |
| `RedeemedAt` | enum | `External`, `Music4dance`, `Stripe`. |
| `GrantMonths`, `GrantLevel` | int / `SubscriptionLevel`, nullable | The effect, for `Music4dance` redemption. |
| `Eligibility` | enum | `Anyone`, `SignedIn`, `PaidSubscriber`, `SubscribedBetween`. See [Eligibility](#eligibility). |
| `MinLevel` | `SubscriptionLevel`, nullable | For example, a perk only for Bronze and up. |
| `SubscribedFrom` / `SubscribedTo` | date, nullable | For `SubscribedBetween`: "new subscribers this month". |
| `ClaimLimit` | enum | `OncePerUser`, `OncePerUserPerBatch`, `Unlimited`. |
| `StartsAt` / `EndsAt` | date, nullable | When the offer is visible. |
| `Status` | enum | `Draft`, `Active`, `Paused`, `Ended`. Only `Active` within its dates shows to users. |
| `LowStockThreshold` | int, nullable | Email the admin when available codes fall to this number. |
| `ShowTeaser` | bool | Show the offer to people who don't qualify, as a reason to subscribe. |
| `Created`, `CreatedBy` | | |

### `OfferCode`: one row per code in a pool

| Field | Type | Notes |
| --- | --- | --- |
| `Id` | int identity, key | |
| `OfferId` | FK | Unique index on `(OfferId, Code)`, so the same file can't be uploaded twice. |
| `Code` | string | The value. See [Security](#security-and-privacy) for whether to store it as is. |
| `Batch` | string | "2026-12 launch", "2027-Q1". Used for reporting, per-batch limits and expiry. |
| `ExpiresAt` | date, nullable | From the partner. Usually the same for a whole batch, and editable for a whole batch after upload. Null means the code doesn't expire. See [Carry-over and expiry](#carry-over-and-expiry). |
| `Status` | enum | `Available`, `Claimed`, `Redeemed`, `Void`. Expiry is worked out from `ExpiresAt`, so it isn't a separate status that a job has to keep current. |
| `ImportedAt` / `ImportedBy` | | Or `GeneratedAt` / `GeneratedBy` for generated codes. |
| `RedeemedAt` / `RedeemedByUserId` | nullable | For `Music4dance` redemption. For external codes, set only if the partner reports redemptions. |
| `PurchaseSessionId` | string, nullable | For a gift: the Stripe session that paid for it. |
| `RowVersion` | rowversion | The concurrency token that makes claiming safe. See [Claiming a code](#claiming-a-code). |

### `OfferClaim`: one row each time someone receives an offer

| Field | Type | Notes |
| --- | --- | --- |
| `Id` | int identity, key | |
| `OfferId` | FK | |
| `OfferCodeId` | FK, nullable | Null for `Shared` and `None` offers, where the claim only records that they saw it. |
| `UserId` | FK, nullable, `SetNull` on delete | Null for an anonymous gift buyer, and after the user is deleted. |
| `Email` | string, nullable | The anonymous gift buyer's address, or the gift recipient's. |
| `LimitKey` | string | `""` for `OncePerUser`, the batch for `OncePerUserPerBatch`. Unique index on `(OfferId, UserId, LimitKey)` where `UserId` isn't null. This is what makes double clicks and two tabs harmless. |
| `ClaimedAt` | | |
| `Source` | enum | `Profile`, `PurchaseSuccess`, `Purchase` (a gift), `Admin`. |
| `UserMarkedUsed` | date, nullable | "I've redeemed this" from the user. Optional; see [Expiry and redemption](#expiry-and-redemption). |
| `ViewCount`, `LastViewedAt` | | How often they came back to see it again. Useful when a user says they never got it. |
| `RevokedAt`, `RevokedBy`, `Note` | nullable | Admin voided or reassigned it. |

Why the claim is separate from the code: a `Shared` or `None` offer has claims but no codes; a
gift's code is claimed by the buyer and redeemed by someone else; and an admin can void a claim and
issue a replacement while keeping the record of both.

---

## The DanzQ slice (stage 1)

### What the user sees

A new **Offers** page in the account area (`Areas/Identity/Pages/Account/Manage/Offers`), with
its own item in `_ManageNav.cshtml` next to Profile. The Profile page gets one line: "You have a
DanzQ offer waiting" or "Your offers" with a link. Razor fits here: the manage pages are all
Razor, and this is a short single-user page.

For each active offer the user can see:

- **Eligible, not yet claimed, codes available:** the offer's description and a **Get my code**
  button (a POST with antiforgery).
- **Eligible, none left:** "All of this batch's codes have been claimed. More arrive each
  quarter." A **Tell me when there are more** waiting list (a claim with no code) is deferred;
  see [Decisions](#decisions).
- **Claimed:** the code, a copy button, the instructions, a **Redeem** link built from
  `RedeemUrl` if there is one, the date claimed and the expiry date. This is the "come back and
  find it again" case, and it falls out of the design: the claim is permanent, so the page simply
  shows it again.
- **Claimed and expired:** the code, marked expired on its date, with no replacement offered (see
  [Decisions](#decisions)).
- **Not eligible:** offers for subscribers only appear as a teaser for everyone else ("Premium
  subscribers get three months of DanzQ"), linking to `/home/contribute`. That makes the offer
  part of the upgrade pitch. A per-offer `ShowTeaser` flag turns it on; the DanzQ agreement
  allows it (see [Decisions](#decisions)). The same teaser line can go on the Contribute page.

### Claiming a code

`OfferService.ClaimAsync(user, offerId)`:

1. Load the offer. Check it's active, in its dates, and that the user is eligible.
2. If the user already has a claim under this offer's `LimitKey`, return it. Asking again is
   harmless and shows the same code.
3. Pick the first `Available` code whose `ExpiresAt` hasn't passed, soonest expiry first, so codes
   that would expire soonest go first and fewer go to waste.
4. Set it to `Claimed` and insert the `OfferClaim` in one `SaveChanges`. If two users take the
   same last code at once, `RowVersion` makes the second save fail. Retry from step 3 a few
   times, then report "none left". If the same user double-clicks, the unique index on the claim
   rejects the second insert. Return the first claim.
5. If the available count is now at or below `LowStockThreshold`, email the admin (the existing
   admin failure email path).
6. Write an `ActivityLog` row (`OfferClaim`), as `Success` does for purchases.

At 25 codes and under 25 subscribers, contention won't happen in practice, but the code should
still be right when it does. SQL Server's `UPDLOCK, READPAST` hint would be the other way to
make the pick atomic. Optimistic concurrency is simpler to test, and enough at this volume.

### Admin pages

A new admin section, **Offers**, in `adminNav.ts` (or a page in the Partner API section while
there's only one offer):

- **Offers list:** each offer with available, claimed and expired counts, and a link to edit.
- **Edit offer:** the fields above, as a plain Razor form. A preview shows what an eligible user
  will see.
- **Upload codes:** a textarea or file, one code per line, optionally `code,expires`, plus a
  batch name and a default expiry for the batch. The page reports added, duplicate and blank
  lines before committing. This is how each quarter's 25 codes get in.
- **Codes and claims:** a Vue list page (the admin-list pattern in
  [admin-pages](../users-admin/admin-pages.md)) of every code with its batch, status, expiry,
  and who claimed it and when. Actions: void a code, revoke a claim (return the code to the pool
  only if the user never saw it), give a code to a user by hand, and export a batch as CSV.
- **Batches:** each batch with its counts and expiry, and two actions, **Set batch expiry** and
  **Retire batch**, which together cover every carry-over arrangement (see
  [Carry-over and expiry](#carry-over-and-expiry)).

### Account lifecycle

Three existing flows need to know about claims:

- **Delete user** (`ApplicationUsersController.DeleteConfirmed`): set `OfferClaim.UserId` to null
  with `SetNull`, and keep the row, so the code stays used. A code that a user has seen never
  goes back into the pool.
- **Merge users** (`DanceMusicService.MergeUsers`): move claims to the kept user, with the
  saved searches and activity log. If both accounts claimed the same offer, keep both claims. The
  unique index then has to allow it, or the merge marks one as revoked.
- **Download personal data** (`Manage/DownloadPersonalData`): include the user's claims.

### Eligibility

"Is premium" is currently computed several slightly different ways (see
[payments-and-premium § Server-side gates](../users-admin/payments-and-premium.md#server-side-gates)).
Offers get **one** helper, `OfferEligibility.IsPaidSubscriber(user)`, defined as **level Basic
or higher and `SubscriptionEnd` in the future**. That excludes the admin-granted `trial` role and
the window after expiry and before the nightly job removes `premium`. That matters here because
the codes are scarce and each one is worth something to a partner. An admin can still give a code
to anyone by hand. (Decided 2026-12-03; letting trial users qualify later would be a change to
that one helper.)

### App Store offer codes

DanzQ is an iOS app with its own subscription, so its codes are very likely App Store
**one-time-use offer codes** from App Store Connect. That's being confirmed with the partner,
and it **doesn't block building stage 1**: everything below is per-offer data (`RedeemUrl`,
`Instructions`, expiry dates), entered on the admin page once it's confirmed. Without it, the
user sees the code and plain instructions. If they are App Store codes:

- Apple supports a redemption link of the form
  `https://apps.apple.com/redeem?ctx=offercodes&id=<app id>&code=<code>`. Put that in
  `RedeemUrl` with `{code}`, and the user can redeem with one tap on an iPhone instead of typing
  it.
- Apple sets the expiry when the codes are generated, and the partner can read it from App Store
  Connect. Ask for it with each batch.
- Apple decides who can redeem an offer (new, existing or lapsed subscribers of the app), and the
  partner configures that. If a music4dance subscriber who already pays for DanzQ can't use the
  code, the instructions should say so, so they don't use up a code.
- App Store Connect shows redemption counts per offer, but music4dance can't see them. Ask the
  partner to share them each quarter. That's the only way to know whether the codes are being
  used (see the next section).

### Carry-over and expiry

Whether unused codes carry from one quarter to the next isn't settled with the partner, and it
needn't be before launch. Stage 1 handles every combination, set per batch on the admin page and
changeable at any time:

| The partner's terms | How it's set up |
| --- | --- |
| Codes never expire, and unused ones carry over | Upload with no expiry. Older codes are simply still in the pool when the next batch arrives. |
| Codes expire on a date (App Store codes always do) | Upload with the batch's expiry. Expired codes drop out of the pool on that date. |
| Unused codes end when the next batch arrives, whatever their date | **Retire batch** on the admin page: every `Available` code in it becomes `Void`. Claimed codes are untouched. |
| Codes are valid for some time after the user claims them | Not something the partner's codes can do on their own, but `ExpiresAt` can be set when a code is claimed. Add it only if a partner asks. |
| The expiry date changes after upload | **Set batch expiry** on the admin page updates every code in the batch. |

Within the pool, the soonest-expiring code goes first, and codes with no expiry go last, so
carried-over codes that are about to expire are used before fresh ones. The per-user limit
(`OncePerUser`) is per offer, not per batch, so carry-over doesn't change who can claim.

### Expiry and redemption

- **Expired, never claimed:** the code is skipped when picking, and counted as wasted on the admin
  page. That's the number to raise with the partner if batches keep running out of time.
- **Claimed, then expired:** the profile shows it as expired. Nothing else happens on its own, and
  no replacement is offered (see [Decisions](#decisions)); an admin can give one by hand.
- **Redeemed at the partner:** music4dance can't know this unless the partner says so. The schema
  records it from stage 1 (`OfferCode.Status = Redeemed`, `RedeemedAt`), so marking codes
  redeemed later, even long after the fact, needs no schema change. The ways in, none of which
  stage 1 has to build:
  - **Mark redeemed** on a code in the admin list, for one-off cases ("the user told us").
  - **Upload redeemed codes**: paste a list from the partner, and each matching code is marked
    `Redeemed` with the date given or today. Unknown codes are reported, not added.
  - An **"I've used it"** button for the user (`OfferClaim.UserMarkedUsed`). This is kept apart
    from the partner's word, since a user can be wrong.

  Without any of these, "claimed" is as far as the record goes, which is enough for the DanzQ
  agreement as it stands. It's not yet known whether DanzQ will send redemption data.
- **No scheduled job is needed.** Expiry is computed from `ExpiresAt` wherever it's shown. If a
  report ever needs a stored status, add a step to the existing daily `recompute/subscription`
  call.

### Telling subscribers

Fewer than 25 paid subscribers, 25 codes: every current subscriber can have one. A code nobody
asks for is a wasted code, so the launch could include:

- A line on the **payment success page** for new and renewing subscribers ("You can also get
  three months of DanzQ: see your offers").
- A one-time email to current subscribers. The site has no bulk email today; for under 25
  people, an admin "copy eligible subscribers' emails" button on the offer page and a personal
  email is the right size.
- The dismissible banner that `MainMenu.vue` already uses for renewal reminders, shown to
  eligible subscribers who haven't claimed. This is optional, and more work than the other two.

### Stage 1 scope

| In | Out (later stages) |
| --- | --- |
| `Offer`, `OfferCode`, `OfferClaim` tables and migration, with every enum value defined, though only `Imported` / `External` / `None` / `PaidSubscriber` are handled | `Shared`, `Generated`, `Music4dance` and `Stripe` handling |
| `OfferService`: eligibility, offers for a user, claim, retrieve | Waiting list |
| Account **Offers** page, Profile line, success-page line, teaser for non-subscribers | Banner |
| Admin: list, edit, upload, codes and claims, void, revoke, give by hand, CSV export, set batch expiry, retire batch | Mark redeemed, redemption upload, "I've used it" button (the schema supports them from stage 1) |
| Delete, merge and personal-data handling | |
| Low-stock email | |
| Server tests: eligibility, claim (idempotent, last code, expired skipped, soonest expiry first, no-expiry codes last), retire batch, merge and delete | |

When stage 1 ships, the as-built design goes into a new reference doc,
`users-admin/offers-and-codes.md`, and the rest of this plan stays here as partly implemented.

---

## Later scenarios

### Other partners (stage 1 already covers this)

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
  the user's own redeem link, the activity log (store the claim id, not the code), or analytics.
- **Store codes as is, or hashed?** Partner codes must be stored as is: the user has to be able to
  see theirs again. Each is worth one free trial of someone else's app, and Azure SQL encrypts
  data at rest, so that's acceptable. Generated codes that grant premium are worth money to anyone
  who has them. They could be stored hashed, like partner API keys, but then a buyer who loses a
  gift email can't be shown it again. Recommendation: store them as is too, with high entropy
  (below), and rely on the database's protection, as for every other user record. Revisit if
  gifts become a real revenue line.
- **Generated code format:** 16 random characters of Crockford base32 (no `I`, `L`, `O`, `U`) in
  groups after a fixed prefix, `M4D-XXXX-XXXX-XXXX-XXXX`, from a cryptographic random generator.
  That's 80 bits, so guessing is hopeless. `/redeem` still gets rate limited per user and per IP, through the same identity rate
  limiter that protects sign-in.
- **Admin backup files:** the `BackupDatabase` file holds users, dances, tags, playlists and
  searches. **Leave offer tables out of it**, so live partner codes never end up on a
  development machine through `reload-local-data`. Azure SQL's automated backups cover recovery.
  The sandbox seeds a sample offer with fake codes instead.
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
| 5 | Will DanzQ report redemptions? | **Unknown, and possibly never.** Stage 1 records redemption in the schema; the ways to mark codes redeemed (one at a time, by upload, or by the user) are built when they're needed. See [Expiry and redemption](#expiry-and-redemption). |
| 6 | Teaser for non-subscribers? | **Yes.** The agreement allows music4dance to use DanzQ's name to promote subscriptions. `ShowTeaser` is on for the DanzQ offer. |
| 7 | Do unused codes carry over, and do batches expire? | **Not settled with the partner, and doesn't need to be before building.** Stage 1 handles every variation, set per batch; see [Carry-over and expiry](#carry-over-and-expiry). Settle it, and enter it, before launch. |
| 8 | Are they App Store offer codes? | **Probably**; being confirmed with the partner. Doesn't block building: the redeem link and instructions are per-offer data. See [App Store offer codes](#app-store-offer-codes). |

Still open, for later stages: whether a gift or offer code raises the level of a subscriber who's
below it (stage 2, see [Granting premium](#granting-premium-and-a-record-of-grants-stage-2-required-before-stage-3)),
and whether a buyer's bonus month applies to a buyer who isn't subscribed (stage 3).

---

## Implementation plan

| Stage | PR | What | Depends on |
| --- | --- | --- | --- |
| 1 | 1 | Tables and migration, `OfferService`, account Offers page and Profile line, success-page line, admin offers, upload and codes pages, delete, merge and personal data, low-stock email, tests. Enough to launch the DanzQ codes. | Decisions 1 to 4 and 6 (made) |
| 2 | 2 | `Shared` offers. Move the book perk out of `Configuration:Marketing:Product`. | 1 |
| 2 | 3 | `GrantPremiumAsync` and `SubscriptionGrant`; `PaymentController.Success` and the admin user edit use them. | none |
| 2 | 4 | Stripe `checkout.session.completed` webhook. | 3 |
| 3 | 5 | `/redeem`, generated codes, admin Generate. music4dance offer codes work from here. | 1, 3 |
| 3 | 6 | Gift purchase (signed in and anonymous), gift email, buyer's bonus month. | 4, 5, and email delivery |
| later | | Waiting list; mark redeemed, redemption upload and the "I've used it" button; banner; Stripe promotion codes. | as needed |

---

## Related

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
