# Usage Tracking and Analysis

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-27
**Code:** `m4d/ClientApp/src/composables/useUsageTracking.ts`, `m4d/ClientApp/src/config/usageTracking.ts`,
`m4d/APIControllers/UsageLogController.cs`,
`m4d/Controllers/UsageLogController.cs` (admin analysis), `m4d/Utilities/UsageLogWindow.cs`,
`m4d/Utilities/BotUserAgents.cs`, `m4d/Utilities/UsageLogCap.cs`, `m4dModels/UsageLog.cs`, `m4d/Views/Shared/_head.cshtml`,
`m4d/Services/UsageLogExportService.cs`, `m4d/Configuration/UsageLogExportSetup.cs`, `m4d/Services/UsageLogPull.cs`,
`m4d/Utilities/UsageLogTsv.cs`, `scripts/usage-log-classify.py`

music4dance records one `UsageLog` row per page view. The data feeds the admin usage-analysis
pages and the per-user `LastActive` / `HitCount` values, which the engagement system uses (see
[visitor-engagement-monetization](../pages/visitor-engagement-monetization.md)). Page views are
recorded in the browser and sent to a batch endpoint; the server records nothing on its own.

## Recording

- **Where:** the `useUsageTracking()` composable, initialized by `MainMenu.vue`, sends events to
  `POST /api/usagelog/batch`.
- **Identity:** a `usageId` in `localStorage`. The server sets no tracking cookie.
- **Edge-cached pages count.** A page the Cloudflare edge cache serves never reaches the app, but
  its script still runs and records the view. That's why recording moved to the browser: a
  response that sets a cookie can't be cached, and the old server-side `Usage` cookie did.
- **Bot filtering:** in the browser, user-agent patterns (`bot`, `crawl`, `spider`, `slurp`,
  `headless`, `phantom`, `puppeteer`, `selenium`, `webdriver`), `navigator.webdriver` and
  automation globals. On the server, the request's `User-Agent` against `BotUserAgents.IsBot`,
  and daily caps (see [Batch endpoint](#batch-endpoint)).
- **Database down:** writes go through the background queue and are skipped.
- **Off switch:** `UsageTracking:Enabled` (default `true`). Off, `menuContext.usageTracking`
  tells the composable to do nothing. There is no feature flag.

`_head.cshtml` turns tracking off (`menuContext.useClientSideTracking = false`) for paths under
`/admin/`, `/identity/` and `/api/`. The same exclusion suppresses the engagement prompts.

Until 2026-12-26 a second, server-side path in `DMController.OnActionExecutionAsync` could record
instead, behind the `UsageLogging` and `ClientSideUsageLogging` flags. It wrote nearly all of the
5.2 million crawler-era rows (see [What the history holds](#what-the-history-holds)) and was
removed; see [History](#history).

## What the log measures

The usage log is an **engagement sample, not a page-view count**. In December 2026 it got about
600 rows a day (200 to 600) while the request log showed thousands of people's page views. Nothing
is rejected; browsers simply send rarely. On 2026-12-21 the batch endpoint got 166 `POST`s, all
`202`, against 2,238 clients the traffic analyzer called "People (likely)":

| Pages from the server | Clients | Page views | Batches sent |
| --- | ---: | ---: | ---: |
| 0 (every page came from the Cloudflare edge cache) | 821 | – | 19 |
| 1 | 604 | 604 | 9 |
| 2 | 748 | 1,496 | 12 |
| 3–4 | 41 | 125 | 7 |
| 5 or more | 24 | 581 | 126 |

- **The anonymous threshold, by design.** An anonymous browser sends nothing until its third page
  view ever (`AnonymousThreshold` 3), to leave out single-page bounces. Most people arrive from a
  search engine and view one or two pages, so most visits are never recorded.
- **The edge cache hides views from the request log, not from usage logging.** The 821 clients
  with no server pages still had their views counted here. Real people traffic is higher than the
  request log shows.

For raw people traffic, the request log (the daily traffic digest) is the better source.
Lowering `AnonymousThreshold` to 1 would record most visits: a configuration change in the
`UsageTracking` section, at 5 to 8 times the volume (on 12-21, 3,000 to 5,000 rows a day, or
about 2 million rows and 1.4 GB a year, within the 13-month retention). See
[Future improvements](#future-improvements).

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
   ([Classification, 2026-12-26](#classification-2026-12-26)): 500 a
   day per id would have dropped only four scrapers, 1.2% of the browser era's rows, and the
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

`UsageSummary` is a row of the High Usage page: one per signed-in user, combining every `UsageId`
they used, or one per `UsageId` that never signed in. Signed-out hits count for the user with the most
hits on the same `UsageId` within the window and bot filter. The exception is the fallback id that
every browser without `localStorage` sends, whose signed-out hits stay anonymous.

## What the history holds

The table goes back to 2024-03-07. On 2026-12-22 it held 5.35 million rows and 3.9 GB, 90% of
the database. The growth rate, from the dates at every 200,000th `Id`:

| Period | Rows | Rows a day | What was recording |
| --- | --- | --- | --- |
| 2024-03-07 to 2025-08-16 | 1.4 M | ~2,700 | The server-side path |
| 2025-08-16 to 2026-02-23 | 3.6 M | ~21,000 (about 44,000 in January 2026) | The server-side path, during the crawler surge ([bot-load-and-public-page-rendering](../plans/bot-load-and-public-page-rendering.md)) |
| From 2026-02-24 | 0.14 M by 2026-12-22 | ~470 | The browser (daily rows fell from about 11,000 to about 600 that day) |

Everything is archived in blob storage ([Export to blob storage](#export-to-blob-storage)), and
production keeps 13 months. `scripts/usage-log-classify.py` classifies the whole archive from
the files in `local/logs/usage/`, with no database: user-agent groups (`classify_agent` from the
analyze-traffic skill, plus an `old-chrome` group for a Chrome build 6 or more releases behind
the row's date, and a count of agents containing one of `BotUserAgents.GenericFragments`), hits
per id per day, the heaviest ids, and what a per-id cap would drop. It takes about 80 seconds
([runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md)). Rerun it before tuning the
caps.

### Classification, 2026-12-26

All 35 files: Ids 1 to 5,384,781, no gaps, 5,351,099 rows.

**The server-side era (2024-03-07 to 2026-02-23), 5.21 M rows:**

- **4.60 M rows (88%) are a `UsageId` with exactly one hit that day.** Crawlers didn't keep the
  `Usage` cookie, so every request got a new id. That's what filled the table.
- By group: 1.67 M old Chrome (1.47 M of them from 2025-08 to 2026-02, the rendering farms),
  1.53 M current browsers, 1.48 M AI crawlers (1.06 M of them in January 2026), 0.28 M search
  engines, 0.16 M scripts and HTTP libraries. 1.52 M rows had a generic bot word in the agent;
  the server path's filter (`SpiderManager.CheckAnySpiders`) let them all in.

**The browser era (from 2026-02-24), 143,658 rows from 9,433 ids:**

- **Every row has a browser user agent.** No search engine, AI crawler, SEO tool, script, empty
  agent or generic bot word: the browser-side check stops everything that says what it is.
  136,810 rows are current browsers and 6,848 (549 ids) are old Chrome.
- **The fallback id `00000000-0000-0000-0000-000000000001` never appears**, in either era, so
  `localStorage` has always been there.
- About 15% of rows are signed in.
- Hits per id per day look like people. Most id-days have 2 to 25 hits; 77 have more than 100,
  13 more than 250 and 4 more than 500.
- The agents shared by the most one-batch ids are the frozen iOS Safari and Android
  (`Android 10; K`) strings, which every phone of that kind sends. They aren't a farm.
- **What gets through is a handful of clients in browser clothing:**

  | Id | What | Rows |
  | --- | --- | ---: |
  | `e83e7245` | Chrome 12x (25 releases old), `/song/index` only, on 2026-05-06 | 1,346 in one day |
  | `aa7a3b42`, `b6ad4330` | Internet Explorer 11 agent, 241 and 256 distinct pages, on 2026-05-28 | 905 each, in one day |
  | `8355e49a` | 2,087 distinct pages in 14 days, 200 to 530 a day in August 2026 | 2,354 |
  | `f26d5fc7` | `/song/filterSearch` over 107 days (about 52 a day): a heavy user or a scheduled script | 5,607 |

  Before 2026-12-22 the stored agent was the one the client claimed, so the IE 11 rows may not
  be what the clients really sent.

**What a per-id daily cap would have dropped** in the browser era:

| Cap per id per day | id-days over it | ids | Rows dropped |
| ---: | ---: | ---: | ---: |
| 100 | 77 | 47 | 7,765 (5.4%) |
| 200 | 17 | 13 | 4,045 (2.8%) |
| 250 | 13 | 9 | 3,334 (2.3%) |
| 500 | 4 | 4 | 1,687 (1.2%) |
| 1,000 | 1 | 1 | 346 (0.2%) |

So the 500 a day the batch endpoint caps at catches the first three rows of the table above (and
one day of `8355e49a`), leaves `f26d5fc7` alone, and touches no one who looks like a person. The
usage log has no IP address, so the per-address cap was sized from the app request log.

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
rows. The comparison is `LOWER(ISNULL([UserAgent], '')) COLLATE Latin1_General_BIN2`, so a row
with no user agent isn't a bot. On the S0 the 30-day summary took 14 s with the default
collation, 1.4 s with BIN2 and 0.16 s with no bot filter. How to read the results, and the indexes worth adding locally, are in
[runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md).

## Export to blob storage

New rows are copied to blob storage every night, for local analysis and as the permanent
archive. Production keeps 13 months; the files keep everything.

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
- **Statistics.** Each nightly trim ends with `UPDATE STATISTICS dbo.UsageLog`, logged as
  `[UsageExport] Updated statistics`, even when it deleted nothing or a batch failed. If the
  update itself fails, it warns and the next night retries. Without it, the next admin query rebuilds the stale
  statistics itself before it runs. After the 2026-12-25 purge that exceeded the 60 s command
  timeout, which cancelled the rebuild, so `/UsageLog` kept failing until they were updated by
  hand.
- **Failures** are a `[UsageExport] Export or trim failed` warning, retried at the next run. A
  failed export skips that night's trim. A failed trim batch is its own warning,
  `[UsageExport] Trim batch N failed after R rows … in B batch(es)`: the batches before it stay
  deleted, and the statistics are still updated. Each run logs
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

`usageId` is a random GUID in `localStorage`. It isn't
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
- **Record one- and two-page visits?** Lowering `AnonymousThreshold` from 3 to 1 would make the
  log count most people's visits instead of an engagement sample, at 5 to 8 times the volume
  (see [What the log measures](#what-the-log-measures)). A configuration change; undecided.
- **Playwright coverage** of the Navigation API and unload behavior.
- **Offline queueing and session-level aggregation**, to send fewer, larger events.
- **A health signal** for the background task queue.

## History

- Date unrecorded (the oldest row kept is from 2024-03-07): server-side recording in
  `DMController.OnActionExecutionAsync`, behind the `UsageLogging` flag, with a `Usage` cookie
  for the id.
- 2025-01: Client-side tracking built: the composable, the batch endpoint, and the
  `ClientSideUsageLogging` flag. It shipped turned off.
- 2026-02-24: `ClientSideUsageLogging` turned on in production. Daily rows fell from about
  11,000 to about 600.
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
- 2026-12-26: The server-side path removed: the block in `DMController.OnActionExecutionAsync`,
  the `Usage` cookie, and the `UsageLogging` and `ClientSideUsageLogging` flags. The browser is
  the only path, and `UsageTracking:Enabled` is the off switch. This completed the usage-log
  scaling plan (windowed admin pages, the archive and nightly export, 13-month retention,
  server-side filtering and caps), whose lasting content is folded into this doc; git history
  has the plan.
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
