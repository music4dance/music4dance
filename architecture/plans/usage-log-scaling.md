# Usage Log at Scale: Admin Pages, Local Copies and Trimming

**Type:** Plan
**Status:** Partially implemented (steps 0 to 6 done, step 7 built; the owner's decisions recorded 2026-12-22, see [Decisions](#decisions))
**Last verified:** 2026-12-26
**Code:** `m4d/Controllers/UsageLogController.cs` (admin pages), `m4d/Utilities/UsageLogWindow.cs`, `m4d/APIControllers/UsageLogController.cs`
(batch endpoint), `m4d/Controllers/DMController.cs` (legacy server-side path), `m4d/Utilities/UsageLogTsv.cs`,
`m4d/Areas/Admin/Controllers/BackupsController.cs` (local loaders), `m4d/Services/UsageLogExportService.cs` (export and retention), `m4d/Services/LogFileUploader.cs`,
`.claude/skills/analyze-logs/fetch_logs.py`, `scripts/usage-log-classify.py` (C2)

The `/UsageLog` admin pages time out in production, and the local-analysis route described in
[runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md) has a TODO where the export
step should be, so it never happens. This plan covers three things:

- **A.** Make the admin pages usable no matter how big the table gets.
- **B.** Make getting production usage rows into the local database a one-click, incremental step.
- **C.** Trim what's there, and stop recording bot traffic in the first place.

How usage is recorded today is in [usage-tracking](../observability/usage-tracking.md).

## Recommendation in brief

1. **Bound every admin query to a time window** (A1), found by seeking the clustered `Id` key, and
   drop the command timeout from 1,000 s to 60 s. That fixes the pages even before anything is
   deleted.
2. **Archive the old rows to blob storage and delete them from production** (C1). About 97% of the
   table predates client-side logging and is mostly crawler traffic from the server-side era. It's
   90% of the database.
3. **Have the app export new rows to blob storage every night** (B2), next to the request logs it
   already copies. The Mac mini's daily job downloads them, and a **"Pull usage from production"**
   button on the local Backup & Restore page loads whatever is new. The same files are the
   archive, kept indefinitely, so B and C share one mechanism.
4. **Filter on the server in the batch endpoint** (C3). Today it trusts the client's bot check
   completely.
5. **Remove the legacy server-side logging path** (C4).

## What the data looks like (measured 2026-12-22)

Measured on production with catalog views and clustered-key seeks only. A 1% `TABLESAMPLE` and a
50,000-row aggregate both timed out after 2 to 2.5 minutes, so the S0 can't afford anything
heavier, even for diagnostics.

| Measure | Value |
| --- | --- |
| Database | `music4dance_db`, Standard S0 (10 DTU), 4.3 GB used |
| `UsageLog` | 5,350,156 rows, 3,901 MB (data and indexes), about 730 bytes a row |
| Indexes | clustered `PK_UsageLog` (`Id`), `IX_UsageLog_UsageId`, `IX_UsageLog_UserName`; nothing on `Date` |
| Next largest table | `Searches`, 444,015 rows, 145 MB |
| Date range | 2024-03-07 to today |

The growth rate, taken from the dates at every 200,000th `Id`:

| Period | Rows | Rows a day | What was recording |
| --- | --- | --- | --- |
| 2024-03-07 to 2025-08-16 | 1.4 M | ~2,700 | Server-side path (`DMController`) |
| 2025-08-16 to 2026-02-01 | 3.6 M | ~21,000 (about 44,000 in January 2026) | Server-side path, during the crawler surge |
| 2026-02-24 to 2026-12-22 | 0.14 M | ~470 | Client-side path (`ClientSideUsageLogging` on; daily rows fell from about 11,000 to about 600 on 02-24, see [C2](#c2-results-2026-12-26)) |

So almost the whole table is server-side-era rows. The server path filtered only with
`SpiderManager.CheckAnySpiders`, and the 2025–26 crawler surge (see
[bot-load-and-public-page-rendering](bot-load-and-public-page-rendering.md)) went straight into it.
At today's rate, a year of new rows is about 220,000 rows and 160 MB. That's small enough that
every query in the admin pages is cheap **once the old rows are gone or the queries are windowed**.

Why the pages fail: `Index` runs `GROUP BY UsageId` over all 5.35 M rows with five `NOT LIKE` filters
on `UserAgent`. `Pages` adds a second full `GROUP BY UsageId` as an `IN` subquery. Both read all
3.9 GB on a 10-DTU database that's already busy (see [The rest of the database](#the-rest-of-the-database)).
The 2026-12-04 run held a SQL worker for 1,001 s and then failed, and the static cache that's
supposed to prevent reruns is lost on every restart.

## Why only about 600 rows a day

600 rows a day is far fewer page views than people actually make. The app request log for
2026-12-21 (a full UTC day) shows why. **Nothing is being rejected; browsers simply send
rarely.**

- The batch endpoint got **166 `POST`s, all `202`**, and `/api/antiforgery/token` got 153 `GET`s
  (anonymous visitors fetch a token on their second page).
- The traffic analyzer's "People (likely)" group was **2,238 clients** (IP and user agent). By the
  number of pages each fetched from the server that day:

  | Pages from the server | Clients | Page views | Batches sent |
  | --- | ---: | ---: | ---: |
  | 0 (every page came from the Cloudflare edge cache) | 821 | – | 19 |
  | 1 | 604 | 604 | 9 |
  | 2 | 748 | 1,496 | 12 |
  | 3–4 | 41 | 125 | 7 |
  | 5 or more | 24 | 581 | 126 |

The causes, largest first:

1. **The anonymous threshold is by design.** An anonymous browser sends nothing until its third
   page view *ever* (`AnonymousThreshold` 3; the count lives in `localStorage`). The point was to
   leave out single-page bounces. Most people arrive from a search engine and view one or two
   pages, so most visits are never recorded. On 12-21, 65 clients with three or more pages sent
   133 of the 173 batches.
2. **The edge cache hides views from the request log, not from usage logging.** The 821 clients with
   no server pages got their HTML from the Cloudflare cache. Client-side logging still counts
   those views (that's why it exists), but the request log can't, so real people traffic is
   higher than the request log's 2,806 page views.
3. **A smaller loss in the unload handler.** Where the Navigation API exists, the first
   same-origin `navigate` event sets `isInternalNavigation`, which suppresses the unload send for
   the rest of the page's life. `history.replaceState` and `pushState` fire `navigate` too, and the
   tempo list, tempo counter and advanced search pages update the URL through `useUrlQuerySync` on
   every filter change. So a visitor who changes a filter there and then leaves the site never
   flushes the queue. Those events go out only if the visitor comes back. The fix is one
   condition: set the flag only when `event.destination.sameDocument` is false.

The usage log is an engagement sample, not a page-view count. For raw people traffic, the
request log (the daily traffic digest) is the better source. **Recording one- and two-page visits
too** means lowering `AnonymousThreshold` to 1. That's a configuration change in the `UsageTracking`
section, with no code change. On 12-21 it would have meant on the order of 3,000 to 5,000 rows a
day instead of 600, or about 2 million rows and 1.4 GB a year. That fits within the 13-month
retention, but it's 5 to 8 times the volume. See [Still open](#still-open).

## A. Admin pages

### A1. Window every query (recommended)

Every summary page (`Index`, `Pages`) takes a date range: default the last 30 days, with 7, 90 and
365 to choose from, plus "all" when not in Production. The raw-row pages (`DayLog`, `UserLog`,
`IdLog`, `PageLog`) get the same range, which replaces the flat `Take(5000)` as the main limit.

There's no index on `Date`, and creating one on the current 3.9 GB table would be a heavy
operation on an S0. Instead, the window turns into an `Id` range:

- `Id` is an identity column, so it rises with insert time. A binary search over `Id` (about 23
  clustered seeks for 5 M rows) finds the first row on or after the start date.
- `Date` is the *client's* event time, and an anonymous visitor's queue can wait in
  `localStorage` for days before it's sent. So the search starts a few days earlier (say 3), and
  the query keeps `AND [Date] >= @from` to be exact.
- Every query becomes `WHERE Id >= @lo AND Date >= @from …`: a clustered range scan of the window
  only. A 30-day window today is about 18,000 rows.

Also:

- **Command timeout down from 1,000 s to 60 s.** A runaway query should fail fast, not hold one of
  the S0's few workers for 17 minutes. Keep the `#237` cooldown guard.
- **The "user hit filter" subquery** (`SingleHit` / `MultiHit`) counts hits within the same window,
  not across all of history. That's also the more useful meaning.
- **The static cache** can go once the queries are cheap. If it stays, key it by window.
- **The bot filter** keeps its `LIKE` patterns. On a windowed, already-filtered table they cost
  nothing. Move the pattern list into one shared place with C3's server-side list.
- Each page gets a **"Download TSV"** link for the current window, in the
  [UsageLogTsv](../../m4d/Utilities/UsageLogTsv.cs) format. That's an easy manual export for
  quick looks.

Once C1 has deleted the old rows, add `IX_UsageLog_Date` (~600 inserts a day make its write
cost irrelevant). Done in step 3 on 2026-12-25, on the 2.75 million rows the 13-month retention
keeps for now: 104 MB, 11.5 minutes to build online on the S0. The binary search can then become a plain
seek on `Date`. The runbook's warning that indexes "would slow every insert" dates from the
40,000-a-day era. Step 5 did that: `UsageLogWindow.IdRange` takes the window's exact first and last `Id`
from one seek on the Date index, which needs an index hint (see
[usage-tracking § Analysis pages](../observability/usage-tracking.md#analysis-pages)), and the pages
still read a clustered range.

### A2. Nightly rollup tables (fallback, not needed now)

A background job keeps `UsageDaily(Day, Page, Hits, UniqueIds)` and
`UsageIdDaily(Day, UsageId, UserName, Hits)` up to date from an `Id` watermark, and the pages read
those. Query cost stays flat however long the history gets. It's more code and more tables, and at
600 rows a day A1 is enough. Keep it in reserve in case traffic, or the people share of it, grows
by orders of magnitude.

### A3. Usage out of SQL entirely (considered, not recommended)

Write events to append blobs the way the app request log is written, and do all analysis locally
(DuckDB over the files, or LocalDB). That frees the database completely, but there would be no
usage pages in production, and it's the biggest change of the three. With the table trimmed and
the queries windowed, SQL handles 600 rows a day easily.

## B. Getting the data to the local database

### B1. A direct pull script (quickest, used once for the backfill)

A `dotnet run` file-based script (or a small console project under `tools/`) signs in with your
Entra token, the same way `az` does, and copies rows with `Id > (local max Id)` from production
into LocalDB with `SqlBulkCopy` (`KeepIdentity`). The rows are found by a clustered-key seek, so a
daily pull reads only ~600 rows.

- Pros: about 100 lines, no app change, incremental by construction.
- Cons: needs a SQL firewall rule for your current IP (one exists today, but IPs change) and direct
  production SQL access from the laptop. It's one more thing to remember to run.

### B2. Nightly export to blob storage, pulled from the local admin page (recommended)

**Production side.** A hosted service, `UsageLogExportService`, registered only when
`UsageLog:ExportContainer` is set (the pattern of `AppLog:UploadContainer`; see
[logging-and-diagnostics § App log upload](../observability/logging-and-diagnostics.md#app-log-upload)):

- Runs once a night (and 10 minutes after start, to catch up after downtime).
- Reads rows with `Id > watermark`, in chunks of 5,000 by clustered range, and writes them
  gzip-compressed TSV to container `usage-logs` in `m4dlogs`:
  `daily/usage-<yyyy-MM-dd>-<firstId>-<lastId>.tsv.gz`.
- The **watermark is the highest `lastId` in the blob names**, so there's no state to keep and a
  failed night is caught up on the next run.
- The TSV keeps `Id`. It replaces tabs, carriage returns and newlines in values with spaces,
  because `UsageLogTsv` reads `CsvMode.NoEscape` and a stray tab in a referrer breaks the row.
- No lifecycle rule: the owner chose to keep the archive indefinitely. At ~0.2 GB a year before
  compression, Cool tier costs pennies.

**Local side.** The Backup & Restore page (non-Production only, next to the existing loaders) gets
**Pull usage from production**:

- Lists `usage-logs` blobs whose `lastId` is above the local `MAX(Id)`.
- Downloads and inserts them with `SqlBulkCopy` and `KeepIdentity`, so local `Id`s match
  production, reruns never duplicate, and incremental loads are safe. The existing loaders reset
  `Id` to 0. They get a "keep Id" option, which the pull uses.
- Uses your Entra sign-in through `DefaultAzureCredential`, which needs **Storage Blob Data Reader**
  on `m4dlogs`, the same role `fetch_logs.py` already needs. No SQL firewall rule and no SQL
  credentials.
- Progress shows in the admin task monitor, like the other loaders.

**The Mac mini.** `fetch_logs.py` gets a `usage` source, which downloads new `usage-logs` blobs
into `local/logs/usage/` (only files it doesn't already have, like the other sources), and the
daily job in [daily-traffic-digest-mac-mini](../runbooks/daily-traffic-digest-mac-mini.md) runs
it every morning. The local pull reads from that folder first and goes to blob storage only for
files it doesn't find there, so it also works on a machine the Mac mini doesn't sync to.

**Why B2 over B1:** it's one click, it needs no production SQL access from wherever you happen to
be, it rides the blob storage and sign-in the log tooling already uses, and the same files serve
as the archive that C1 needs before anything can be deleted.

## C. Trimming, and not logging bots

### C1. Archive, then delete the old rows

**One-time backfill and purge** (an operation with a runbook, not a PR):

1. **Restore a point-in-time copy** of `music4dance_db` to the `m4d-sql` server as a temporary
   database (serverless General Purpose, auto-pause). Production isn't touched. The copy costs a
   few cents for the hours it exists.
2. **Export `UsageLog` from the copy** into the same container, one file per month:
   `archive/usage-<yyyy-MM>-<firstId>-<lastId>.tsv.gz`. Use B1's script, pointed at the copy. Check
   that the row counts per file add up to the copy's count. The script is
   `scripts/usage-log-export.cs` and does that check itself; the steps are in
   [runbooks/usage-log-archive](../runbooks/usage-log-archive.md). B2's watermark must take the
   archive's highest `lastId` into account, not only the `daily/` names.
3. **Delete the temporary database.**
4. **Purge production** of rows older than the retention cutoff, in batches:
   `DELETE TOP (5000) FROM dbo.UsageLog WHERE Id < @cutoffId`. That's about 1,050 batches, with a
   pause between them, off-peak, watching DTU. Run it as an admin background job, so it shows in the
   task monitor and can be stopped and resumed, or from the same script.
5. `ALTER INDEX ALL ON dbo.UsageLog REBUILD WITH (ONLINE = ON)`, then add `IX_UsageLog_Date` (A1).

Don't shrink the database file. The DTU model's price includes the space, so shrinking saves
nothing and fragments the indexes. The gain is that the S0's small buffer pool stops being taken
up by old usage pages, and that backups and exports get smaller.

**Ongoing retention.** After each successful nightly export, `UsageLogExportService` deletes rows
with `Id <= watermark AND Date < now - retention`, in the same batches. It never deletes a row that
hasn't been exported. Retention in production is **13 months** (the owner's decision), which
allows year-over-year comparisons on the admin pages. The full history lives in blob storage,
indefinitely, and locally whenever you pull.

### C2. Classify what's there (locally, after the first pull)

Production can't afford a full classification scan, but LocalDB can. After the backfill is
loaded, run a one-off classification over the full history:

- user-agent families, reusing `classify_agent` from
  `.claude/skills/analyze-traffic/analyze_http_logs.py` so usage data and request logs use the
  same groups (search engine, AI crawler, SEO tool, headless, old Chrome, browser)
- hits per `UsageId` per day (rendering farms show up as a few ids with thousands of hits, or as
  thousands of ids with one hit each and a pinned user agent)
- the share of the client path's fallback id `00000000-0000-0000-0000-000000000001`
- all of the above split by era (server-side vs client-side)

The point is to find out what still gets through **today's** client-side path. That decides how
far C3 needs to go. The archive stays raw. Classification is a local filter, not a deletion.

The script is `scripts/usage-log-classify.py`. It streams the TSV files in `local/logs/usage/`
(fetch them with `fetch_logs.py usage`) rather than loading LocalDB, takes about 80 seconds for
the full history, and prints the report. It adds two things to `classify_agent`: an `old-chrome`
group (a Chrome build 6 or more releases behind the row's date) and a count of agents containing
one of `BotUserAgents.GenericFragments`. Rerun it before tuning the caps again.

#### C2 results (2026-12-26)

Run over all 35 files: Ids 1 to 5,384,781, no gaps, 5,351,099 rows.

**The server-side era (2024-03-07 to 2026-02-23), 5.21 M rows:**

- **4.60 M rows (88%) are a `UsageId` with exactly one hit that day.** Crawlers didn't keep the
  `Usage` cookie, so every request got a new id. That's what filled the table.
- By group: 1.67 M old Chrome (1.47 M of them from 2025-08 to 2026-02, the rendering farms),
  1.53 M current browsers, 1.48 M AI crawlers (1.06 M of them in January 2026), 0.28 M search
  engines, 0.16 M scripts and HTTP libraries. 1.52 M rows had a generic bot word in the agent;
  the server path's filter let them all in.

**The client-side era (from 2026-02-24), 143,658 rows from 9,433 ids:**

- **Every row has a browser user agent.** No search engine, AI crawler, SEO tool, script, empty
  agent or generic bot word at all: the browser-side check stops everything that says what it
  is. 136,810 rows are current browsers and 6,848 (549 ids) are old Chrome.
- **The fallback id `00000000-0000-0000-0000-000000000001` never appears**, in either era, so
  `localStorage` has always been there. Nothing to do about it.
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

  Before #507 the stored agent was the one the client claimed, so the IE 11 rows may not be
  what the clients really sent.

**What a per-id daily cap would have dropped** in the client era:

| Cap per id per day | id-days over it | ids | Rows dropped |
| ---: | ---: | ---: | ---: |
| 100 | 77 | 47 | 7,765 (5.4%) |
| 200 | 17 | 13 | 4,045 (2.8%) |
| 250 | 13 | 9 | 3,334 (2.3%) |
| 500 | 4 | 4 | 1,687 (1.2%) |
| 1,000 | 1 | 1 | 346 (0.2%) |

So C3's 500 a day per id catches exactly the four ids in the first three rows of the table
above (only one day of `8355e49a`), leaves `f26d5fc7` alone, and touches no one who looks like a
person. The usage log has no IP address, so the per-IP cap can't be sized from it: use the app
request log for that.

### C3. Filter on the server in the batch endpoint

`POST /api/usagelog/batch` writes whatever the client sends. The only bot check is in the browser,
and a rendering farm that runs the page's script passes it. Changes to `LogBatch`:

1. **Check the request's real `User-Agent` header** with `SpiderManager.IsCrawler`, which already
   combines the BotFilter lists, the known-crawler list (`SpiderManager.KnownCrawlerFragments`)
   and `CrawlerThrottle:AgentLimits` (#504). Fold the admin pages' `BotPatterns` into the same
   place. On a match, return `202` and write nothing, so the client learns nothing. Skip the check
   for signed-in requests, as search logging does: `AgentLimits` can name a real browser build.
2. **Store the request header's user agent,** not `eventDto.UserAgent`. The client can claim
   anything.
3. **Ignore a client-supplied `UserName` on anonymous requests** (the known issue in
   [usage-tracking](../observability/usage-tracking.md#known-issues)).
4. **Cap volume per `UsageId` and per client IP** (`CF-Connecting-IP`, as the rest of the app
   already uses), with an `IMemoryCache` counter: for example 500 events a day per id and 2,000 per
   IP. Past the cap, drop the events and log one Warning per id or IP per day. That also closes the
   "no rate limiting" known issue. C2 supports 500 a day per id (it would have dropped 1.2% of the
   client era's rows, all from four scrapers; see [C2 results](#c2-results-2026-12-26)). Size the
   per-IP cap from the app request log, since the usage log has no IP.
   **Built (step 7)** as `UsageLogCap`, at 500 a day per id and 2,000 per address
   (`UsageTracking:MaxEventsPerIdPerDay` / `MaxEventsPerIpPerDay`). In the request log for
   2026-12-20 to 12-26 the busiest address sent 46 batches in a day, at most about 230 events, so
   2,000 leaves room for shared addresses. An IPv6 client is counted by its /64: the same
   household showed up on several addresses in one /64. Signed-in requests aren't capped. As
   built: [usage-tracking § Batch endpoint](../observability/usage-tracking.md#batch-endpoint).
5. **Optional:** a Cloudflare Transform Rule that adds a request header when `cf.client.bot` is
   true, which the server then honors. Check whether the Free plan allows that field in Transform
   Rules first; it isn't allowed in Cache Rules (see
   [cloudflare-pro-upgrade](cloudflare-pro-upgrade.md)). Not done: C2 found nothing self-declared
   getting through the client path, so the header would only catch bots Cloudflare recognizes
   that already wear a browser agent. Revisit if the cap's Warnings show many of those.

### C4. Remove the legacy server-side path

`ClientSideUsageLogging` has been on in production since February 2026, and the edge cache needs
it. The server-side branch of `DMController.OnActionExecutionAsync`, the `Usage` cookie and the
`UsageLogging` flag are the code that produced the 5 M bot rows. The owner chose to remove them.
That includes the `ClientSideUsageLogging` flag itself, since client-side becomes the only path:
`_head.cshtml` keeps its path exclusions, and `UsageTracking:Enabled` stays as the off switch.

- Delete the server-side block and `GetUsageId` from `DMController`, and the two flags from
  `FeatureFlags`, the appsettings files and the
  [configuration-and-feature-flags](../infrastructure/configuration-and-feature-flags.md) table.
- The flags' App Configuration entries in Production can be deleted after the deploy; an unused
  flag does nothing in the meantime.
- Update [usage-tracking](../observability/usage-tracking.md): "Two recording paths" becomes one,
  and the rollback is `UsageTracking:Enabled` off rather than the flag.
- This removes the flag rollback. After 10 stable months that's acceptable, and the `Usage`
  cookie made pages uncacheable whenever it was set.

## The rest of the database

This isn't part of the usage-log fix, but it showed up while measuring. DTU averaged **66% over
the 48 hours to 2026-12-22, with long stretches at 100%**, so the S0 is close to its limit even
without the usage pages. That's part of why they time out. Query Store showed one cause:
`SongSearch.LogSearch` looks up `Searches` by `(ApplicationUserId, Query)` on every search, bots
included, and `Query` (`nvarchar(max)`) has no index. Over 7 days, that lookup used **35,355 of
the database's 35,377 CPU-seconds** in 77,000 executions, scanning the table every time.
[#504](https://github.com/music4dance/music4dance/issues/504) tracks the fix: skip logging for
bots (done: `LogSearch` skips `SpiderManager.IsCrawler` requests), and index the lookup through a
hashed computed column. Do it before C1's purge, so the purge doesn't compete with those scans.

**Measured 2026-12-24, a day after #506 and #507 deployed (2026-12-23 01:50 UTC):**

- DTU averaged about 33% (down from 66%), with 100% peaks still. The `Searches` lookup was still
  the only significant query: about 2,000 runs per 6 hours instead of 3,500 to 5,400, each still
  about 3.5 s.
- Since the deploy, about 40,000 search requests: 15,400 from AI crawlers (mostly Meta), 10,500
  from search engines (mostly PetalBot), 12,600 from browser user agents. 1,300 of those came from
  PetalBot's range (`114.119.x`) with an Android 8 Galaxy S8 user agent, and the rest from 7,700
  addresses. So what still gets logged is mostly people. The index, not more bot filtering, is
  the fix.
- The `/UsageLog` index page failed once (2026-12-24 03:58 UTC) at the new 60 s timeout. Its plan
  was right: a clustered seek, 697 logical reads, 1.2 s of CPU. It spent 20.8 s waiting for CPU
  while the lookups held DTU at 100%.
- Usage rows since the deploy: about 200 a day, as before; all with browser user agents taken from
  the request. One AI agent (`Claude-Agent/1.0`, 6 rows) got through.

Part 2, the hash index, is migration `20261224220807_SearchesQueryHash` (#509). It was built by
hand in production first and deployed on 2026-12-25 at 01:34 UTC
([runbook](../runbooks/searches-query-hash-index.md), whose run log has the timings). In the 24
hours before that deploy, the old lookup ran 3,183 times at 3.1 s each, and DTU hit 100% in 12 of
the 24 hours. The after-deploy measurements are still to come; the night of the deploy was too
quiet to show anything.

## Phasing

| Step | Kind | What | Depends on |
| --- | --- | --- | --- |
| 0 | Issue (done) | [#504](https://github.com/music4dance/music4dance/issues/504): skip bot searches (#506), index the `Searches` lookup (#509 + [runbook](../runbooks/searches-query-hash-index.md)); in production 2026-12-25 | none |
| 1 | PR ([#507](https://github.com/music4dance/music4dance/pull/507), done) | A1 windowing by `Id` binary search, 60 s timeout, shared bot pattern list; C3 items 1–3; the unload-handler fix from [Why only about 600 rows a day](#why-only-about-600-rows-a-day) | none |
| 2 | Ops + runbook (done) | C1 backfill: point-in-time copy, export to `usage-logs/archive/`, verify, delete copy ([runbook](../runbooks/usage-log-archive.md); B1 is `scripts/usage-log-export.cs`, which writes files rather than loading LocalDB); archived through `Id` 5,384,553 on 2026-12-25 | B1 script |
| 3 | Ops (done) | C1 purge of production rows older than 13 months; index rebuild; add `IX_UsageLog_Date` (migration) ([runbook](../runbooks/usage-log-purge.md); 2,598,665 rows below `Id` 2,616,152 deleted 2026-12-25, `UsageLog` 3.9 to 1.95 GB) | 0, 2 verified |
| 4 | PR ([#514](https://github.com/music4dance/music4dance/pull/514), done) | B2: `UsageLogExportService`, local **Pull usage from production**, "keep Id" loading, `fetch_logs.py usage` and the Mac mini job; rewrite the export section of [runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md). As built: [usage-tracking § Export to blob storage](../observability/usage-tracking.md#export-to-blob-storage). The export starts once the app's identity has the role on `usage-logs` and `UsageLog:ExportContainer` is set (the one-time setup there) | none (can run alongside 2–3) |
| 5 | PR ([#517](https://github.com/music4dance/music4dance/pull/517), done) | Ongoing 13-month retention in the export service (`UsageLog:RetentionMonths`); A1 switches to the `Date` index. As built: [usage-tracking § Export to blob storage](../observability/usage-tracking.md#export-to-blob-storage), Retention. The first nights catch up on November 2025, which the step 3 purge left because it cut at a month boundary | 3, 4 |
| 6 | Local analysis (done) | C2 classification of the full history, `scripts/usage-log-classify.py`, run 2026-12-26 ([results](#c2-results-2026-12-26)): nothing self-declared gets through the client path; four scrapers in browser agents did | 2 or 4 |
| 7 | PR (built) | C3 item 4: `UsageLogCap`, 500 events a day per id (from C2) and 2,000 per address (from the request log), anonymous only. The optional Cloudflare header is not done (see C3 item 5) | 6 |
| 8 | PR | C4: remove the server-side path and both usage flags | none |

Step 1 alone makes the production pages load. Steps 2 and 3 give the database back 3.7 GB. Step 4
replaces the manual export for good, and step 5 keeps the table at 13 months without further manual work.

## Decisions

Made by the owner on 2026-12-22:

- **Retention in production:** 13 months.
- **The blob archive:** kept indefinitely, including the server-side-era rows. No lifecycle rule
  on `usage-logs`.
- **The Mac mini:** its daily job downloads the usage files (`fetch_logs.py usage`).
- **C4:** remove the server-side logging path, and with it the flag rollback.

## Still open

- **Record one- and two-page visits?** Lowering `AnonymousThreshold` from 3 to 1 would make the
  usage log count most people's visits instead of an engagement sample, at 5 to 8 times the volume
  (see [Why only about 600 rows a day](#why-only-about-600-rows-a-day)). It's a configuration
  change, so it can wait until steps 1 to 5 have made volume cheap.

## Related

- [usage-tracking](../observability/usage-tracking.md): how usage is recorded, and its known issues
- [runbooks/analyze-usage-logs](../runbooks/analyze-usage-logs.md): local analysis, which this plan
  completes
- [logging-and-diagnostics](../observability/logging-and-diagnostics.md): `m4dlogs` and
  `LogFileUploader`, whose pattern the export service follows
- [bot-and-abuse-defense](../security/bot-and-abuse-defense.md): `SpiderManager` and the crawler
  lists that C3 merges
- [bot-load-and-public-page-rendering](bot-load-and-public-page-rendering.md): the crawler surge
  behind the 2025–26 rows, and the 2026-12-04 timeout
- [data-layer](../infrastructure/data-layer.md): the database and the backup and restore loaders
