# Usage Tracking and Analysis

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-26
**Code:** `m4d/ClientApp/src/composables/useUsageTracking.ts`, `m4d/ClientApp/src/config/usageTracking.ts`,
`m4d/APIControllers/UsageLogController.cs`, `m4d/Controllers/DMController.cs` (`OnActionExecutionAsync`),
`m4d/Controllers/UsageLogController.cs` (admin analysis), `m4d/Utilities/UsageLogWindow.cs`,
`m4d/Utilities/BotUserAgents.cs`, `m4d/Utilities/UsageLogCap.cs`, `m4dModels/UsageLog.cs`, `m4d/Views/Shared/_head.cshtml`,
`m4d/Services/UsageLogExportService.cs`, `m4d/Configuration/UsageLogExportSetup.cs`, `m4d/Services/UsageLogPull.cs`,
`m4d/Utilities/UsageLogTsv.cs`

music4dance records one `UsageLog` row per page view. The data feeds the admin usage-analysis
pages and the per-user `LastActive` / `HitCount` values, which the engagement system uses (see
[visitor-engagement-monetization](../pages/visitor-engagement-monetization.md)). There are two
recording paths, and a feature flag picks one.

## Two recording paths

| | Server-side (legacy) | Client-side |
| --- | --- | --- |
| Where | `DMController.OnActionExecutionAsync` on every MVC action | `useUsageTracking()` composable, initialized by `MainMenu.vue` |
| Enabled when | `UsageLogging` flag on **and** `ClientSideUsageLogging` off | `ClientSideUsageLogging` flag on |
| Identity | `usageId` cookie | `usageId` in `localStorage` |
| Works with edge-cached pages | No | Yes |
| Bot filtering | `SpiderManager.CheckAnySpiders` (see [bot-and-abuse-defense](../security/bot-and-abuse-defense.md)) | In the browser: user-agent patterns (`bot`, `crawl`, `spider`, `slurp`, `headless`, `phantom`, `puppeteer`, `selenium`, `webdriver`), `navigator.webdriver`, and automation globals. On the server: the request's `User-Agent` against `BotUserAgents.IsBot` (see [Batch endpoint](#batch-endpoint)) |
| Skips writes when the DB is down | Yes | Yes (writes go through the background queue) |

The client-side path exists so that tracking keeps working if anonymous pages are ever cached at
the edge. Cached responses never reach `OnActionExecutionAsync`. Azure Front Door is not deployed
today (see [plans/front-door-caching](../plans/front-door-caching.md)), and turning
`ClientSideUsageLogging` on is a prerequisite for that plan. When the flag is on, the server path
returns early, before setting any tracking cookie. **Rollback** is to turn the flag off in App
Configuration; server-side tracking resumes on the next request.

`_head.cshtml` disables client-side tracking (`menuContext.useClientSideTracking = false`) for
paths under `/admin/`, `/identity/` and `/api/`. The same exclusion suppresses the engagement
prompts.

## Client-side flow

1. On page load, `MainMenu.vue` calls `useUsageTracking()` using the settings from
   `menuContext.usageTracking`. Those come from the `UsageTracking` section of `appsettings.json`:
   `Enabled`, `AnonymousThreshold` (3), `AnonymousBatchSize` (5), `AuthenticatedBatchSize` (1)
   and `MaxQueueSize` (100).
2. If the visitor looks like a bot, nothing happens.
3. It loads or creates `usageId` (a random UUID), the event queue and the visit count, all in
   `localStorage`. If `localStorage` is unavailable, it uses the fixed fallback ID
   `00000000-0000-0000-0000-000000000001` and a visit count of 0, so anonymous batches never
   send. A random per-page UUID would be meaningless in this multi-page app.
4. It appends the page-view event to the queue. The queue is trimmed to `MaxQueueSize`.
5. **Sending:**
   - Authenticated visitors send every event immediately (threshold 1, batch 1).
   - Anonymous visitors queue until their third page, then send in batches of 5. This
     deliberately ignores single-page bounces.
6. **On unload** (`visibilitychange` to hidden, or `pagehide`): remaining queued events go out by
   `navigator.sendBeacon`. Where the Navigation API exists, a same-origin navigation that loads
   another document sets a flag that skips this send, so the queue keeps building across
   internal page loads. Same-document navigations (`history.replaceState` and `pushState`, which
   `useUrlQuerySync` calls on every filter change, and hash links) and downloads don't set it:
   the page stays, so its queue must still go out when the visitor leaves. Browsers without the
   Navigation API send on every unload.

Every send is `sendBeacon` to `POST /api/usagelog/batch`, as `FormData` containing `events`
(JSON) and `__RequestVerificationToken` (taken from `menuContext.xsrfToken`).

## Batch endpoint

`api/UsageLogController.LogBatch`:

1. **Drops bots.** The browser's check doesn't stop a rendering farm that runs the page's script,
   or a client that posts here directly, so for an anonymous request the endpoint checks the
   request's own `User-Agent` header with `BotUserAgents.IsBot`: anything
   `SpiderManager.IsCrawler` calls a crawler (an empty agent, the configured
   `Configuration:BotFilter` lists, `SpiderManager.KnownCrawlerFragments`, the crawlers named in
   CrawlerThrottle's `AgentLimits`, our own tools in `SpiderManager.OwnToolFragments`), or a generic automation fragment such as `headless` or
   `webdriver` (`BotUserAgents.GenericFragments`). It doesn't add to the bot report. A bot gets
   `202` and nothing is written, so it learns nothing. This runs before the antiforgery check, so
   bots don't log warnings. Signed-in requests skip it, as search logging does: bots don't sign
   in, and the lists can match a real browser build.
2. **Validates antiforgery explicitly**, with `IAntiforgery.ValidateRequestAsync`, and logs a
   Warning on failure: whether the antiforgery cookie and the form token were present, the content
   type, and whether the user was authenticated. It doesn't use `[ValidateAntiForgeryToken]`,
   because that attribute fails silently. See [History](#history).
3. Rejects empty input, bad JSON, or more than 100 events, each with `400`.
4. **Caps volume** for anonymous requests (`UsageLogCap`): at most
   `UsageTracking:MaxEventsPerIdPerDay` (500) events per `UsageId` and
   `UsageTracking:MaxEventsPerIpPerDay` (2,000) per client address in a UTC day. The address is
   the visitor's (`CF-Connecting-IP`, through `CloudflareClientIpMiddleware`); an IPv6 client is
   counted by its /64, so rotating addresses inside one doesn't reset the count. Events past a
   cap are dropped, the request still gets `202`, and one Warning is logged per id or address
   per day (an IPv4 address without its last octet). The address is checked first, and an event
   counts against both caps only when both admit it: one runaway tab doesn't use up a shared
   address's allowance, a busy address doesn't push its visitors' ids toward their cap, and an
   address over its cap creates no id counters (the id is client-supplied). The id is counted as
   it will be stored, clipped to `UsageLog.UsageIdLength`; a blank one is capped by address only.
   The counters are in the cap's own `MemoryCache`, limited to 200,000 entries; past that, new
   counters aren't kept and their events are let through, so a flood can't grow memory. They're
   per instance and reset on a restart. The caps are read on each request, so an App
   Configuration change applies at once, and `0` turns a cap off. Signed-in requests aren't
   capped. The numbers come from the full-history classification
   ([usage-log-scaling § C2 results](../plans/usage-log-scaling.md#c2-results-2026-12-26)): 500 a
   day per id would have dropped only four scrapers, 1.2% of the client-side era's rows, and the
   busiest address in the request log for 2026-12-20 to 12-26 sent 46 batches in a day (at most
   about 230 events).
5. Enqueues a background task (`IBackgroundTaskQueue`) that inserts the rows and, for an
   authenticated user, sets `LastActive` and adds the event count to `HitCount`. Each row's
   `UserName` is the signed-in user (null when anonymous) and its `UserAgent` the request's
   header. The event's own `userName` and `userAgent` fields are ignored, since a client can
   claim anything in them. `Date` is the event's timestamp, or the server's current time when a
   fast client clock puts the timestamp in the future.
6. Returns `202 Accepted` immediately. This is fire-and-forget: the client never learns the outcome.

## Data model

`UsageLog`:

- `Id`
- `UsageId`: the tracking GUID, indexed
- `UserName`: indexed
- `Date`: the client's event time, indexed (`IX_UsageLog_Date`, since 2026-12-25)
- `Page`: the path
- `Query`: the query string
- `Filter`: the serialized `SongFilter`, if any
- `Referrer`
- `UserAgent`

`UsageSummary` is the per-`UsageId` aggregate used by the analysis pages.

## Analysis pages

`/UsageLog/*` (`siteAdmin` role), in `m4d/Controllers/UsageLogController.cs`:

| Action | What it shows |
| --- | --- |
| `Index(botFilter, days)` | High-use tracking IDs (more than 5 hits in the window) |
| `Pages(useBaseUrl, userHitFilter, pageType, botFilter, days)` | Page popularity by unique users. Defaults: other (non-song) pages, base URL, multi-hit users (counted within the window), bots excluded |
| `PageLog(page, exactMatch, days)` | Rows for one page. `/song/details/{id}` pages are enriched with the song's title and artist |
| `DayLog(day)` | Raw rows for one UTC day: 0 is today, -1 yesterday |
| `UserLog(user)`, `IdLog(usageId)` | Raw rows by user or by tracking ID. Both columns are indexed, so these read only the matching rows and aren't windowed |

**Windows.** Every page except `UserLog` and `IdLog` reads a date window: the last 7, 30 (the
default), 90 or 365 days, or everything outside Production. `UsageLogWindow.IdRange` turns the
window into the smallest and largest `Id` of the rows dated in it, with one seek on
`IX_UsageLog_Date` (which holds `Id` as its row locator, so it covers the query). Each query then
adds `Id >= @lo` (and, for `DayLog`, `Id <= @hi`) to its own `Date` condition and reads only that
clustered range. The range is exact, including rows that waited days in a visitor's queue and
were written long after their `Date`.

The seek carries an index hint, `WITH (INDEX(IX_UsageLog_Date))`, and it's needed. Without it SQL
Server may answer `MIN(Id) WHERE Date >= @from` by reading the clustered index in `Id` order until
a row matches, costed as though matching rows were spread evenly. They're all at the end, so
that plan reads nearly the whole table: on a 300,000-row LocalDB copy it read 13,244 pages
instead of 72. The two summary queries also carry `OPTION (RECOMPILE)`, because the best plan
for a week (a seek on the Date index) is the wrong one for a year (the clustered range).

**Limits.** Commands time out after 60 seconds. The two summary queries (`Index`, `Pages`) never
run concurrently, and after one fails, they pause for 15 minutes; the page says so and offers
**Retry Now** (`ResetCooldown`, a POST). Nothing is cached.

Bot filtering in these queries is a SQL `LIKE` against `BotUserAgents.Fragments` (the generic
fragments and `SpiderManager.KnownCrawlerFragments`). The configured lists and `AgentLimits` only
apply at write time. Rows written since that check went in hold no known bots; the filter matters for older
rows. How to read the results, and the indexes worth adding locally, are in
[runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md).

## Export to blob storage

New rows are copied to blob storage every night, for local analysis and as the permanent
archive. Production keeps 13 months; the files keep everything. Planned in
[plans/usage-log-scaling](../plans/usage-log-scaling.md) (B2, step 4).

- **What:** `UsageLogExportService`, a hosted service registered only when
  `UsageLog:ExportContainer` is set. It runs 10 minutes after the app starts and then every day
  at 10:00 UTC.
- **Where:** container `usage-logs` in `m4dlogs`, as
  `daily/usage-<yyyy-MM-dd>-<firstId>-<lastId>.tsv.gz` (the run's UTC date). `firstId` is one
  past the previous file's `lastId`, not the first row's `Id`, so the files' ranges touch end to
  end even across an identity jump, as the archive's do: a gap between them is a missing file,
  and the local pull stops there. The one-time
  backfill of everything through `Id` 5,384,553 is in `archive/`, one file per month
  ([runbooks/usage-log-archive](../runbooks/usage-log-archive.md)). The format is in
  [runbooks/analyze-usage-logs § File format](../runbooks/analyze-usage-logs.md#file-format).
- **No state.** The watermark is the highest last `Id` in the container's file names, `archive/`
  included, so a missed or failed night is caught up by the next run. It reads `MAX(Id)`, waits
  a minute (so an insert that already took an `Id` below it has committed), then reads the rows
  above the watermark by clustered range, 5,000 at a time: a run reads only the new rows. A file
  holds at most 100,000 rows. Each chunk is written into the gzip stream as it's read, so a run
  holds one chunk's rows and the compressed file (a few MB) in memory, not the whole file's rows:
  the B1 plan is short of memory.
- **Never replaces a file** (the upload is conditioned on the name not existing), and no
  lifecycle rule deletes them. If another instance wrote the same name first, the run stops; the
  next run starts after that file. Two instances could still write overlapping ranges; loading
  skips the `Id`s it already has.
- **Retention.** After each nightly run's export (not the run at startup, which can come at a
  busy time), `TrimAsync` deletes rows dated more than `UsageLog:RetentionMonths` (13) months
  ago. It only deletes rows that are in a file. `ExportedThrough` takes the files' ranges in
  order from `Id` 1 and stops at the first gap. If there is one, it logs `[UsageExport] The files
  skip Id N` and keeps every row past the gap until it's filled. It picks the oldest 500 rows at
  a time from the Date index (hinted, as for the windows), so a late-sent row with an old `Date`
  is found, and the newer rows are never scanned. Each row deleted costs a random page read in
  `IX_UsageLog_UsageId`, which the S0 manages about 100 times a second
  ([runbooks/usage-log-purge](../runbooks/usage-log-purge.md)). So it waits at least as long as
  each batch took (and at least a second) before the next, and stops after 45 minutes; the next
  night carries on. Each night logs `[UsageExport] Trimmed N rows dated before <date> in B
  batch(es)`. The purge cut at a month boundary (the start of November 2025), so the first
  nights catch up on most of a month of crawler-era rows, about 400,000 of November's 431,000.
  At about 9 s a batch with its wait, a night deletes about 150,000, so that takes three or four
  nights. After that, until about March 2027, it deletes the day 13 months back: 21,000 a night
  through December, 41,000 through January (the archive's monthly counts), then a few hundred.
- **Failures** are a `[UsageExport] Export or trim failed` warning, retried at the next run. A
  failed export skips that night's trim. Each run logs
  `[UsageExport] Exported N rows in F file(s), through Id X` or `Nothing new past Id X`.
- **Reading it:** `fetch_logs.py usage` downloads new files into `local/logs/usage/`, and the
  local Backup & Restore page's **Pull usage from production** loads them
  ([runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md#saving-and-loading-usage-data)).

| Key | Default | Notes |
| --- | --- | --- |
| `UsageLog:ExportContainer` | none | `https://m4dlogs.blob.core.windows.net/usage-logs`, `Production` label only. Unset, nothing is exported. Read at startup |
| `UsageLog:RetentionMonths` | 13 | Production only (it takes effect only where the export runs). Rows older than this are deleted once exported; 0 keeps every row. Anything but a whole number keeps every row and prints `[UsageExport] WARNING: rows kept indefinitely, ...` at startup. Read at startup |
| `UsageLog:PullContainer` | `https://m4dlogs.blob.core.windows.net/usage-logs` | Local only: where the pull lists and downloads |
| `UsageLog:LocalFolder` | `local/logs/usage` beside `m4d/` | Local only: where the pull looks for files first, and downloads to |

A bad `ExportContainer` turns the export off with `[UsageExport] WARNING: export disabled, ...`;
when it's on, startup prints `[UsageExport] New usage rows copied nightly to ...; rows older
than 13 months deleted once exported`.

**One-time setup** (PowerShell, as an Owner of `m4d-Web`). The container already exists (the
archive is in it). Only production sets the key, so the test site and local runs never write
to the archive. It takes effect at the next restart or deploy:

```powershell
$app = az webapp identity show -n msc4dnc -g m4d-Web --query principalId -o tsv
$account = az storage account show -n m4dlogs -g m4d-Web --query id -o tsv
az role assignment create --assignee-object-id $app --assignee-principal-type ServicePrincipal `
  --role "Storage Blob Data Contributor" `
  --scope "$account/blobServices/default/containers/usage-logs"
az appconfig kv set -n music4dance --label Production --key UsageLog:ExportContainer `
  --value https://m4dlogs.blob.core.windows.net/usage-logs --yes
```

After the restart, the app log shows the first run's `[UsageExport]` line about 10 minutes
later, and `az storage blob list --account-name m4dlogs -c usage-logs --prefix daily/
--auth-mode login -o table` lists the file.

## Privacy

`usageId` is a random GUID in `localStorage` (client path) or a cookie (server path). It isn't
derived from personal data. Rows for signed-in users do carry `UserName`.

## Tests

- `m4d/ClientApp/src/composables/__tests__/useUsageTracking.test.ts`: ID persistence, bot
  detection, the queue and its trimming, threshold and batch logic, the `FormData` token, and
  `sendBeacon`.
- `m4d.Tests/APIControllers/UsageLogApiControllerTests.cs` (and
  `UsageLogApiControllerTests_Clean.cs`, which looks like a near-duplicate worth consolidating):
  validation, enqueueing, authentication detection, the bot check, the cap (an anonymous id over
  it is answered `202` with nothing queued; a signed-in user isn't capped), and that rows take
  the user and user agent from the request.
- `m4d.Tests/Utilities/UsageLogCapTests.cs`: the per-id and per-address caps, that an event
  refused by either cap doesn't count against the other, that an address over its cap creates no
  id counters, the id clipped to its stored length, the UTC-day reset (with the clock years away
  from the real date), `0` turning a cap off, and the IPv6 /64 key.
- `m4d.Tests/Utilities/UsageLogWindowTests.cs` (`IdRange`, including late-sent rows; it runs on
  the in-memory provider, so not the hinted SQL, which was checked by hand on LocalDB) and
  `m4d.Tests/Services/UsageLogExportTests.cs` (the export, the trim and `ExportedThrough`, and
  the local pull),
  and `m4d.Tests/Utilities/BotUserAgentsTests.cs`. These use the `DanceMusicTester`
  integration pattern from [testing-patterns](../dev-testing/testing-patterns.md).

## Known issues

- **No user opt-out.** An earlier version of this doc claimed a `usageTrackingOptOut` switch; it
  doesn't exist.
- **`m4d/APIControllers/UsageLogApiController.cs` is an empty file.**

## Future improvements

- **Fix the known issues above:** delete the empty file.
- **A user opt-out**, if it's ever wanted. Add it to the composable, and make it honor Do Not Track
  or Global Privacy Control.
- **Playwright coverage** of the Navigation API and unload behavior.
- **Offline queueing and session-level aggregation**, to send fewer, larger events.
- **A health signal** for the background task queue.

## History

- 2025-01: Client-side tracking built: the composable, the batch endpoint, and the
  `ClientSideUsageLogging` flag. It shipped turned off.
- 2026 (date unrecorded): Usage analysis pages added (`Pages`, `PageLog`, bot and hit filters,
  song enrichment). No schema change was needed.
- 2026-09-03: `LogBatch` switched from `[ValidateAntiForgeryToken]` to explicit validation with
  logging, after a recurring, unexplained `400` rate in the 4xx tracker. The built-in filter never
  logs, so the cause was invisible. `SuggestionController` got the same treatment on 2026-09-14.
- 2026-12-22: The admin pages timed out in production on a 5.3 M-row table. Every query now reads
  a date window found by an `Id` binary search, with a 60-second timeout. `LogBatch` drops bots by
  the request's `User-Agent` and stores that header and the signed-in user instead of the
  client's claims, and dates no event in the future. `BotUserAgents`, built on `SpiderManager`'s crawler
  list, replaces the admin pages' own pattern list. The unload send no longer stops after a `replaceState`.
- 2026-12-25: The whole table was archived to `usage-logs/archive/`, and rows older than 13
  months were deleted from production (3.9 to 1.95 GB).
- 2026-12-26: `UsageLogExportService` (nightly export to `usage-logs/daily/`), **Pull usage from
  production** and **Keep Ids** on the local Backup & Restore page, and `fetch_logs.py usage`.
- 2026-12-26: 13-month retention in the nightly export (`UsageLog:RetentionMonths`), and the
  admin pages' windows found by a seek on `IX_UsageLog_Date` instead of the `Id` binary search.
- 2026-12-26: `LogBatch` caps anonymous events at 500 a day per `UsageId` and 2,000 per client
  address (`UsageLogCap`), sized from the classification of the full history. That closed the
  "no rate limiting" known issue.
- 2026-09-14: **Root cause of those 400s.** Persisted Warning logs showed 20 of 24 failures were
  "required antiforgery cookie ... is not present" with the form token present. The token itself
  was fine; the cookie was missing. The mechanism:
  - The antiforgery cookie was a *session* cookie, cleared when the browser closes.
  - The anonymous HTML that embeds the matching token is served with
    `Cache-Control: public, max-age=300` and survives a browser restart in the disk cache.
  - So a reopened, cached page offers a token with no cookie to match.

  It wasn't `sendBeacon`-specific: suggestion lookups failed the same way. It wasn't a CDN either,
  since Front Door was never deployed. **Fix:** `AddAntiforgery(o => o.Cookie.Expiration =
  TimeSpan.FromDays(1))`, matching the identity cookie. The explicit logging stays, to confirm
  the fix.
- 2026-12-06: **The one-day cookie was itself a cause.** Unlike the sliding identity cookie,
  the antiforgery cookie is set only when a new token is minted, so it expired 24 hours after it
  was set even for an active visitor. The request log showed it: a signed-in admin's
  `.AspNetCore.Antiforgery…` cookie vanished between two requests 20 minutes apart while every
  other cookie stayed, and a form loaded before that failed. The lifetime is now a year (Django's
  CSRF default). Some "cookie gone" failures in the triage tables, such as 2026-12-01, may be
  this rather than a dropped session cookie.
- 2026-10-01: Consolidated from `client-side-usage-logging.md`, `usage-log-analysis-plan.md` and
  `server-side-testing-analysis.md`.

## Related

- [runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md)
- [visitor-engagement-monetization](../pages/visitor-engagement-monetization.md): consumer of `HitCount` and engagement levels
- [bot-and-abuse-defense](../security/bot-and-abuse-defense.md): `SpiderManager`, and the 4xx tracker that surfaced the antiforgery failures
- [hosting-and-identity](../infrastructure/hosting-and-identity.md): cache-control headers and antiforgery cookie lifetime
- [plans/front-door-caching](../plans/front-door-caching.md)
