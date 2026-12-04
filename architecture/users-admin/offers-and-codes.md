# Offers and Codes

**Type:** Reference
**Status:** Current (stage 1: partner codes for subscribers)
**Last verified:** 2026-12-03
**Code:** `m4dModels/Offer.cs`, `m4dModels/DanceMusicContext.cs` (`OnModelCreating`, `MoveOfferClaims`),
`m4d/Services/OfferService.cs`, `m4d/Controllers/OffersController.cs`, `m4d/Views/Offers/`,
`m4d/Areas/Identity/Pages/Account/Manage/Offers.cshtml(.cs)`,
`m4d/Areas/Identity/Pages/Account/Manage/_ManageNav.cshtml`,
`m4d/Areas/Identity/Pages/Account/Manage/Index.cshtml`, `m4d/Views/Payment/Success.cshtml`,
`m4d.Tests/Services/OfferServiceTests.cs`

How music4dance hands out partner codes and other perks to its users. The first use is the
DanzQ agreement: the partner gives music4dance 25 one-time codes for three months of DanzQ at
launch and 25 more each quarter, and paid subscribers claim them from their account.

The model is general: an **Offer** (what's given, to whom, when), a pool of **OfferCodes**, and
an **OfferClaim** each time someone receives one. Stage 1 handles only codes uploaded from a
partner and redeemed at the partner. Gifts, music4dance offer codes, shared perks and discounts
are the later stages of [plans/offers-and-codes](../plans/offers-and-codes.md); the schema
already has the fields and enum values they need.

---

## Data model

Three tables, mapped with the fluent API in `DanceMusicContext.OnModelCreating` (migration
`20261203192331_OffersAndCodes`).

| Table | Key | What it holds |
| --- | --- | --- |
| `Offers` | `Id`, a slug that doesn't change (`danzq-3-month`) | Name, description and redeem instructions (plain text, line breaks kept), the redeem link template, the partner (`PartnerClientId`, optional, `SET NULL`), who can claim, the claim limit, status and dates, the low-stock threshold, the teaser flag. Also the later-stage settings: `CodeSource`, `Redemption`, `Effect`, `GrantMonths`, `GrantLevel`, `SharedCode`, `SharedLink`. |
| `OfferCodes` | identity | One row per code: `Code`, `Batch`, `ExpiresAt` (a `date`, null for never), `Status` (`Available`, `Claimed`, `Redeemed`, `Void`), who imported it and when. `RedeemedAt`, `RedeemedByUserId` and `PurchaseSessionId` are for later stages. Unique on `(OfferId, Code)`. |
| `OfferClaims` | identity | One row each time someone receives an offer: the offer, the code, the user (`SET NULL` when the account is deleted), `LimitKey`, when, the source (`Profile` or `Admin` today), how many times the user was shown the code, and revocation (`RevokedAt`, `RevokedBy`, `Note`). `UserMarkedUsed` and `Email` are for later stages. |

**Expiry isn't a status.** It's worked out from `ExpiresAt` wherever it matters (`IsExpired`:
`ExpiresAt` is before today, UTC), so no job has to keep it current. A code is usable when it's
`Available` and not expired.

**Offers and codes are never deleted.** An offer that's over is set to `Ended`; a code that
shouldn't be handed out is voided. The foreign keys from codes and claims to offers, and from
claims to codes, are `NO ACTION`.

**Backups.** `/Admin/Backups/BackupDatabase` writes a fixed list of tables, and the offer tables aren't
on it, so live partner codes never reach a development machine through
[reload-local-data](../infrastructure/data-layer.md#admin-backup-files).

---

## Who can claim

`OfferEligibility` in `OfferService.cs` is the one definition, applied to the offer's
`Eligibility` rule and then its optional `MinLevel`:

| Rule | Who |
| --- | --- |
| `PaidSubscriber` | `SubscriptionLevel` Basic or higher **and** `SubscriptionEnd` in the future (`IsPaidSubscriber`). The admin-granted `trial` role doesn't count, nor does the window after expiry and before the nightly job removes `premium`. |
| `SubscribedBetween` | A paid subscriber whose `SubscriptionStart` is within `SubscribedFrom`–`SubscribedTo`. |
| `SignedIn`, `Anyone` | Any account. (Claims always need an account in stage 1.) |

The DanzQ offer uses `PaidSubscriber` with no minimum level, so every paid subscriber
qualifies. An offer for higher tiers sets **Minimum level** on the edit page (Bronze, Silver or
Gold and up); it applies to claiming, the teaser and the admin's eligible-subscribers list. A
minimum level always needs a **current** paid subscription, whatever the rule, because
`SubscriptionLevel` isn't reset when a subscription lapses. An admin can give a code to anyone
by hand.

`OfferEligibility.Check` says why someone doesn't qualify (`OfferIneligibility`): not signed in,
no current subscription, a subscription that started outside a `SubscribedBetween` window, or a
level below the minimum. The teaser uses it (below). The save refuses a `SubscribedBetween` offer
with no dates or with the end before the start.

An offer shows to users only while its status is `Active` and today (UTC) is within `StartsAt`
and `EndsAt` when they're set. Stage 1 shows only offers with `CodeSource = Imported` and
`Redemption = External`.

---

## Claiming a code

`OfferService.Claim(user, offerId)`:

1. The offer must be live and handled, and the user eligible; otherwise `NotAvailable` or
   `NotEligible`, and nothing changes.
2. If the claim limit is already used, it returns the existing claim (`AlreadyClaimed`). Asking
   twice is harmless and shows the same code.
3. It picks the usable code that **expires soonest**, with codes that never expire **last**, so
   carried-over codes that are about to expire go first.
4. It sets the code to `Claimed` and inserts the claim in **one `SaveChanges`** (one transaction
   on SQL Server).
   - **`OfferCode.Status` is a concurrency token**, so the update is
     `UPDATE … WHERE Id = @id AND Status = Available`. If another request took the code first, the
     save fails with `DbUpdateConcurrencyException`, the claim insert rolls back with it, and the
     service picks another code (up to 5 tries, then `NoneLeft`).
   - **The unique index on `(OfferId, UserId, LimitKey)`** (filtered to non-null users) rejects a
     second claim by the same user at the same moment: a double click or a second tab. The
     service returns the winning claim (`AlreadyClaimed`) rather than look for another code,
     which under a per-batch limit would take one from the next batch.

   Checked against LocalDB when this was built: 10 users claiming 3 codes at once got exactly 3
   codes, and 8 simultaneous claims by one user produced one claim.
5. The same save writes an `OfferClaim` row to the **activity log**, with the offer, the code's
   id, the source and, for an admin's gift, who gave it. Offer claims are logged **whatever the
   `ActivityLogging` flag says**, and the row commits with the claim, so every claim has one.
   **The code itself never goes into a log.** They show on the admin activity log and the user's
   admin details page.
6. If the offer has a `LowStockThreshold`, it counts the usable codes left and emails the admins
   (the `ActionNeeded` service-health notification) the first time a claim finds the count **at
   or below** the threshold, and again when it reaches zero. "At or below", not "equal to":
   expiry, a retired batch or two claims at once can skip past the threshold. `Offer.LowStockEmailed`
   (the count at the last email) keeps it to one email per low point; uploading codes, setting a
   batch's expiry or changing the threshold clears it.

**Claim limits** (`LimitKey`):

| `ClaimLimit` | `LimitKey` | Effect |
| --- | --- | --- |
| `OncePerUser` (DanzQ) | `""` | One code per person, whatever the batch. |
| `OncePerUserPerBatch` | the code's batch | One code from each batch. |
| `Unlimited` | `#<code id>` | A new code each time. |

A revoked claim's key becomes `revoked-<id>`, an extra code an admin gives gets `admin-<code id>`,
and a claim moved by a user merge that collides gets `merged-<id>`, so none of them blocks the
unique index.

---

## What the user sees

**Offers page** (`/Identity/Account/Manage/Offers`, Razor). For each offer:

| State | Shown |
| --- | --- |
| Eligible, can claim, codes left | The description and **Get my code** (a POST with antiforgery, then a redirect back). |
| Eligible, can claim, none left | The description and "All of the current codes have been claimed. More arrive with the next batch, so check back." |
| Claimed | The code, a **Copy** button, the claim date, "Use it by" the expiry, the instructions, and a **Redeem** button when the offer has a redeem link. The user can come back for it any time; this is how a lost code is found again. |
| Claimed and expired | The code struck through and "It expired after …". No replacement is offered; an admin can give one. |
| Not eligible, `ShowTeaser` on, could qualify | The description and "This offer is for music4dance premium subscribers. Become a subscriber to get it," linking to `/home/contribute`. With a minimum level the line names it ("music4dance Silver subscribers and above"), and a subscriber below that level is asked to **upgrade** instead. A `SubscribedBetween` offer names its window ("… who subscribed between December 1, 2026 and January 31, 2027"). |
| Not eligible, and subscribing or upgrading can't change that | Not shown, teaser or not. `SubscriptionStart` is set once, at the first subscription, so someone whose subscription started outside a `SubscribedBetween` window (or a non-subscriber after the window has closed) can never qualify. |
| Not eligible, no teaser | Not shown. |

A claim stays visible after the subscription lapses. Revoked claims are hidden. Showing a code
adds one to the claim's `ViewCount` and sets `LastViewedAt`, which helps when a user says they
never got it, and decides what revoking does (below). The page is sent `Cache-Control: no-store`.

**Elsewhere:**

- The **Offers** item in the account nav (`_ManageNav.cshtml`) appears only when the user has
  something there: an offer to claim, a code to see again, or a teaser.
- The **Profile** page says "You have an offer waiting: …" when one can be claimed, or points to
  the Offers page when the user has codes.
- The **payment success page** says "You can also get … : see your offers" after a subscription
  purchase, when the new subscriber can claim one.
- **Download personal data** (`Manage/DownloadPersonalData`) includes the user's claims and
  codes, and **counts as a view** of each code it shows, so a revoked code that was downloaded is
  voided rather than returned to the pool. A revoked claim is listed without its code, which may
  since have gone to someone else.

---

## Admin pages

`OffersController` (`siteAdmin`), listed as **Offers** in the Users & Activity section of the
admin nav. Every change is a POST with antiforgery; the destructive ones ask for confirmation.

| Page | What's on it |
| --- | --- |
| `/Offers` | Every offer with its status, dates, and codes left, claimed, wasted (expired before anyone claimed them) and void. |
| `/Offers/Create`, `/Offers/Edit/<id>` | The offer form. Codes are fixed to "uploaded from the partner, redeemed at the partner" in stage 1. The redeem link must be https; `{code}` is replaced with the URL-escaped code. |
| `/Offers/Details/<id>` | A preview of what users see; the batches; give a code by hand; the paid subscribers who qualify and haven't claimed, with their emails ready to paste into a BCC line; and every code with its status, expiry and claims (who, when, source, how many times seen, revocations). |
| `/Offers/Upload/<id>` | Paste codes, one per line, with an optional per-line expiry after a comma or tab (`CODE,2027-03-31`), a batch name and a default expiry. **Check** shows what would be added, which lines are already uploaded (ignoring case, as the
database's unique index does) and which are invalid; nothing is saved until **Add**. Blank lines and a `code` header row are skipped. |
| `/Offers/Export/<id>[?batch=…]` | CSV of code, batch, expiry, status and claim date. **Nothing about who claimed a code**, so it can go to the partner. |

**Actions on the details page:**

- **Set expiry** (per batch): sets or clears `ExpiresAt` on every code in the batch.
- **Retire** (per batch): every `Available` code in the batch becomes `Void`; claimed codes keep
  working.
- **Void** (per code): only for an `Available` code.
- **Revoke** (per claim): the claim is marked revoked and its key freed, so the user can claim
  again. The code goes back into the pool only if the user was never shown it (`ViewCount` 0, so
  only for a code an admin gave that the user hasn't opened); otherwise it's voided, since the
  user may still use it. It writes an `OfferRevoke` activity-log row (who revoked it and what
  became of the code), also whatever the `ActivityLogging` flag says.
- **Give a code by hand**: by user name or email, whatever the account's eligibility or the
  offer's status. An account that already has a code gets another, keyed `admin-<code id>`.

### Carry-over and expiry

Whether DanzQ's unused codes carry over from one quarter to the next isn't settled with the
partner. Every arrangement is set per batch on the details page and can change at any time:

| The partner's terms | How it's set up |
| --- | --- |
| Codes never expire, and unused ones carry over | Upload with no expiry. |
| Codes expire on a date (App Store codes always do) | Upload with the batch's expiry, or a per-line date. Expired codes drop out of the pool on that date and count as wasted. |
| Unused codes end when the next batch arrives | **Retire** the old batch when uploading the new one. |
| The expiry changes after upload | **Set expiry** on the batch. |

### App Store offer codes

DanzQ's codes are very likely App Store one-time-use offer codes (being confirmed with the
partner). If so, set the offer's redeem link to
`https://apps.apple.com/redeem?ctx=offercodes&id=<app id>&code={code}`, so an iPhone user
redeems with one tap, and ask the partner for each batch's expiry, which Apple sets. If they
turn out not to be, leave the link empty and put the steps in the instructions. Nothing else
changes.

### Redemptions

music4dance can't see whether a partner code was redeemed. The schema records it
(`OfferCode.Status = Redeemed`, `RedeemedAt`), so marking codes redeemed later needs no schema
change, but no page sets it yet. Until then "claimed" is as far as the record goes.

---

## Account lifecycle

- **Delete user** (`ApplicationUsersController.DeleteConfirmed`, and the user's own
  `DeletePersonalData`): `OfferClaims.UserId` is `ON DELETE SET NULL`, so the claim stays and its
  code stays used. A code someone has seen never goes back into the pool.
- **Merge users** (`DanceMusicService.MergeUsers`, pseudo users only today): claims move to the
  kept account through `DanceMusicContext.MoveOfferClaims`. When both accounts claimed under the
  same key, both claims stay and the moved one is re-keyed `merged-<id>`.

---

## Launching the DanzQ offer

1. On `/Offers`, **Add an offer**: id `danzq-3-month`, name, description (what DanzQ is), the
   redeem instructions, the redeem link if they're App Store codes, partner DanzQ, who can claim
   **Paid subscribers**, **One per person**, status **Active**, a low-stock threshold, and
   **Show it to people who don't qualify** on.
2. **Upload codes** with the batch name (`2026-12 launch`) and the expiry from the partner.
3. On the offer's details page, copy the eligible subscribers' emails and send the announcement.
4. Each quarter: upload the new batch, and **Retire** the old one if the partner's terms say
   unused codes end.

---

## Future improvements

- Mark redeemed (one code), upload a partner's redemption list, and an "I've used it" button for
  the user, if a partner ever reports redemptions or it's needed.
- A waiting list ("tell me when there are more") if demand exceeds a batch.
- The dismissible menu banner for eligible subscribers who haven't claimed.
- A teaser line on the Contribute page.
- Shared perks (moving the book download out of `Configuration:Marketing:Product`), granting
  premium with a record of grants, a Stripe webhook, `/redeem` with generated codes, and gift
  subscriptions: the later stages of [plans/offers-and-codes](../plans/offers-and-codes.md).

## History

- 2026-12-03: Stage 1 built: the three tables, `OfferService`, the account Offers page, Profile
  and payment-success lines, the admin pages, and delete, merge and personal-data handling. Plan
  in [plans/offers-and-codes](../plans/offers-and-codes.md) (PR #465).

## Related

- [plans/offers-and-codes](../plans/offers-and-codes.md): the later stages.
- [payments-and-premium](payments-and-premium.md): subscription levels, `SubscriptionEnd` and
  the payment success page.
- [account-management](account-management.md): user deletion and merge.
- [admin-pages](admin-pages.md): admin navigation.
- [partner-api-standalone-host](../plans/partner-api-standalone-host.md): DanzQ and `PartnerClient`.
