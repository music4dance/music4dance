# Bot and Abuse Defense

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-27
**Code:** `m4d/Middleware/RateLimitingMiddleware.cs`, `m4d/Middleware/Http4xxTrackingMiddleware.cs`,
`m4d/Middleware/CrawlerThrottleMiddleware.cs`, `m4d/Middleware/CloudflareClientIpMiddleware.cs`,
`m4d/Security/` (`AuthenticationTracker`, `RateLimitingTracker`, `Http4xxTracker`, `CrawlerThrottle`, `CloudflareClientIp`),
`m4d/Utilities/SpiderManager.cs`, `m4d/Utilities/GlobalState.cs`, `m4d/Views/Admin/Traffic.cshtml`,
`m4d/Views/Admin/Http4xx.cshtml`

How music4dance handles crawlers, scrapers, credential stuffing and scanner noise. The four layers
are independent. All of them are in-memory and per-instance, which is fine for the single-instance
deployment (see [hosting-and-identity](../infrastructure/hosting-and-identity.md)), and all of them
report to the admin Diagnostics section: **`/Admin/Traffic`** and **`/Admin/Http4xx`** (see
[Admin diagnostics](#admin-diagnostics)).

| Layer | Threat | Scope | Response |
| --- | --- | --- | --- |
| 1. Catalog bot short-circuit and throttle | Crawler load on SQL/Search-backed catalog pages | `/song/*`, `/customsearch/*`, `/dances/*`, usage logging | Static stub, block page, `429` past a per-crawler rate, or no usage row |
| 2. Identity endpoint protection | Brute force, credential stuffing, distributed login attacks | `/identity/*` | Rate limits (429), random delay, CAPTCHA escalation, lockout |
| 3. Crawler short-circuit on identity pages | Link-preview crawlers stuck in login-redirect loops | `GET /identity/*` | Clean `200` "login required" page |
| 4. 4xx-by-URL tracking | Broken links, internal bugs, scanner noise | Every request | Admin table + CSV export, known-attack classification |

## Layer 1: Catalog bot short-circuit (`SpiderManager`)

This layer addresses **search-engine and scraper crawlers
generating expensive, repetitive load against the SQL/Azure-Search-backed catalog pages**
(`/song/*`, `/customsearch/*`). It was introduced in 2016 (`7e8bdc20`, "Create bot-friendly stubs
for search results ... to remove load from the SQL database") and extended incrementally since,
most recently when `CustomSearchController` picked up the same check in September 2024
(`07ba2607`). It shares no code with the identity-endpoint layer below.

### `SpiderManager`

**`SpiderManager`** (`m4d/Utilities/SpiderManager.cs`) is a static classifier + in-memory counter:

- `BotFilterInfo` binds to the `Configuration:BotFilter` section (Azure App Configuration/Key
  Vault in production — not checked into `appsettings.json`) and exposes three `;`-delimited
  lists:
  - `ExcludeTokens` — exact user-agent match (e.g. `alwayson`, a synthetic-monitoring UA)
  - `ExcludeFragments` — substring match (e.g. `spider`, `bot`) — the broad "this is some kind of
    crawler" set
  - `BadFragments` — substring match against a narrower, known-hostile subset of the exclude set
    (e.g. `baiduspider`)
- `CheckAnySpiders(userAgent, config)` → `true` if the UA is empty/whitespace (counted separately
  via `EmptyAgents`) or matches any `ExcludeToken`/`ExcludeFragment`. Every positive match
  increments an in-memory `Dictionary<string, long>` keyed by lowercased UA.
- `CheckBadSpiders(userAgent, config)` → same matching pass, but only returns `true` for UAs that
  also match `BadFragments` — i.e. "is a spider" is necessary but not sufficient; used where the
  intent is to actually block/redirect rather than just to suppress logging.
- `IsSpider(userAgent, config)` → the same classification as `CheckAnySpiders`, without adding to
  the bot report.
- `KnownCrawlerFragments` / `IsKnownCrawler(userAgent)` → the compiled-in crawler list that
  Layer 3 short-circuits on identity pages (an empty UA isn't a known crawler).
- `IsCrawler(userAgent, config)` → the widest check: `IsSpider`, or `IsKnownCrawler`, or one of
  our own tools (`OwnToolFragments`: the error check, page indexer and deploy smoke test), or a
  fragment in `CrawlerThrottle:AgentLimits`. It catches Meta's AI crawlers
  (`meta-externalagent`, `meta-webindexer`), which say neither "bot" nor "spider" and so get
  the real search pages. Use it to leave crawlers out of something without changing what they
  see; it doesn't add to the bot report.
- `CreateBotReport()` snapshots the hit dictionary (+ `EmptyAgents`, `UpTime`) into
  `IEnumerable<BotHitModel>` (agent, hit count, hits/sec), rendered at `/Admin/Traffic` via
  `Views/Shared/_botreport.cshtml` (`ViewBag.BotReport`, set in `TrafficController.Index`).
  This is the entirety of the "tracking" half — an in-memory, per-instance, reset-on-restart
  hit-count-by-user-agent table for manual review, not a security event log like
  `RateLimitingTracker`.

### Call sites

All of these consult `SpiderManager`, but check different lists and produce different results:

1. **Search-result stub** — `SongController.DoAzureSearch()` and
   `CustomSearchController.Index()` call the broad `CheckAnySpiders` (search-engine bots *should*
   get a response here, just a cheap static one) and, if positive and the current filter isn't
   already the degenerate stub filter (`SongFilter.IsEmptyBot` — prevents a redirect loop once the
   bot lands on the stub itself), throw `RedirectException("BotFilter", Filter)`. Caught by
   `ContentController.HandleRedirect`, which renders `View("BotFilter", Filter)`: a static page
   describing the filter in prose and pointing crawlers at the plain `/song` catalog instead of
   letting them re-crawl every filter permutation of the paginated, Azure-Search-backed results.
   The `/song` stub is `noindex, follow` (`ViewData["Robots"]`, set before the throw). The
   custom-search stub stays indexable, because those landing pages are in the site map.
   `robots.txt` also disallows the permutation actions outright, so well-behaved crawlers stop
   requesting them: `/song/sort`, `azuresearch`, `filtersearch`, `advanced*` and `rawsearch*`,
   in both the lower-case and Pascal-case spellings seen in the logs. It also disallows `/api/`
   and names `/sitemap.xml` (see [blog-help-sitemap](../pages/blog-help-sitemap.md)).

2. **Full-page block** — `DMController.CheckSpiders()` (called from `SongController.Details`,
   `Album`, `Artist`) uses the narrower `CheckBadSpiders` and, only for that hostile subset,
   returns `View("BotWarning")` (`Views/Shared/BotWarning.cshtml`) instead of running the action.
   Ordinary search-engine crawlers are deliberately *not* blocked here — they're allowed to index
   detail pages normally; only known-abusive scrapers are turned away.

3. **Usage-log suppression** — the legacy server-side tracking path in
   `DanceMusicController.OnActionExecutionAsync` (see [usage-tracking](../observability/usage-tracking.md#two-recording-paths)) calls
   `CheckAnySpiders` to skip writing a `UsageLog` row for bot traffic, independent of whether the
   request is otherwise short-circuited.

4. **Search-log suppression** — `SongController.DoAzureSearch()` passes
   `SpiderManager.IsCrawler` to `SongSearch` (`isCrawler`), and `SongSearch.LogSearch` then
   writes no `Searches` row for an anonymous request. A signed-in user's searches are always
   logged: crawlers don't sign in, and `AgentLimits` can name a browser build a disguised
   scraper uses, which real visitors on that build send too. Crawlers that `CheckAnySpiders` catches never get this far (they
   get the stub). The ones it misses, mostly Meta's AI crawlers, get the real results but
   aren't logged. Each logged search costs a lookup on `Searches`, and in December 2026 those
   lookups were 99.9% of the database's CPU
   ([#504](https://github.com/music4dance/music4dance/issues/504); see
   [saved-searches](../search/saved-searches.md#how-searches-are-logged)).

5. **Per-crawler throttle.** `CrawlerThrottleMiddleware` runs after `RateLimitingMiddleware`. A
   crawler (classified by `SpiderManager.IsSpider`, which uses the same lists as
   `CheckAnySpiders` but doesn't add to the bot report) gets a `429` with `Retry-After` and
   `no-store` once its user agent passes `MaxRequestsPerMinute` in a fixed one-minute window
   (an `IMemoryCache` entry per lower-cased user agent). It counts only on `PathPrefixes`
   (default `/song`, `/customsearch`, `/dances`), so assets, `robots.txt` and `sitemap.xml`
   are never throttled. It skips signed-in users and anything matching `ExemptFragments`
   (Google's crawlers, bingbot, applebot, duckduckbot). It counts per user agent, not per IP,
   because crawler fleets spread across addresses. A client that rotates user agents, or
   claims to be Googlebot, gets past it: this caps honest-but-greedy crawlers, it isn't a
   defense. AI crawlers are allowed (they send people to the site) but throttled like any other
   crawler. `AgentLimits` (`fragment` or `fragment=limit`, `;`-separated) adds crawlers the
   BotFilter lists miss, without sending them the bot stub, and gives an agent its own limit:
   `reflectionbot=3` (it crawls a steady 5–6 pages a minute, under the default, and rendered
   22% of server time in the 2026-10-30 full-day sample), `barkrowler` at the default,
   `meta-externalagent=10`, `meta-webindexer=10` and `shapbot=10` (between them 70% of server
   time on 2026-11-30, ShapBot running through 1,500 429s at the default), and
   `chrome/48.0.2564.116=5`. That
   last one is a disguised album crawler on a 2016 Chrome user agent, from two Chinese ISP
   ranges. On 2026-11-20 it took 94% of server time and stalled Azure Search. A Cloudflare
   custom rule blocks that user agent at the edge, and this limit is the fallback.
   Exempt fragments still win.
   Link previews (`facebookexternalhit`) and user-triggered fetchers (`ChatGPT-User`,
   `Claude-User`, `meta-externalfetcher`) aren't throttled.
   Settings are the `CrawlerThrottle` section (`Enabled`, `MaxRequestsPerMinute` = 20,
   `ExemptFragments`, `PathPrefixes`, `AgentLimits`), read per request so an App Configuration
   change applies without a restart. `CrawlerThrottleTracker` keeps 429 counts per agent (at
   most 500 agents) for the dashboard. Replayed over the full day, the throttle would have
   answered about a third of counted crawler requests with 429: mostly DotBot, Reflectionbot
   and Exa. The `analyze-traffic` skill reruns that replay.

## Layer 2: Identity endpoint protection

`RateLimitingMiddleware` runs after authentication, for paths starting with `/identity/` only.
In order, it:

1. **Short-circuits known crawlers** on `GET`s. This is layer 3.
2. **Detects suspicious `returnUrl`.** A nested `returnUrl` (more than one occurrence) or more
   than three `?`-separated segments is logged, recorded as suspicious activity, and forces CAPTCHA.
   Separately, `LoginModelBase` records a non-local `returnUrl` as suspicious, and Identity's normal
   local-URL check still applies.
3. **Applies the global limit.** It counts every `/identity/*` request across all clients in a fixed
   window (`GlobalMaxRequestsPerWindow`, default 100 per `GlobalWindowMinutes` = 1). At
   `CaptchaThresholdPercent` of that limit (20%, so 20 requests a minute) it turns CAPTCHA on.
   Above the limit it returns a friendly HTML `429` with `Retry-After`. This is the defense against
   distributed attacks, where each IP stays under its own limit.
4. **Adds a random delay** of 200–400 ms to authentication `POST`s: login, register, external login,
   reset password, and 2FA. If that IP has a failed login in the last 5 minutes, it turns CAPTCHA on.
5. **Applies the per-IP limit.** It counts requests per **path and client IP** (`MaxRequestsPerWindow`,
   default 10 per `WindowMinutes` = 1) in `IMemoryCache`. Above the limit it returns a `429`.

Every decision goes to `RateLimitingTracker`, a 10,000-event circular buffer with IPs anonymized
to `a.b.c.xxx` and user agents truncated to 256 characters.

The client IP is `HttpContext.Connection.RemoteIpAddress`, after the forwarded-headers middleware
and `CloudflareClientIpMiddleware` have run. Raw `X-Forwarded-For` is never trusted directly.

**Behind Cloudflare.** `CloudflareClientIpMiddleware` (first in the pipeline, ahead of the
request log, `UseForwardedHeaders` and authentication) replaces a Cloudflare edge server's address with the visitor's, taken from
`CF-Connecting-IP`. Without it, every visitor routed through one edge server would share a rate
limit and a lockout. It trusts the header only when the address that handed the request to App
Service is in `CloudflareClientIp:IpRanges` (Cloudflare's published ranges; check
<https://www.cloudflare.com/ips-v4> and `ips-v6` now and then). That address is
`RemoteIpAddress` when App Service has already applied its `X-Forwarded-For`. When it hasn't,
`RemoteIpAddress` is the front end's private address, and the last `X-Forwarded-For` entry
(the one the front end appends) is used instead. Requests that skip Cloudflare
(`msc4dnc.azurewebsites.net`, local dev) are left alone, so sending the header yourself does
nothing. It also stores the resolved client and relay addresses as a `ClientAddresses` request
feature, which the app request log reads, so the log and the rate limits agree. It's inert until
DNS is proxied; see
[plans/cloudflare-migration](../plans/cloudflare-migration.md).

**CAPTCHA.** `GlobalState.RequireCaptcha` is a timed flag: setting it lasts 5 minutes, and setting
it again extends the window. It's enforced only where the `Captcha` feature flag allows:

- Login shows a CAPTCHA when the flag is on **and** `RequireCaptcha` is set (or after a failure
  on that form).
- Register requires a CAPTCHA when either the flag is on **or** `RequireCaptcha` is set.

With reCAPTCHA keys missing, `NullReCaptchaSiteVerify` fails open (see
[service-resilience](../infrastructure/service-resilience.md)).

**Account lockout**, in Identity options: 3 failed attempts locks the account for 15 minutes,
and this applies to new users too.

**`AuthenticationTracker`** keeps the last 1,000 login and registration attempts, or 24 hours,
whichever is less. Each attempt records the username, IP, success, and failure reason
(`InvalidPassword`, `UserNotFound`, `LockedOut`, or an Identity error code). The tracker also
keeps suspicious-activity events. It powers the dashboard's hourly tables, top targeted usernames,
and top failing IPs. The failed-login check in step 4 reads it too.

**Configuration** (`appsettings.json`, section `RateLimiting`): `MaxRequestsPerWindow`,
`WindowMinutes`, `GlobalMaxRequestsPerWindow`, `GlobalWindowMinutes`, `CaptchaThresholdPercent`.
Defaults are shown above.

## Layer 3: Crawler short-circuit on identity pages

When someone shares a login-protected URL on Facebook (or another link-preview service), the
crawler fetches it, receives a `302` to `/Identity/Account/Login`, finds no useful OpenGraph data,
and retries. Across Meta's whole scraper fleet (the `57.141.0.x` subnet), that produced thousands
of login-page hits a day in March 2026. Per-IP limits can't stop it, because the fleet spreads
across many IPs. Global limits *can* stop it, but they penalize real users, and a `429` just
schedules another retry.

So on `GET /identity/*`, a user agent that matches `SpiderManager.KnownCrawlerFragments` gets an immediate
`200`. That response is a minimal `noindex` page with "login required" OpenGraph tags, no
antiforgery cookie, `Cache-Control: no-store`, and an HTML-encoded path. The matching fragments are:

- `facebookexternalhit`, `facebot`, `meta-externalagent`, `meta-externalfetcher`
- `googlebot`, `gptbot`, `dotbot`, `sogou web spider`, `petalbot`, `newsai`

A fragment must not match a real browser. That's why `whatsapp` and `instagram` aren't listed
(below), and why Sogou's entry is `sogou web spider`, not `sogou`, which also matches the Sogou
Mobile Browser (`SogouMSE,SogouMobileBrowser/5.x`). `SpiderManagerTests` checks the list against
real browser user agents.

Hits are counted in `GlobalState.MetaCrawlerStats` and shown on the dashboard.

Design rules:

- **`GET` only.** OAuth callbacks are `POST`s to `/signin-facebook` and similar, so Facebook
  Login is unaffected.
- **`whatsapp` and `instagram` are deliberately not listed.** Those tokens appear in real users'
  in-app browser user agents.
- **Don't block Meta IP ranges, and don't add `[AllowAnonymous]`** to pages that genuinely need
  auth. Fix the crawler response instead.

Two companions reinforce it:

- The cache-control middleware sends `no-store` on any 3xx to `/identity/*`, so a redirect is
  never cached, and it never marks `/identity/*` responses cacheable. See
  [hosting-and-identity](../infrastructure/hosting-and-identity.md#request-pipeline-notes).
- `robots.txt` disallows `/identity/` and `/Identity/` (robots paths are case-sensitive, and
  Meta's crawler was fetching the capitalized login and manage URLs) for `*`, Googlebot,
  `facebookexternalhit` and `Facebot`.
  The source is `m4d/ClientApp/src/assets/robots.txt`, which the build copies to `wwwroot`.
  Googlebot reads only its own group, so that group repeats every `*` rule. So does the
  `Reflectionbot` group, which also disallows `/song/album` and `/song/artist`: it's a
  training crawler for Reflection AI's models that renders every page and is unlikely to
  send visitors, so it keeps song details and dance pages but skips the heaviest ones
  (2026-10-31).

## Layer 4: 4xx-by-URL tracking (`Http4xxTracker`)

Added Aug 12, 2026, in response to a spike of 4xx (mostly 400/404) responses in production
logs. `app.UseHttpLogging()` doesn't surface the request URL by default, and turning up log
verbosity to get it would clutter the logs further, so this adds a bounded, in-process
aggregate view instead: an admin-visible table of the URLs generating the most 4xx responses,
independent of both `SpiderManager` (keyed by user-agent, not URL/status) and
`RateLimitingTracker` (keyed by IP, scoped to `/identity/*`, and already covers 429s). The
recurring review of this data is [runbooks/triage-4xx](../runbooks/triage-4xx.md).

### Components

**`Http4xxTracker`** (`m4d/Security/Http4xxTracker.cs`) — DI singleton, same shape as
`RateLimitingTracker`: a `CircularBuffer<Http4xxEvent>` (10,000 capacity, reusing the
`CircularBuffer<T>` already defined in `RateLimitingTracker.cs`) behind a `lock`.
`RecordEvent(url, statusCode)` appends an event; `GetStats(topN = 100, filter = All)` groups by
`(Url, StatusCode)`, orders by count descending, and returns the top N (or every distinct URL, if
`topN` is `null`) as `Http4xxUrlStats` (URL, status, count, last-seen timestamp, `IsKnownAttack`)
plus `TotalEventsTracked` / `LastHourCount` computed over the filtered set.

**Known-attack classification** — `Http4xxTracker.IsKnownAttackUrl(url)` (static, also used
directly by tests) flags a path as scanner/exploit noise rather than a real bug (query string
stripped before matching): a `KnownAttackPathPrefixes` list matched against the *start* of the
path (`/wp-`, `/wp/`, `/administrator`) plus a `KnownAttackPathSubstrings` list matched *anywhere*
in the path — needed because scanners commonly prefix a guessed app/framework directory before the
actual probe (e.g. `/admin/.env`, `/laravel/.env`, `/backend/.env`), so a `StartsWith` check alone
missed most of them. Expanded 2026-09-14 after a triage pass through `local/4xx-urls-2026-09-14.csv`
turned up dozens of previously-unclassified secret/credential-scanning and CMS-exploit probes, and
again 2026-09-19 (`local/4xx-urls-2026-09-19.csv`) after a sweep of SSH/TLS key material, CI and
container config, database dumps, and appliance-specific exploit paths. The lists now run ~10
prefixes and ~107 substrings, grouped by probe family in the source; read them there rather than
duplicating them here. Two rules govern what goes in: a pattern must name a file or route this app
has never served and never will, and short generic segments a future feature could plausibly use
(`/login`, `/dashboard`, `/account`, `/mcp`, `/sse`, `/manifest.json`) stay out, as do benign
platform probes (`/sitemap.xml`, `/.well-known/*`, `/apple-touch-icon*.png`) that are worth keeping
visible. `Http4xxTrackerTests.IsKnownAttackUrl_ClassifiesKnownPatterns` pins both directions -
every added pattern and every must-stay-visible URL.

`Http4xxUrlFilter` (`All` / `KnownAttacksOnly` / `ExcludeKnownAttacks`) is
applied to the event set *before* grouping/top-N, so filtering changes which URLs are eligible
for the top 100, not just which rows get hidden client-side.

**`Http4xxTrackingMiddleware`** (`m4d/Middleware/Http4xxTrackingMiddleware.cs`) — registered
in `M4dApplicationExtensions` immediately after `app.UseRouting()`, before the DB-recovery and
`RateLimitingMiddleware` blocks. Runs for every request, calls `await next(context)`, and if
the final `context.Response.StatusCode` is in `[400, 500)` and not `429` (429s are already
tracked in detail by `RateLimitingTracker` — excluded here to avoid duplicating that data),
records `Path + QueryString` (truncated to 512 chars to bound memory against adversarially
long URLs) and the status code.

Placement matters: it sits *inside* (later-registered than) `UseStatusCodePagesWithReExecute`
(registered earlier, in the non-Development branch). For a real 404, the first pass
through the middleware sees the original path with status 404 and records it;
`UseStatusCodePagesWithReExecute` then re-executes the pipeline against `/Error/404` to render
the error body, which re-enters the middleware a second time — but that second pass sees
status 200 (the `ErrorController` view rendering successfully), which falls outside the
`[400, 500)` check and is correctly skipped. No double-counting.

**Admin wiring**: `Http4xxController` (and `DiagnosticsController`, for the Overview's count) take `Http4xxTracker` as a constructor-injected singleton
(alongside `AuthenticationTracker`/`RateLimitingTracker`). `Http4xx(Http4xxUrlFilter filter =
All)` (`/Admin/Http4xx`) renders `_http4xxTracker.GetStats(100, filter)` in
`Views/Admin/Http4xx.cshtml`, as a card + table — one row per (URL, status code), sorted by count,
with an "attack" badge on rows `IsKnownAttack` flags. Three query-string-driven links (All /
Known Attacks Only / Excluding Known Attacks) re-run `Http4xx` with the filter applied server
side, so the displayed "top 100" reflects the filter rather than being truncated first and
filtered client-side.

`Http4xxController.ExportCsv()` (`GET /Admin/Http4xx/ExportCsv`) exports the **complete**
(uncapped — `GetStats(null, ExcludeKnownAttacks)`) unique-URL list as CSV via `CsvWriter`, always
excluding known attacks — this is the feed intended for tracking real broken links/bugs over time
without re-deriving the known-attack filter by hand each time.

**Test coverage**: `m4d.Tests/Security/Http4xxTrackerTests.cs` (aggregation, top-N ordering,
top-N limit and `null` = uncapped, empty/null handling, `IsKnownAttackUrl` classification cases,
filter behavior for `KnownAttacksOnly`/`ExcludeKnownAttacks`) and
`m4d.Tests/Middleware/Http4xxTrackingMiddlewareTests.cs` (records 4xx, ignores 2xx/5xx/429,
includes query string, truncates long URLs).

**Limitations (by design, like the other trackers)**: in-memory only,
resets on app restart; single-instance in-process (production runs as a single instance — no cross-instance aggregation, which is fine at
current scale); no automated alerting, admin must check `/Admin/Http4xx` manually (alerts
are proposed in [plans/site-monitoring-and-alerting](../plans/site-monitoring-and-alerting.md)).

## Admin diagnostics

Two pages under Admin > Diagnostics show these, both `siteAdmin` only. The Diagnostics Overview
(`/Admin/Diagnostics`) also shows the last hour's 4xx count, rate-limited requests and failed
sign-ins at a glance, each linking to the page with the detail.

**Traffic & Security** (`/Admin/Traffic`):

- **Rate limiting:** hourly activity (requests, limited, unique IPs, global vs per-IP hits; up to
  48 hours) and the top requesting IPs. Each IP links to `/Admin/Traffic/IpDetail`.
- **Authentication security:** hourly attempts (failed, suspicious, unique IPs and usernames),
  a suspicious-activity breakdown, the most targeted usernames, and the most active failing IPs.
- **Meta and crawler short-circuit counts.**
- **Crawler throttle:** the current limit, and 429 counts per user agent.
- **Bot stats:** the layer 1 user-agent hit counts.
- **Rate-limit logging toggle** (`ToggleRateLimitLogging`). Turning it on logs every identity
  request's rate-limit decision at Information level. Use it during an active attack, then turn
  it off.

**HTTP 4xx Errors** (`/Admin/Http4xx`): the layer 4 table, with All / Known attacks / Excluding
known attacks filters and a CSV export. `/Admin/Diagnostics?http4xxFilter=…`, where the table used
to live, redirects here.

Procedures that use this page: [runbooks/respond-to-attack](../runbooks/respond-to-attack.md) and
[runbooks/triage-4xx](../runbooks/triage-4xx.md).

## Tests

- `m4d.Tests/Security/`: `AuthenticationTracker`, `RateLimitingTracker` and `Http4xxTracker`
  (aggregation, top-N, filters, and `IsKnownAttackUrl` classification in both directions).
- `m4d.Tests/Middleware/Http4xxTrackingMiddlewareTests.cs`: which statuses are recorded,
  query-string handling, truncation.
- `RateLimitingMiddleware` itself (limits, delay, CAPTCHA escalation, crawler short-circuit) has
  **no direct tests**. It was verified by hand when it was built.

## Limitations

- **Everything is in-memory and per instance**, so stats reset on restart. There's no
  cross-instance aggregation.
- **No automated alerting.** Someone has to look at `/Admin/Traffic` and `/Admin/Http4xx`. Application Insights is
  not currently enabled; see
  [log-persistence-options](../plans/log-persistence-options.md).
- **The global limit can catch real users** during an attack. They get a friendly `429` and,
  after it clears, a CAPTCHA.
- **Fixed windows.** The rate-limit window is 1 minute, the CAPTCHA lasts 5 minutes, and history
  covers about 48 hours at most.
- **Shared user-activity searches.** An Advanced Search link can carry a user cell, and the form
  keeps every clause in it, even ones the visitor can't edit (signed out, or more than the form
  can show; see [song-filter](../search/song-filter.md)). `SongSearch.Search` limits what runs
  without sign-in: a clause on `me`, or one that has to be tested in memory (tag clauses, and
  vote clauses while `UserVotesFilter` is off), redirects to sign-in. More than one activity
  clause redirects to RequiresPremium. What's left, list clauses on other users and one
  edited or vote clause, is plain OData, about as costly as any other filtered search. Known
  crawlers get the BotFilter stub, and `robots.txt` disallows `filtersearch`. So the exposure is
  an unlisted scraper replaying one complex link at volume. We don't think that's likely, and
  nothing watches for it beyond `/Admin/Traffic`. If it happens, the options are adding the agent to
  `SpiderManager` or to `CrawlerThrottle`'s `PathPrefixes`, or requiring sign-in for any user cell
  that names another user.

## Future improvements

- **Email alerts** on failed logins, credential stuffing, lockouts and rate-limit hits, read
  from these trackers, in
  [plans/site-monitoring-and-alerting](../plans/site-monitoring-and-alerting.md) (section 4).
- **Phase 2 and beyond**, covered in
  [plans/attack-mitigation-phase2](../plans/attack-mitigation-phase2.md): an edge WAF and IP
  reputation, honeypot fields, user-agent analysis, and later behavioral, geolocation and
  fingerprinting rules.
- **Log the `Referer` and `returnUrl`** when crawlers hit identity pages, to find which shared
  URLs trigger the loops.
- **Close the per-page `returnUrl` URL space on identity links** (analysis 2026-11-30, not
  implemented). In the 24 hours to 2026-11-30 21:00 UTC, Meta's crawlers made about 3,600
  requests to `/identity/*`, around the clock, to 3,259 distinct URLs. Almost all were
  `/identity/account/login` or `/identity/account/register` with a different `returnUrl`
  (2,549 requests on 11-26, 9 on 11-27). The source is the client: the menu builds its Log in
  and Register links with `returnUrl` set to the current page (`MenuContext.getAccountLink`,
  and the same pattern in `LikeButton`, `DanceVoteButton` and `SongLibraryHeader`), and
  `meta-webindexer` renders JavaScript, so every catalog page it renders yields two new
  identity URLs. The March 2026 redirect loop hasn't come back: `getAccountLink` refuses to
  chain through an auth page, only 3 requests carried a nested `returnUrl`, and Meta got only
  8 redirects from `/identity` all day. Server cost is small: all `/identity` traffic used
  29 of 3,268 server-seconds, about 1 ms each against 46 ms for an album page. Meta ignores
  both the robots.txt disallow (it fetched robots.txt in the window) and the pages'
  `noindex, nofollow`. Options, best first:
  - **Cloudflare custom rule** blocking `meta-webindexer` and `meta-externalagent` on
    `/identity/*` (expression below). **Enabled 2026-11-30** as "Meta crawlers off identity
    pages", Action Block; the other options remain open. Facebook Login is unaffected: the OAuth round trip is
    the user's browser posting to `/Identity/Account/ExternalLogin` and returning to
    `/signin-facebook`; Meta's crawlers take no part and there's no server-to-server callback.
    It leaves `facebookexternalhit` and `meta-externalfetcher` (link previews and
    user-triggered fetches) on Layer 3's stub. The trade-off is the one Layer 3 was designed
    around: a `403` may be retried where the stub's `200` satisfies the crawler, so watch the
    rule's event count for a week after enabling it.

    ```text
    starts_with(lower(http.request.uri.path), "/identity/")
    and (lower(http.user_agent) contains "meta-webindexer"
         or lower(http.user_agent) contains "meta-externalagent")
    ```

  - **Put `returnUrl` on the link only at click time.** Render the menu's Log in and Register
    links as plain `/identity/account/login` and `/identity/account/register` and add
    `returnUrl` in a click handler. Every rendering crawler then sees two URLs instead of two
    per page. The cost: opening the link in a new tab returns to `/` after login. This fixes
    the cause without relying on crawler behavior.
  - **Add `meta-webindexer` to Layer 3's `KnownCrawlerFragments`** in
    `SpiderManager`. It isn't listed, so it gets the real login and register pages
    (and their per-page links) instead of the stub; it was 1,051 of the 3,600 requests.
  - **Find the `/identity/account/null` 404s:** 177 over 2026-11-26 to 11-29, all from Meta,
    all referred from the login and register pages. The server HTML has no `null` in it, so
    it's probably something in the JavaScript on those pages producing a relative `null` URL.
    The Cloudflare rule or the click-time `returnUrl` would hide it, but it's a bug in its own
    right.
  - Adding `/identity` to CrawlerThrottle's `PathPrefixes` doesn't help much on its own: Meta
    averages 2-4 identity requests a minute, well under its limit of 10.
- **Make the CAPTCHA duration and the crawler list configurable**, instead of compiled in.
- **Unit tests for `RateLimitingMiddleware`**, which today is covered only by the tracker tests and manual checks.

## History

- 2026-12-27: A smaller residential-proxy scraper on `Chrome/99.0.4844.51` (Windows): 1,403 requests from 1,151 IPs in 12-25 18:30 to 12-27 15:30, against 127 IPs usually, 74% of them the `/identity/account/login?returnUrl=…` links. The same string was the Baiduspider rendering farm's in November, but these IPs are scattered residential ranges. Chrome 99 is too old for real visitors to need it, so it was added to the user-agent **Managed Challenge** rule on 12-27, and to the recorded expression in the 2026-12-18 entry below.
- 2026-12-25: Another residential-proxy scraper ran 12-19 to 12-24 on one stale desktop string (`Chrome/142.0.0.0` on Windows; Chrome is at 159 in this traffic): 181,165 requests from 130,794 IPs, against 135 IPs a week before, and 16–22 of ~70 server minutes a day on its peak days. It logged no warnings or `5xx`. The string was added to the user-agent **Managed Challenge** rule (Residential Proxies) on 12-25, and to the recorded expression in the 2026-12-18 entry below.
- 2026-12-22: Crawlers' searches are no longer logged to `Searches`. Query Store showed the `Searches` lookup in `SongSearch.LogSearch` at 99.9% of the database's CPU, and the 2026-12-04 request log showed the searches behind it came mostly from `meta-externalagent` and `meta-webindexer`, which the BotFilter lists miss. `SpiderManager.IsCrawler` covers them, for anonymous requests only. The identity short-circuit's `KnownCrawlerFragments` moved from `RateLimitingMiddleware` to `SpiderManager` so both can use it, and its `sogou` fragment became `sogou web spider`, so the Sogou Mobile Browser no longer matches ([#504](https://github.com/music4dance/music4dance/issues/504), part 1).
- 2026-12-18: The 12-17 scraper dropped its 10 mobile strings within hours of the challenge and came back on one desktop string (`Chrome/133.0.6943.141` on Windows; 17,730 requests from 10,705 IPs in 11 hours, 94% of them the `/identity/account/login?returnUrl=…` links). The free plan allows 5 custom rules, so the user-agent challenge rules are now one rule, **Managed Challenge**, first in the order. This is the recorded copy of its expression: add a new string to the `in { }` list here and in the dashboard together. The three rules it replaced (the 10 mobile strings, `Chrome/48.0.2564.116`, and `Chrome/153.0.0.0` with no cookie on `/song`) stay in place for a few days; once they log no events, delete them.

  ```text
  (http.user_agent contains "Chrome/153.0.0.0"
   and http.cookie eq ""
   and starts_with(lower(http.request.uri.path), "/song"))
  or (http.user_agent contains "Chrome/48.0.2564.116")
  or (http.user_agent in {
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.6943.141 Safari/537.36"
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36"
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/99.0.4844.51 Safari/537.36"
    "Mozilla/5.0 (Linux; Android 15; SM-S938B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/150.0.0.0 Mobile Safari/537.36"
    "Mozilla/5.0 (Linux; Android 15; CPH2653) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Mobile Safari/537.36"
    "Mozilla/5.0 (Linux; Android 14; 23127PN0CC) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/147.0.0.0 Mobile Safari/537.36"
    "Mozilla/5.0 (Linux; Android 14; Pixel 8 Pro) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/148.0.0.0 Mobile Safari/537.36"
    "Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/151.0.0.0 Mobile Safari/537.36"
    "Mozilla/5.0 (iPhone; CPU iPhone OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/149.0.0.0 Mobile/15E148 Safari/604.1"
    "Mozilla/5.0 (iPhone; CPU iPhone OS 18_3 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/148.0.0.0 Mobile/15E148 Safari/604.1"
    "Mozilla/5.0 (iPhone; CPU iPhone OS 18_4 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/151.0.0.0 Mobile/15E148 Safari/604.1"
    "Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/147.0.0.0 Mobile/15E148 Safari/604.1"
    "Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/150.0.0.0 Mobile/15E148 Safari/604.1"
  })
  ```

- 2026-12-17: A scraper on residential and mobile proxies (about 87,500 IPs in 18 hours, most sending one or two requests) tripled origin traffic, rotating 10 exact mobile user-agent strings in near-equal shares and running the page JavaScript. Per-IP limits and `CrawlerThrottle` can't see it. A Cloudflare custom rule now sends a **Managed Challenge** to those 10 strings (`http.user_agent in {"Mozilla/5.0 (Linux; Android 15; SM-S938B) …" …}`; the full list is in the 2026-12-18 entry above). Real visitors with those strings had been under 30 requests an hour. The traffic digest now names the exact strings behind a distributed-agent flag and drafts the rule expression, and an early warning every 4 hours mails it the same day (see [daily-traffic-digest-mac-mini](../runbooks/daily-traffic-digest-mac-mini.md)).
- 2016: The `SpiderManager` search-result stub was introduced (`7e8bdc20`). The
  `CustomSearchController` call site was added in September 2024 (`07ba2607`).
- 2026-03-05: A distributed attack from 10+ IPs probed login and register (open-redirect probing,
  username enumeration, credential stuffing). Per-IP limits contained it. **Phase 1** shipped the
  same day: the global limit, CAPTCHA escalation, `AuthenticationTracker` and `RateLimitingTracker`,
  the dashboard, 3-strike/15-minute lockout, and suspicious-`returnUrl` detection. Earlier
  identity-endpoint work had added the random delay and the original per-IP limit.
- 2026-03: The Meta crawler redirect loop was diagnosed. The crawler short-circuit, `no-store` on
  identity redirects, and `robots.txt` rules were added. The crawler list was later widened beyond
  Meta.
- 2026-08-12: 4xx-by-URL tracking was added. It turned up a `BotFilter` view that was missing for
  `CustomSearchController`: the view existed only in `Views/Song/`, so bot traffic on
  `/customsearch/*` returned `500`. It was moved to `Views/Shared/`.
- 2026-08-16 onward: The recurring 4xx triage began, and the known-attack lists grew (2026-09-14,
  2026-09-19). See [runbooks/triage-4xx](../runbooks/triage-4xx.md).
- 2026-11-04: `CloudflareClientIpMiddleware` takes the client IP from `CF-Connecting-IP` for
  requests relayed from Cloudflare's ranges, ahead of the move to Cloudflare (Phase 1 of
  [plans/cloudflare-migration](../plans/cloudflare-migration.md)).
- 2026-10-31: `robots.txt` keeps `Reflectionbot` off album and artist pages, on top of its
  3-a-minute `AgentLimits` throttle.
- 2026-10-29: Per-crawler throttle on catalog pages (A6 of the same plan).
- 2026-10-29: `robots.txt` disallows the catalog's search and sort permutations and `/api/`,
  and names the new `/sitemap.xml`. The `/song` bot stub became `noindex, follow` (A4 of
  [plans/bot-load-and-public-page-rendering](../plans/bot-load-and-public-page-rendering.md)).
- 2026-10-01: Consolidated from `distributed-attack-mitigation.md`,
  `identity-endpoint-protection.md` and `meta-crawler-mitigation.md`. The triage log moved to a
  runbook and Phase 2/3 to a plan. Corrected along the way: CAPTCHA escalation is driven by global
  identity-path *volume* (20% of the global limit), not by the share of requests rate-limited; and
  the per-IP limit is keyed per path. Phase 1 code listings are dropped; read the source.

## Related

- [runbooks/triage-4xx](../runbooks/triage-4xx.md): the recurring 4xx review and its triage log
- [runbooks/respond-to-attack](../runbooks/respond-to-attack.md)
- [plans/attack-mitigation-phase2](../plans/attack-mitigation-phase2.md)
- [hosting-and-identity](../infrastructure/hosting-and-identity.md): pipeline order, cache headers, forwarded headers
- [account-management](../users-admin/account-management.md): Identity, lockout, user policies
- [payments-and-premium](../users-admin/payments-and-premium.md): CAPTCHA on anonymous donations
- [usage-tracking](../observability/usage-tracking.md): usage logging and the antiforgery `400` investigation
