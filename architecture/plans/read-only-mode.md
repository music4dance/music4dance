# Read-Only (Maintenance) Mode

**Type:** Plan
**Status:** Proposed
**Last verified:** 2026-12-12
**Code (to change):** `m4d/Services/UpdateMessageService.cs`, `m4d/Services/UpdateMessageFileManager.cs`,
`m4d/Areas/Admin/Controllers/OperationsController.cs`, `m4d/Controllers/HealthController.cs`,
`m4d/Configuration/M4dApplicationExtensions.cs`, `m4d/Views/Shared/_head.cshtml`,
`m4d/ClientApp/src/components/ServiceStatusBanner.vue`, `m4d/ClientApp/src/composables/useServiceHealth.ts`,
`m4dModels/DanceMusicContext.cs` (interceptor registration)

**Goal:** One switch that keeps the site browsable while nothing new gets written: no new
accounts, no edits, votes, tags or purchases, and the existing banner explaining why. Uses:

- The final data copy in a migration. In the parallel build in
  [azure-tenant-and-subscription](azure-tenant-and-subscription.md), the old site goes read-only,
  its data is copied, and DNS moves to the new site. Anything written after the copy would be
  lost, so the switch has to be airtight, not merely hide the buttons.
- Database or index maintenance (a search index rebuild, an EF migration that rewrites a big
  table, a SQL tier change) where edits during the work would be lost or would fail halfway.
- Incident response: freezing writes while an abusive account or a bad deploy is sorted out.

## What "read-only" means

| Area | In read-only mode |
| --- | --- |
| Browsing, search, song details, dance pages, playlists views | Unchanged. Premium search still works for signed-in subscribers |
| Sign in / sign out | **Allowed.** Already-signed-in users stay signed in. Sign-in's own bookkeeping (failed-attempt count, lockout, `LastActive`, `HitCount`) still writes; losing those few writes in a migration is harmless (see [Data-layer guard](#data-layer-guard)) |
| Register, external-login account creation, confirm email, forgot / reset password, change email or password, delete account, Manage pages | Blocked. Pages show the maintenance notice instead of the form |
| Song edits, votes, tags, add song, merges, playlists, saved searches, offers claims | Blocked. Edit controls hidden or disabled on the client; the server refuses regardless |
| Purchases and donations (Stripe Checkout) | Blocked: the Contribute page shows the notice. A payment taken while the subscription record can't be written would have to be fixed by hand |
| Usage log and search log (written on ordinary page views and searches) | **Dropped silently**, not errors. Losing a maintenance window of page-view telemetry is fine |
| Partner API (`m4d-api`) | Unaffected: it reads the search index and writes only its own usage tables in its own storage. Its unmatched-queue drain into the web app's database is paused (see below) |
| Background jobs: `/api/recompute` (Logic Apps), `BackgroundTaskQueue` work, admin batch jobs, playlist refreshes, the partner unmatched drain | Skipped with a log line and a 503 to the Logic App caller, so its run history shows it was skipped |
| Admin pages | Viewable. Writes blocked except **Site Operations**, which is how the mode is turned off |

## Design

### The switch

Extend the existing admin update message rather than adding a second store. The update
message already has the properties this needs: it's set from **Admin > Site Operations**, kept
in a file on the shared `/home` volume (independent of SQL, Search and App Configuration, which
is the requirement in [persistent-update-message](persistent-update-message.md)), re-read
every 30 seconds, and survives restarts when persisted.

- `UpdateMessageState` gains `bool ReadOnly`. `UpdateMessageService.Set(...)` takes it; a new
  `IsReadOnly` property reads it through the same refresh logic as `Current`.
- **Site Operations** gets a "Read-only mode" checkbox beside "Persist". Turning read-only on
  forces Persist on: a restart mid-maintenance must not quietly reopen writes.
- If the message box is empty when read-only is turned on, a default message is filled in:
  *"music4dance is in read-only mode while we do maintenance. You can browse and search, but
  sign-ups and edits are paused. We expect to be done by …"*. The admin edits the time.
- **Fallback switch:** an app setting `Site__ReadOnly=true` also turns the mode on, OR'd with the
  file. It's for when the admin page itself can't be reached (or on a brand-new site before
  anyone has signed in). Setting it restarts the app, which is why it's the fallback and not the
  main switch. The admin page shows which source turned the mode on, and can't turn off a mode
  the app setting forced.
- A single `IReadOnlyMode` service (`bool IsOn`, `string Source`) wraps both, so the rest of the
  code asks one question.

### Request guard

A global filter registered in `AddControllersWithViews` (MVC and API controllers) plus a page
filter for the Identity Razor Pages. When the mode is on:

- **Safe methods (GET, HEAD, OPTIONS)** pass, except a short list of GET actions that write:
  `ConfirmEmail`, `ConfirmEmailChange` and the external-login callback that creates an account.
  Those get the maintenance view.
- **Unsafe methods (POST, PUT, PATCH, DELETE)** are refused unless the action carries
  `[AllowInReadOnly]`. Initial allowlist:
  - Identity `Login`, `LoginWith2fa`, `LoginWithRecoveryCode`, `Logout`, and the external-login
    *sign-in* path for an account that already exists
  - The antiforgery token endpoint
  - The usage-log batch endpoint: it returns `204` and drops the batch, so the client queue
    drains instead of retrying
  - `/Admin/Operations/UpdateWarning`, so the switch can be turned off
- **Refusal shape:**
  - API controllers and AJAX requests: `503` with `Retry-After: 600` and a problem-details body
    `{ "type": "read-only", "title": "<the banner message>" }`. The client's existing error
    handling shows it as a toast; the shared fetch helper can check for `type == "read-only"`
    and show the banner text instead of a generic failure.
  - Form posts and Razor Pages: render a shared `ReadOnly.cshtml` view with the message and a
    link back, status `503`.
- `503` (not `403`) because it's temporary, Cloudflare doesn't cache it, and crawlers retry
  later instead of dropping pages.

The guard is opt-out (everything unsafe is blocked unless marked), so a new endpoint added later
is safe by default. A unit test enumerates every action with an unsafe verb and checks the
allowlist against a checked-in list, so adding to it is a deliberate change.

### Data-layer guard

The request guard can miss a write that happens inside a GET (the search log, `HitCount`, a
Spotify token refresh) or in background work. Backstop it in the data layer, so "read-only"
holds even where the request guard didn't think to look:

- A `SaveChangesInterceptor` on `DanceMusicContext`. When the mode is on it inspects the change
  tracker and throws `ReadOnlyModeException` if anything other than the sign-in bookkeeping is
  being written. Allowed: `Modified` `ApplicationUser` rows whose changed properties are only
  `AccessFailedCount`, `LockoutEnd`, `LastActive`, `HitCount`, `SecurityStamp` and
  `ConcurrencyStamp`. Everything else (any insert, any delete, any other update) is refused.
- The search index writes go through `SongIndex`; its update and delete entry points check
  `IReadOnlyMode` and throw the same exception.
- A filter maps `ReadOnlyModeException` to the refusal shape above, so a missed endpoint shows
  the maintenance message, not a 500.
- Usage-log and search-log writers check the mode first and skip, since they run on ordinary
  page views and mustn't turn every page into an error.
- Background services (`BackgroundTaskQueue` worker, `RecomputeController`, admin batch jobs,
  the partner unmatched drain, the playlist and subscription Logic App endpoints) check at the
  start and skip with an Information log line.

Running the full server test suite once with the interceptor forced on (throw mode, no
allowlist) is the quickest way to find every hidden write path; that list becomes the test
fixture for the allowlist.

**Migration caveat:** the allowed sign-in bookkeeping writes still happen after a final data
copy. They're counters and timestamps; losing them on cut-over is acceptable, and the migration
runbook says so.

### Client

- `/api/health/status` adds `readOnly: true|false` beside `updateMessage`; `_head.cshtml` seeds
  `menuContext.readOnly` so the first render knows, the same way it seeds the health flags.
- `ServiceStatusBanner.vue`: when `readOnly` is set, show the update message with the
  `warning` variant and a lock icon (`IBiLockFill`) instead of `info`, so it reads as "you
  can't edit right now", not as news. Same component, same polling (30 seconds while a message
  is up), so the banner appears and disappears within a poll of the admin flipping the switch.
- A `useReadOnly()` composable (computed from the health data) for components to disable edit
  controls: vote buttons, tag editors, the Add Song page, edit and merge buttons, the
  Contribute page's buy buttons, the sign-up call-to-action in the engagement offcanvas. These
  are courtesy only; the server guard is what makes it read-only. Per the MPA rule in
  `CLAUDE.md`, everything derived from it must be `computed()`.
- The Identity layout (`_bs5-Layout.cshtml`) already shows an alert for the update message;
  Register and the Manage pages show the notice in place of their forms.

### Edge cache

Cloudflare caches anonymous HTML for a day. Cached pages carry the banner state of the moment
they were rendered, but the banner itself comes from the `/api/health/status` poll, which isn't
cached, so cached pages still show the right banner within a poll. Anonymous users have no edit
controls to hide, so nothing else needs purging. No change needed; the plan just confirms it in
testing.

## Turning it on and off (runbook outline)

1. Sign in as an admin (do this first: the admin needs a session to turn it off again, although
   sign-in stays allowed).
2. Admin > Site Operations: write the message, tick **Read-only mode**, Save. The banner shows
   on every open page within 30 seconds.
3. Check: an edit from a non-admin test account is refused with the message; `/api/health/status`
   says `readOnly: true`; Logic App runs in the window show "skipped".
4. Do the work.
5. Untick **Read-only mode**, clear or replace the message, Save.

If the admin page is unreachable: set `Site__ReadOnly=true` on the App Service (restarts the
app), and remove it afterwards.

## Phases

1. **Switch and server guard** (one PR): `IReadOnlyMode`, the state field and admin checkbox,
   the request filter with the allowlist and its test, the interceptor, the refusal view and
   `503` shape, usage/search-log skips, background-job skips. Shippable on its own: the existing
   banner already shows the message.
2. **Client polish** (one PR): `readOnly` in health status and `menuContext`, the warning-style
   banner, `useReadOnly()`, disabled edit controls, Identity page notices.
3. **Rehearse on `m4d-test`**: flip it on, run the Playwright suite's edit flows and expect
   refusals, flip it off. Record the result in
   [service-resilience](../infrastructure/service-resilience.md) when folding this plan in.

**Effort:** phase 1 about two days including tests; phase 2 about a day.

## Open questions

- Should purchases stay open in read-only mode, with the subscription grant queued and applied
  afterwards? Simpler to block them; a maintenance window is short.
- Should the partner API's unmatched-queue drain be paused by the same switch, or left to keep
  retrying (it already tolerates the web app being down)? Proposed: paused, for a clean final
  copy.

## Related

- [service-resilience § Update message](../infrastructure/service-resilience.md#update-message)
- [persistent-update-message](persistent-update-message.md): store options beyond one App Service
  plan (relevant if the old and new sites in a migration should share one switch; they don't
  need to)
- [azure-tenant-and-subscription](azure-tenant-and-subscription.md): the migration this was
  written for
