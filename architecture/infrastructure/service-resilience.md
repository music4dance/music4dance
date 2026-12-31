# Service Resilience

**Type:** Reference
**Status:** Current
**Last verified:** 2026-11-27
**Code:** `m4d/Services/ServiceHealth/`, `m4d/Services/DatabaseRecoveryService.cs`,
`m4d/Services/AppConfigurationRecoveryService.cs`, `m4d/Configuration/AppConfigurationStartup.cs`,
`m4d/Configuration/SecretBackedServices.cs`,
`m4d/Controllers/HealthController.cs`, `m4d/Services/UpdateMessageService.cs`,
`m4d/Configuration/M4dApplicationExtensions.cs`,
`m4d/ClientApp/src/composables/useServiceHealth.ts`, `m4d/ClientApp/src/components/ServiceStatusBanner.vue`

How music4dance keeps serving pages when an external dependency (SQL, Azure AI Search, App
Configuration, OAuth providers, email, reCAPTCHA) is missing or failing. The goal: every page
renders at least the site chrome and a clear status message, the app starts with any or every
dependency down, and it recovers without a restart once the dependency comes back.

## Tracked services

`ServiceHealthManager` (a singleton, created before DI so startup code can use it) holds one
`ServiceHealthStatus` per service name: `Status` (`Unknown` / `Healthy` / `Degraded` /
`Unavailable`), `LastChecked`, `LastHealthy`, `ErrorMessage`, `ResponseTime`,
`ConsecutiveFailures`, `NotificationSent`.

| Service name | Marked healthy | Marked unavailable | What degrades |
| --- | --- | --- | --- |
| `Database` | Startup migration succeeds; `DatabaseRecoveryService` probe succeeds; `DanceStatsInstance` reads succeed | No connection string; migration fails; `SqlException` in `DMController.OnActionExecutionAsync`; `DanceStatsHostedService` / `DanceStatsInstance` failures | Identity pages blocked; user treated as anonymous; dance data served from file cache |
| `SearchService` | Every successful live query (`SongIndex.DoSearch` → `ISearchServiceManager.ReportSearchSuccess`) | Client registration fails; any search entry point catching an "Azure Search service is unavailable" error (credential failure, `503`/`429` throttling) | Song lists/details return empty results or an error view; banner shown |
| `AppConfiguration` | Startup load succeeds; `AppConfigurationRecoveryService` completes a failed load | Endpoint missing; the startup load fails or times out (100s); the first background refresh (`StartupInitializationService`) fails | Falls back to local `appsettings.json` and feature-flag defaults until the load completes, which means no secrets, so OAuth, email and reCAPTCHA are unavailable too |
| `GoogleOAuth`, `FacebookOAuth`, `SpotifyOAuth` | Credentials present at startup, or when App Configuration recovers | Credentials missing at startup | Provider registered with placeholder options and hidden by `M4dSignInManager` |
| `EmailService` | ACS connection string present (startup or recovery) | Missing at startup | `NullEmailSender` resolved until the string appears; confirmation/reset email not sent |
| `ReCaptcha` | Keys present (startup or recovery) | Missing at startup | `NullReCaptchaSiteVerify` resolved (fails open) until the keys appear; no captcha challenge |

The OAuth, email and reCAPTCHA entries are **configuration checks**, made at startup and again
when App Configuration recovers (`SecretBackedServices.UpdateHealth`). Nothing probes those
services live. All three read their credentials from `IConfiguration` when used, not at
registration, so credentials that arrive late take effect without a restart (see
[Recovery](#recovery)).

### Healthy vs available

- `IsServiceHealthy(name)` is what callers use to decide whether to try a dependency. An unknown
  service counts as healthy (optimistic). An `Unavailable` service counts as unhealthy only
  until `UnavailableCooldown` (1 minute, hardcoded) has passed since its last failure. After
  that it reports healthy again, so the next caller retries the real operation. Another failure
  re-marks it and restarts the cooldown, so a sustained outage gets retried about once a minute
  rather than on every request, and a transient spike clears on its own.
- `IsServiceAvailable(name)` is stricter: `Healthy` or `Degraded` only, and `false` for unknown.

## Startup

Startup never throws for a missing dependency. Each registration in
`M4dApplicationExtensions` is wrapped in try/catch. On failure it marks the service unavailable,
logs it, and registers a fallback so DI resolution still works:

- **Search:** `NullSearchClientFactory` / `NullSearchIndexClientFactory`.
- **Database:** a placeholder `DbContext`.
- **Email:** `NullEmailSender`, chosen per resolution while the connection string is missing.
- **reCAPTCHA:** `NullReCaptchaSiteVerify`, chosen per resolution while the keys are missing.
- **OAuth:** the provider is still registered, with placeholder client id and secret, because the
  authentication middleware validates every remote handler's options on every request and an
  empty client id would fail the whole site. Its redirect to the provider is refused.

Search is deliberately *not* marked healthy at registration. The Azure SDK connects lazily, so
the first real query decides.

The database `DbContext` re-reads its connection string from `IConfiguration` on every context
resolution, with `EnableRetryOnFailure(5)` and a 60s command timeout for Azure SQL cold starts.
That way a connection string changed mid-run is picked up without a restart. Migrations run
synchronously before `app.Run()`, and `Database` is marked healthy or unavailable based on the
result.

After startup the app prints a `GenerateStartupReport()` summary to the console and attaches the
`ServiceHealthNotifier`. In Azure it also emails a status report once the instance is serving
(see [Admin notifications](#admin-notifications)).

## Degraded behavior

**Search.** `SongIndex.DoSearch` converts credential failures and `RequestFailedException`
`503`/`429` (for example Azure's `capacityOverloaded` throttling) into
`InvalidOperationException("Azure Search service is unavailable")`. `IsSearchServiceError` in
`DMController` / `DMApiController` recognizes it. The many search entry points (`SongSearch`,
`ServiceTrackController`, `MusicServiceController`, `SpotifyPlaylistController`,
`PlayListController`, …) mark `SearchService` unavailable and return empty results, an error view,
or a `503` JSON response instead of an unhandled exception.

**Search circuit breaker.** `SearchCircuitBreaker` is an Azure.Core pipeline policy on the
`SearchClient`s, at `HttpPipelinePosition.PerRetry`. There's one per Search service
(`SearchCircuitBreakers`), shared by that service's clients, and each marks its own health
name: `SearchService` for music4dance.search.windows.net (the song indexes) and
`PageSearchService` for m4d.search.windows.net (the pages index, checked by `SearchController`),
so throttling on one doesn't fail the other.

- **Opening.** The first `503` or `429` opens it and marks its service unavailable. For the next
  30 seconds every query attempt throws `RequestFailedException(503)` without being sent, which
  `DoSearch` maps to the same "unavailable" error as above. Because it runs on each retry and
  ahead of Azure.Core's logging policy, the SDK's retries of a throttled request stop after one
  more attempt, and a short-circuited attempt writes nothing to the log.
- **Timeouts.** Each query attempt gets a 15 s network timeout (`QueryNetworkTimeout`) in place of
  the SDK's 100 s; document writes keep the client's. Search stalls for 15 to 20 s about every 12
  hours, then answers every held query at once, so a first attempt cut off at 15 s is retried and
  its retry normally succeeds. A query whose *retry* also times out opens the breaker, like a
  `503`, and the attempt after that is refused, so a query sends at most two attempts while Search
  is stalled. `SongIndex.FindSong` and `DoSearch` map the resulting timeout (`AggregateException`
  of timeouts and refused retries) to the "unavailable" error. On 2026-11-27 a 75 s stall under
  scraper load kept requests hanging up to 100 s, two of them ending in a `500`; now they'd see the
  unavailable page after about 31 s.
- **Probing.** After the break, one request goes through as a probe while the others keep failing
  fast. A response below 500 closes it and marks the service healthy; a 5xx, a `429` or an
  exception reopens it for another 30 seconds; a probe the caller cancels just frees the slot. A
  probe still running after 10 seconds lets another request probe, so one slow response doesn't
  hold Search closed.
- **Health.** While it's open the breaker decides `IsServiceHealthy` for its service (through
  `ServiceHealthManager.SetHealthGate`): false during the break and while a probe runs, true when
  a probe is due. So callers retry when the break ends, not when the health check's one-minute
  cooldown does, which controllers catching the breaker's `503` would otherwise keep restarting.
- **Stale responses.** Every attempt carries the breaker's generation, which moves on each open,
  reopen and close, and only an attempt from the current generation changes the state. A request
  sent before the breaker opened can't close it by succeeding, or reopen it by coming back `503`
  after a probe closed it.
- **Not covered.** Document writes (`docs/search.index`) pass straight through and keep the SDK's
  retries, so a song save during a brief `503` still lands and a bulk load on a test index can't
  open the breaker for production queries. The `SearchIndexClient` (schema reads, index
  create/delete) has no breaker either. Requests already in flight when it opens can't be
  stopped, so the first wave of a burst still logs its `503`s.

Opening, each failed probe (with how many requests failed fast) and closing are logged at
Warning. Added after the 2026-11-18 bursts, in which 12,024 logged `503`s filled the day's log
file in minutes, and every success from an in-flight request marked Search healthy again and let
the next wave through.

Two index operations are guarded against transient failures. `SongIndex.GetSearchIndex` recreates
the index only when reading it returns `404`, never on throttling or an outage. And
`SearchServiceInfo.HasFieldAsync` doesn't cache a throttled schema read, so a "no Artists field"
answer from a `503` can't drive uploads that drop the field for the next minute. Since that read
has no breaker and the SDK's 4 × 100 s attempts, it also has its own 10 s limit
(`SchemaReadTimeout`), concurrent callers share one read, and a failed read keeps the last schema
it read for up to 20 minutes (details in individual-artists §5.2). In the 2026-12-25 Search
outage, artist pages that came due for a schema read waited 405 s for it while every query was
failing fast.

**Database.**
- If `UserMetadata.Create` throws, `DMController.OnActionExecutionAsync` marks the database
  unavailable and continues with `UserMetadata.Anonymous`, so the page renders for an anonymous
  visitor instead of an error page.
- `_bs5-Layout.cshtml` replaces Identity-area pages (login, register, manage) with a "Database
  Temporarily Unavailable" alert while the database is unhealthy.
- Server-side usage logging (`DMController`) and search logging (`SongSearch`) skip their writes
  while the database is down.

**Dance data.** Dance pages, Tempi and Counter read the dance environment that
`DanceStatsManager.LoadFromAppData` loads, which tries, in order:

1. The runtime cache, `AppData/dance-environment.json` under the runtime data root
   (`/home/data/m4d` in Azure; see [hosting-and-identity § Runtime data root](hosting-and-identity.md#runtime-data-root)). It's written
   whenever stats are rebuilt from the database.
2. The checked-in cold-start snapshot, `wwwroot/content/dance-environment-fallback.json`
   (`GetFallbackStats`). Its source is
   `m4d/ClientApp/src/assets/content/dance-environment-fallback.json`. When this is what loaded,
   `DanceStatsHostedService` rebuilds from the search index in the background.
3. Nothing, which leaves an empty dance environment.

The snapshot exists for fresh deployments, where the runtime cache hasn't been built yet. It
goes stale between refreshes; see
[runbooks/refresh-fallback-snapshots](../runbooks/refresh-fallback-snapshots.md). Its songs'
histories have anonymized users, so nothing may save them: `SongIndex.FindSongs`, which merges and
bulk edits read from, takes a cached song only if this process saved it (its upload may still be
queued), and otherwise reads the index.
`artist-index-fallback.json` plays the same role for the artist index (see
[individual-artists](../songs/individual-artists.md)).

**Login.** The external-login buttons come from
`SignInManager.GetExternalAuthenticationSchemesAsync()`, which `M4dSignInManager` overrides to
drop providers whose credentials aren't in configuration right now. The same filter covers the
register and manage-logins pages. (`Login.cshtml.cs` also sets
`GoogleAvailable` / `FacebookAvailable` / `SpotifyAvailable` from `IsServiceHealthy`, but no view
reads them.)

## Recovery

- **Search:** recovers immediately on the next successful live query, because
  `SearchServiceManager.OnSearchSuccess` is wired in DI to `MarkHealthy("SearchService")`,
  except while the circuit breaker is open: then only the breaker's probe marks it healthy.
  Otherwise it recovers implicitly through the cooldown.
- **Database:** `DatabaseRecoveryService.TriggerRecoveryIfNeeded()` runs early in the request
  pipeline. While `Database` is `Unavailable` and a connection string exists, it starts a
  fire-and-forget reconnection probe, never blocking the request. Probes run at most once per
  `ServiceHealth:DatabaseRetryInterval` (default `00:01:00`, set in `appsettings.json`), and only
  one runs at a time. On success it first runs any migrations startup couldn't (see
  [data-layer § Migrations](data-layer.md#migrations)); if they fail, `Database` stays
  unavailable and a later request retries. Then it marks the database healthy and re-runs the
  deferred `FixupStats` initialization. This covers the on-demand Azure SQL cold start, where the app
  wakes 20–45 seconds before the database.
- **App Configuration and the secret-backed services:** see below.
- **Everything else:** recovers only through the cooldown, or on restart.

### App Configuration recovery

Every secret comes from App Configuration and its Key Vault references, so a failed startup load
used to leave OAuth, email and reCAPTCHA down until someone restarted the app. It now recovers in
place:

1. `AppConfigurationStartup` adds the provider as **optional** with a 100s startup timeout. A
   failed load leaves the provider in the configuration chain with no data, instead of throwing.
   Failures the provider doesn't treat as optional (a credential error, say) do throw; then a
   second provider is added whose first load is held back by a gated credential, so there's
   still one in the chain to complete later.
2. On failure, the Azure SDK events from the load window (identity, App Configuration, Key Vault)
   are printed to the console, so the log shows which call failed.
3. `AppConfigurationRecoveryService` calls the refresher every minute. The provider turns a
   refresh of a store that never loaded into a full load. It throttles those attempts itself:
   once per refresh interval (5 minutes), and after failures it backs the endpoint off for 30s,
   doubling to 10 minutes. The `UseAzureAppConfiguration()` middleware also triggers refreshes
   on requests. Each full load is a single attempt (no startup retry loop), so App Configuration
   requests get a 2-minute network timeout once startup is over, against 30s during the startup
   load: refreshes run in the background, and a store that is slow rather than down should
   succeed on the first try instead of failing every one and backing off.
4. When data arrives, `IConfiguration` reloads. Email, reCAPTCHA and the OAuth options read it
   on next use (the OAuth options are rebuilt through a `ConfigurationChangeTokenSource`), and
   marketing settings are re-read on the reload token. The service marks `AppConfiguration` and
   each configured secret-backed service healthy, logs it, and emails the admins. That is the
   first notice they get, since the startup failure email had no email settings to send with.

The app is never restarted, so an intermittently slow App Configuration costs a delay, not a
recycle.

### App Configuration quota

A store that is over its request quota answers every request with `429` and a body like
`{"title":"Resource utilization has surpassed the assigned quota","policy":"Read Requests"}`.
The startup load retries those requests until it times out, so the log shows a 100s failed load
with `429`s in the Azure SDK events, then `429`s about every 5 minutes from the recovery path.
Both the failed request and its one client retry count against the quota.

The store is on the Developer tier (6,000 requests an hour, reset at the end of the hour; see
[hosting-and-identity § Identity and secrets](hosting-and-identity.md#identity-and-secrets)).
An Azure Monitor metric alert, **App Configuration request quota above 80%**, watches
`Request Quota Usage` (Maximum, over 1 hour, checked every 15 minutes) and emails the admins
through an action group. To check usage by hand, open the store's **Monitoring → Metrics** and
chart `Request Quota Usage` (Max) at a 1-hour grain. The portal's Overview request-count chart
doesn't match it, so don't use that. To see who is calling, add a diagnostic setting that sends
the **HTTP Requests** log category to Log Analytics and query `AACHttpRequest`, summing
`HitCount` by `ClientIPAddress` and `UserAgent`.

## Health endpoints

| Endpoint | Purpose | Returns |
| --- | --- | --- |
| `/health/startup` | Liveness: the process is listening | Always `200` |
| `/health/ready` | Readiness: mapped directly on the pipeline, no MVC dependency | `200 ready` when `IsServiceHealthy("Database")`, else `503` |
| `GET /api/health` | Coarse status | `503` only when `Database` is `Unavailable`; else `healthy` / `degraded` |
| `GET /api/health/status` | Full JSON: per-service status, summary, and `updateMessage` (the admin "update warning"). Public, since every page's banner polls it; each service's `errorMessage`, `responseTime`, `lastHealthy` and `consecutiveFailures` are `null` unless the caller has `siteAdmin` (`name`, `status` and `lastChecked` are always sent) | `503` when any service is `Unavailable` |
| `GET /api/health/report` | Human-readable HTML table, with the error text. `siteAdmin` only | `200` |

The error text is often a raw exception message (`MarkUnavailable(..., $"{ex.GetType().Name}: {ex.Message}")`),
which can name servers or internals, so anonymous callers don't get it.

The deploy pipeline points the App Service health check at `/health/ready`. See
[hosting-and-identity § Health checks](hosting-and-identity.md#health-checks) for what Azure
does with it on a single-instance plan.

## Client status banner

`_head.cshtml` seeds `menuContext.searchHealthy`, `databaseHealthy` and `configurationHealthy`,
so the first render already knows the state. `useServiceHealth()` (used by `PageFrame.vue` and
the header app) then polls `/api/health/status`: every 30 seconds while anything is unhealthy or
an update message is showing, and hourly otherwise. `ServiceStatusBanner.vue` shows service
warnings plus the admin update message.

### Update message

The admin update message is owned by the singleton `UpdateMessageService`, and
`/api/health/status` returns it as `updateMessage`. It's set from
**Admin > Site Operations** (`/Admin/Operations`, which posts to `/Admin/Operations/UpdateWarning`). `/Admin/SearchIndex/Update` also sets it for the
length of a rebuild, and doesn't persist it, because nothing would clear it if the rebuild died
with the process; it clears it when the rebuild ends, whether it succeeded or failed.

- **Storage.** Each change writes `AppData/update-message.json` under the runtime data root
  (`UpdateMessageFileManager`, next to `dance-environment.json`), and Clear deletes it. The file holds the message, a
  `Persist` flag, who set it, and when (UTC). It's written aside and moved into place, so a reader
  never sees half a file. `BlockAppDataMiddleware` keeps it off the web.
- **Persist across restarts.** This is a checkbox on the admin form. On startup, the service
  loads the file, keeps a persisted message, and deletes a non-persisted one that was set before
  this process started. On a single instance, that means a restart clears a non-persisted message,
  as before.
- **Multi-instance.** Reads re-load the file once `RefreshInterval` (30 seconds, the banner's
  fast poll) has passed. App Service shares `/home` across the instances of a plan, so a change
  made on one instance reaches the rest within about one poll. Under scale-out, "a restart clears
  it" becomes "the next instance to start clears it". Slots and other plans don't share `/home`;
  see [plans/persistent-update-message](../plans/persistent-update-message.md) for options that
  reach those too.
- **Failures.** If the file can't be read, the last good message stays, and the warning is logged
  once until the file is readable again. If a change can't be written, it takes effect on this
  instance only, the admin page says so, and re-reads pause, so they don't undo it, until the next
  successful change.
- **Sandbox and dev.** The service gets no file manager when `ConfigureSearch` is off (the
  sandbox shares `m4d/wwwroot` with the dev app), so there the message is in memory only. On the
  dev app it uses the local file. A client rebuild's `clean-client` wipes `wwwroot`, and the file
  with it.

## Admin notifications

`ServiceHealthNotifier` emails the recipients in `ServiceHealth:AdminNotifications` through the
same Azure Communication Services sender used for account email. It's attached on every startup
and reads its settings and the email sender at send time, so it works after a clean start and
after App Configuration recovers. Subjects end with the App Service site name
(`WEBSITE_SITE_NAME`), and the body names the instance and lists every service's status.

| Email | When |
| --- | --- |
| **Status** (`Started healthy` / `Started degraded (...)`) | Once per start, when `ServiceHealth:AdminNotifications:StartupStatus` is `true` (set it per environment), on `ApplicationStarted`: after migrations and the hosted services' startup, so it shows the real database state. At that point a `[Notifications] Enabled=..., Recipients=..., StartupStatus=..., EmailService=...` line is printed to the console whether or not the email is on. |
| **Service Failure** | A service goes from healthy (or unknown) to unavailable. `NotificationSent` suppresses repeats until it's healthy again. |
| **Service Recovered** | A service whose failure was emailed is marked healthy again |
| **Service Recovered: AppConfiguration** | `AppConfigurationRecoveryService` completes a failed startup load. This doubles as the startup report for that case, since the status email couldn't be sent. |
| **Action Needed: Renew the AutoMapper license key** | `LicenseKeyCredential` reads the key's `exp` claim and finds it within 30 days of expiry or expired. At most once a day (tracked in memory, so a restart can send an extra one). See [runbooks/renew-automapper-license](../runbooks/renew-automapper-license.md). |
| **Action Needed: Reconnect the Spotify service account** | `ServiceAccountMonitor` finds the Spotify service account within 14 days of expiry, expired, or rejected by Spotify. At most once a day, plus once at a new rejection. See [spotify-playlist-automation](../music-services/spotify-playlist-automation.md#the-service-account). |

A service's failure email is skipped if one went out for it in the last 30 minutes
(`NotificationCooldown`), so a flapping service (search throttling, say) sends one
failure/recovery pair per half hour, not one per flap. A skipped failure gets no recovery email.
Likewise, when notifications are disabled or email isn't configured, nothing is marked as
notified, so no lone "recovered" email follows. Configuration and testing steps are in
[runbooks/configure-failure-email](../runbooks/configure-failure-email.md).

### Site slow or down: Azure Monitor metric alerts

The app's own emails can't report the site being slow, or the app being down. Five Azure Monitor
metric alerts on `msc4dnc` (resource group `m4d-Web`) cover that. They email the admins through
the `m4d-admins` action group, the same one the App Configuration quota alert uses. Each
alert evaluates a 5-minute window and auto-resolves, so Azure sends one email when it fires and
one when it clears.

| Alert rule | Condition | Checked every | Severity |
| --- | --- | --- | --- |
| `msc4dnc site slow` | Average `HttpResponseTime` > 1 s | 1 min | 2 |
| `msc4dnc site very slow` | Average `HttpResponseTime` > 3 s | 1 min | 1 |
| `msc4dnc server errors` | Total `Http5xx` > 10 | 1 min | 2 |
| `msc4dnc health check failing` | Average `HealthCheckStatus` < 100 (the `/health/ready` probe) | 1 min | 1 |
| `msc4dnc traffic spike` | Total `Requests` > 5,000 | 5 min | 3 |

- The thresholds were replayed against the 1-minute metrics of 2026-10-31 and 2026-11-18 (both
  residential-proxy waves) and 2026-11-19 (a normal day). Both waves fire "slow" and "very
  slow"; the normal day fires nothing. The figures are in
  [plans/site-monitoring-and-alerting § 2a](../plans/site-monitoring-and-alerting.md).
- `HttpResponseTime` averages every request, static files included, so a burst of slow pages
  shows up diluted. 1 s is about 40x a normal 5-minute average.
- These metrics come from the App Service front ends. They can't see DNS or Cloudflare
  failures; the external uptime monitor in the plan covers those.
- To change a threshold: `az monitor metrics alert update -g m4d-Web -n "<rule>" --condition
  "<agg> <metric> <op> <value>"`. In Git Bash, set `MSYS_NO_PATHCONV=1` first if the command
  includes a `/subscriptions/...` ID. Cost is about $0.10 per rule a month.

## Known issues

- **No email while App Configuration is down.** The Azure Communication Services connection
  string and the `ServiceHealth:AdminNotifications` settings live in App Configuration, so the
  startup status email can't go out in exactly this case. The first email is the AppConfiguration
  recovery email. If App Configuration never recovers, no email is sent; check the log stream.
- **The cooldown can report the database ready while it's still down.** `IsServiceHealthy`
  reports any `Unavailable` service as healthy one minute after its last failure. A failed
  `DatabaseRecoveryService` probe doesn't re-mark the database, so between probes `/health/ready`,
  `menuContext.databaseHealthy` and the Identity-area guard can treat it as available. Request-path
  `SqlException`s do re-mark it under real traffic. Configuration-check entries (OAuth, email,
  reCAPTCHA) also flip back to "healthy" in `/api/health/status`, but that's cosmetic: those
  services check their credentials themselves on each use.
- **The song list has no "search unavailable" message.** `song-index/App.vue` has no `v-else`
  for `searchAvailable`, so while search is down the page renders only the chrome.
- **Unused code.** The partial views `Views/Shared/ServiceStatus/_SearchUnavailable`,
  `_DatabaseUnavailable`, `_AuthUnavailable` and `_ServiceUnavailableNotice` aren't referenced
  anywhere, and neither are the login page's `*Available` ViewData flags. The live messaging is
  the Vue banner and the Identity-area alert in `_bs5-Layout.cshtml`.
- **Root cause of the September 2026 search throttling is still open.** Was it a traffic spike,
  a concurrent reindex or backup, or too few replicas? Answering it needs the Search resource's
  metrics in the Azure Portal.

## Future improvements

- **Fix the known issues above.** Re-mark the database on failed recovery probes, or exempt it from the cooldown. Add the song-list unavailable
  message. Delete the unused partials and flags.
- **Make the cooldown configurable** (`ServiceHealth:UnavailableCooldown`).
- **Automate the fallback snapshot refresh**, for example with a scheduled job that exports and
  opens a PR, or an export step in the deploy pipeline.
- **Live health probes** for the OAuth, email and reCAPTCHA providers, possibly informed by
  vendor status pages.
- **Make the notification cooldown configurable**, and consider a digest instead of per-service
  emails if storms across several services become a problem.
- **Schedule or expire the update message** (an `ExpiresAt`, or a start time), now that it's
  persisted. Store options beyond one App Service plan are in
  [plans/persistent-update-message](../plans/persistent-update-message.md).
- **Admin dashboard** with health history, response times and uptime, and export to Azure
  Monitor.
- **Circuit breakers for the other services** (closed / open / half-open), like Search's, if
  the cooldown proves too coarse for them.
- **Cache common anonymous search results**, to serve during search outages.
- **Faster App Configuration recovery**, if a slow store keeps making recovery take tens of
  minutes even with the 2-minute timeout after startup:
  - *Check the startup log first.* A failed load prints the Azure SDK events from the load
    window. Requests timing out mean a slow store, which longer timeouts address. Requests
    failing outright (managed identity or Key Vault errors) won't be helped by any timeout.
  - *Retry the load more often.* The provider retries a never-loaded store at most once per
    `MinRefreshInterval`, the smallest of the sentinel and feature-flag refresh intervals (both
    5 minutes), so the 1-minute recovery loop mostly does nothing. Lowering both to 1 minute
    retries recovery five times as often, but it also multiplies routine polling about fivefold.
    Check the result against the Developer tier's 6,000 requests an hour and the 3,000 a day
    covered by its daily charge (see [App Configuration quota](#app-configuration-quota)).
    The provider's failure backoff (30s doubling to 10 minutes) isn't configurable.

## History

- 2025-12-14: Resilience plan drafted. Phase 1 added `ServiceHealthManager`, try/catch service
  registration, and a startup report.
- 2025-12-17: Phase 2. Backend degradation: health endpoints, `503` responses, OAuth provider
  checks on login, background logging guards.
- 2025-12-18: Phase 3. Frontend `ServiceStatusBanner` and polling, MenuContext health flags,
  Identity-area blocking, `UNAVAILABLE` user rendering.
- 2025-12: Phase 4. Admin failure emails (`ServiceHealthNotifier`); update warning carried by
  health polling.
- 2025-12-22: Phase 5. Static cold-start fallback. It was originally a client-side
  `public/cache/` with `LoadDanceDatabase.ts`; it is now the server-side
  `dance-environment-fallback.json` read by `DanceStatsFileManager`.
- 2026-01-14: Phase 6. Azure Search credential errors propagate to every search entry point,
  with no premature "healthy" at startup.
- 2026-06-02: Phase 7. `DatabaseRecoveryService`, live connection-string reload, and
  `UserMetadata.Anonymous` fallback.
- 2026-09-03: Phase 8. Search `503`/`429` classification, `UnavailableCooldown`, and
  `ReportSearchSuccess` recovery.
- 2026-10-06: App Configuration recovers in place after a failed startup load
  (`AppConfigurationStartup`, `AppConfigurationRecoveryService`). Email, reCAPTCHA, OAuth,
  marketing settings and admin notifications read their configuration at use time. Startup
  timeout cut from 100s (the provider default) to 30s.
- 2026-10-09: The first production recovery took 26 minutes, apparently from a slow store. The
  startup timeout is back to 100s, and the per-request network timeout is 2 minutes after
  startup (30s during the startup load).
- 2026-10-10: A test restart was throttled (`429`, request quota exceeded) for 40 minutes, then
  recovered in place. The Free tier's 1,000 requests a day ran out most days. The store moved to
  the Developer tier, and a `Request Quota Usage` alert was added.
- 2026-10-07: Notifier attached on every startup (runtime failure emails no longer need a
  degraded start). Added recovery emails, a 30-minute per-service failure-email cooldown, and a
  status email on each instance start in Azure, which replaces the startup-failure email.
- 2026-10-07: The status email is opted into with `ServiceHealth:AdminNotifications:StartupStatus`
  instead of running only in Azure, so it can be tested locally and turned off per environment.
  A `[Notifications]` console line on startup shows the settings the notifier sees.
- 2026-11-05: `DatabaseRecoveryService` runs the migrations startup deferred before marking the
  database healthy. A test deploy had come back healthy on the old schema after its migration hit
  a cold database.
- 2026-10-01: The plan and the eight phase reports were consolidated into this document. The
  originals are in git history under `architecture/infrastructure/service-resilience-*.md`.
- 2026-10-14: `CredentialExpiryMonitor` checks every `IExpiringCredential` on songstats; the
  AutoMapper license key (`LicenseKeyCredential`) joined the Spotify service account.
- 2026-10-25: The update message moved from `GlobalState.UpdateMessage` to
  `UpdateMessageService`. It can persist across restarts (a file in `wwwroot/AppData`) and is
  shared across the instances in a plan.
- 2026-11-19: `SearchCircuitBreaker` in the Search query clients' pipeline, one per Search
  service: fail fast for 30 seconds after a `503`/`429`, then a single probe; it decides
  `IsServiceHealthy` while open. Page search moved to its own health name, `PageSearchService`.
- 2026-11-20: Five Azure Monitor metric alerts on `msc4dnc` (slow, very slow, 5xx, health
  check, traffic spike) to the `m4d-admins` action group: phase 1a of
  [plans/site-monitoring-and-alerting](../plans/site-monitoring-and-alerting.md).
- 2026-11-27: 15 s network timeout for Search queries; a timed-out retry opens the breaker;
  Search timeouts map to "unavailable" instead of a `500`.

## Related

- [overview](../overview.md): system map, including every external dependency
- [hosting-and-identity](hosting-and-identity.md): App Service, health check probe, startup sequence
- [background-work-and-startup](background-work-and-startup.md): hosted services, start order and failure behavior, `DatabaseRecoveryService` in context
- [configuration-and-feature-flags](configuration-and-feature-flags.md): the keys whose absence marks a service unavailable
- [data-layer](data-layer.md): `DanceMusicContext` registration and startup migrations
- [runbooks/configure-failure-email](../runbooks/configure-failure-email.md)
- [runbooks/refresh-fallback-snapshots](../runbooks/refresh-fallback-snapshots.md)
- [dance-domain-model](../dances/dance-domain-model.md): `DanceStats` build, file cache and startup load
- [user-name-visibility](../users-admin/user-name-visibility.md): `UNAVAILABLE` rendering when user data can't be loaded
- [admin-pages](../users-admin/admin-pages.md): admin diagnostics surfaces
- [frontend-architecture](../pages/frontend-architecture.md): `menuContext`, `PageFrame` and the header app that host the banner
