# Background Work and Startup

**Type:** Reference
**Status:** Current
**Last verified:** 2026-11-16
**Code:** `m4d/Services/BackgroundTaskQueue.cs`, `m4d/Services/BackgroundQueueHostedService.cs`,
`m4d/Services/DanceStatsHostedService.cs`, `m4d/Services/StartupInitializationService.cs`,
`m4d/Services/AppConfigurationRecoveryService.cs`, `m4d/Services/LogFileUploader.cs`,
`m4d/Services/DatabaseRecoveryService.cs`, `m4d/PublicApi/DanzQClientInitializer.cs`,
`m4d/APIControllers/RecomputeController.cs`, `m4d/Utilities/TokenRequirement.cs`,
`m4dModels/AdminMonitor.cs`, `m4d/Configuration/M4dApplicationExtensions.cs`

Everything in `m4d` that runs outside a normal request/response: the hosted services that run at
startup, the in-process work queue, the fire-and-forget admin jobs, and the externally scheduled
recompute endpoint. The hosting side of startup (credential, App Configuration, health probe) is
in [hosting-and-identity](hosting-and-identity.md#startup-sequence); what each dependency does
when it's down is in [service-resilience](service-resilience.md). This doc covers what runs, in
what order, and what happens when it fails.

## Inventory

| Piece | Kind | Registered | Runs |
| --- | --- | --- | --- |
| `DanzQClientInitializer` | `IHostedService` | `AddPublicApiFoundation`, only when the `PublicApi` feature flag is on | Once, at host start |
| `BackgroundQueueHostedService` | `BackgroundService` | `AddM4dApplication`, with the `IBackgroundTaskQueue` singleton | For the life of the process |
| `DanceStatsHostedService` | `IHostedService` | `AddM4dApplication` | Once, at host start (blocks until done) |
| `StartupInitializationService` | `BackgroundService` | `AddM4dApplication` | Once, 2s after start |
| `LogFileUploader` (one per log) | `BackgroundService` | `AddM4dRequestLog`, only when `RequestLog:Enabled` and `RequestLog:UploadContainer` are set; `AddM4dAppLogUpload`, only when `AppLog:UploadContainer` is set | 5 minutes after start, then hourly |
| `DatabaseRecoveryService` | Singleton, **not** a hosted service | `AddM4dApplication`; called from inline middleware | On requests, while `Database` is unavailable |
| `RecomputeController` | API endpoint | MVC | When an Azure Logic App calls it |
| Admin jobs (`Task.Run` + `AdminMonitor`) | Fire-and-forget | n/a | When an admin starts one |

There is no scheduler inside the app (no Quartz). Periodic *work on the app's data* is triggered
from outside, by a Logic App calling an HTTP endpoint. The exceptions are housekeeping loops that
only make sense inside the process: `AppConfigurationRecoveryService` retries a failed load every
minute, and `LogFileUploader` copies the process's own log files every hour. Both are a
`Task.Delay` loop in a `BackgroundService`, with no endpoint, token or external trigger.

## Startup order

`m4d/Program.cs` calls `builder.AddM4dApplication(...)`, `builder.Build()`,
`await app.UseM4dPipeline(...)`, then `app.Run()`. In order:

1. **Service registration** (`AddM4dApplication`). Each external dependency is registered inside
   a try/catch with a fallback (see [service-resilience § Startup](service-resilience.md#startup)).
   Hosted services are registered in this order: `DanzQClientInitializer` (if enabled),
   `BackgroundQueueHostedService`, `DanceStatsHostedService`, `StartupInitializationService`.
   `AppConfigurationRecoveryService` is registered earlier, during the App Configuration load,
   whenever an App Configuration provider was added.
2. **Pipeline setup** (`UseM4dPipeline`):
   1. Map `/health/startup` and `/health/ready`.
   2. Print `GenerateStartupReport()`, attach the `ServiceHealthNotifier`, and in Azure register
      the startup status email on `ApplicationStarted`.
   3. Build the middleware pipeline, including the `DatabaseRecoveryService` hook.
   4. **Run EF migrations synchronously** (`MigrateAsync` on a context without retry-on-failure), when
      `ConfigureDatabase` is set and neither `PROD_DB` nor `TEST_DB` is. Success marks `Database`
      healthy; failure marks it unavailable and startup continues. In Development it then
      applies `UserManagerHelpers.SeedData`.
3. **`app.Run()`** starts the host. The generic host calls each hosted service's `StartAsync` in
   registration order, one after another, **before** Kestrel starts listening:
   - `DanzQClientInitializer.StartAsync` creates or updates the DanzQ OpenIddict client.
   - `BackgroundQueueHostedService` and `StartupInitializationService` are `BackgroundService`s,
     so their `StartAsync` returns at once and `ExecuteAsync` carries on in the background.
   - `DanceStatsHostedService.StartAsync` awaits the whole dance-stats load, so the process doesn't
     accept requests (and `/health/startup` doesn't answer) until it finishes.
4. Kestrel starts listening.
5. About 2 seconds later, `StartupInitializationService` does the first App Configuration refresh.

Because the console startup report (step 2.2) is printed before migrations (step 2.4), a
migration failure doesn't appear in it. It is logged to the console, `/health/ready` returns
`503` until the database recovers, and the status email, sent once the app has started, does
include it.

`m4d.Sandbox/Program.cs` follows the same sequence but calls `app.StartAsync()` instead of
`app.Run()`, so it can seed songs after `DanceStatsHostedService` has initialized the stats (see
[contributor-test-environments](../dev-testing/contributor-test-environments.md)).

## Hosted services

### `DanceStatsHostedService`

Creates a scope, builds a `DanceMusicService`, and calls `IDanceStatsManager.Initialize`.
`DanceStatsManager.Initialize` loads the dance environment from the file cache first
(`LoadFromAppData`: the runtime `dance-environment.json`, then the checked-in fallback snapshot)
and only rebuilds it from the search index (`LoadFromAzure`) if no file exists. When it had to use
the fallback (`Source` is `Fallback`, for example on a first start against a new
`M4D_DATA_ROOT`), the hosted service then starts a background `ClearCache(fromStore: true)`. That
rebuild replaces the snapshot's stats and writes the runtime cache. If it fails, it logs a warning
and the fallback serves until the next songstats job. Either path ends
in `DanceStatsInstance.FixupStats`, which wires up dance groups and then does the
database-dependent part: attaching each dance's `SpotifyFromSearch` playlist id and creating
placeholder `Dance` rows for new dances. `FixupStats` skips that part when `Database` is already
unhealthy (for example after a failed migration), and catches a `SqlException` itself.

**Failure:** any exception from `Initialize` is caught, logged as "starting in degraded mode",
and marks `Database` unavailable, even if the cause was something else, such as search. The app
still starts. `Initialize` throws if called twice, so nothing else can initialize the stats; a
later rebuild goes through `ClearCache` instead (see [Recompute jobs](#recompute-jobs)).

### `StartupInitializationService`

Waits 2 seconds, then, if an `IConfigurationRefresher` exists and `AppConfiguration` is
available, calls `RefreshAsync` and logs the remote `Configuration:Sentinel` value. On failure it
marks `AppConfiguration` unavailable and the app keeps running on local configuration. It does
nothing else; the "background migrations" mentioned in an older comment in `UseM4dPipeline` now
run synchronously (step 2.4 above).

### `AppConfigurationRecoveryService`

Registered whenever an App Configuration provider is in the configuration chain. If the startup
load succeeded it exits at once. Otherwise it calls the provider's refresher every minute until
data arrives, logging every 10 minutes while it waits; the provider itself throttles the real
load attempts (see
[service-resilience § App Configuration recovery](service-resilience.md#app-configuration-recovery)).
On success it marks `AppConfiguration` and the configured secret-backed services healthy, logs
how long recovery took, and emails the admins. It never restarts the app.

### `LogFileUploader`

One instance per log, each with its own `LogUploadSource` and container, registered as an
instance (`AddHostedService<T>` would keep only the first of a type). It copies the app request
log from `RequestLog:Directory` to `RequestLog:UploadContainer`, and the app log
(`diagnostics-*.txt` under `$HOME/LogFiles/Application`) to `AppLog:UploadContainer`, signing in
with the app's managed identity. The first pass runs 5
minutes after start, to stay out of startup, then one runs every hour. Each pass lists the
container once and appends to each file's append blob only the whole lines the file has gained,
reading where to resume from the blob's length, so it keeps no state and a restart just picks up.
For the request log it deletes a file once it's copied and 2 days old; it never deletes app log
files, which the App Service file logger manages. Nothing a pass throws escapes `ExecuteAsync`
(other than shutdown's cancellation): an exception out of a `BackgroundService` stops the host by
default (`BackgroundServiceExceptionBehavior.StopHost`, not overridden here), which would take the
site down. A failure is a warning and is retried next pass; the files stay on `/home` meanwhile. On
shutdown it stops without a final pass, and the next process uploads the rest. See
[logging-and-diagnostics § App request log](../observability/logging-and-diagnostics.md#app-request-log)
and [§ App log upload](../observability/logging-and-diagnostics.md#app-log-upload).

### `DanzQClientInitializer`

Registered only when `FeatureManagement:PublicApi` is `true` (which `AddPublicApiFoundation`
refuses in Production or with `PROD_DB`). It upserts the DanzQ client descriptor through
`IOpenIddictApplicationManager`. It has **no try/catch**, so a database error here fails host
startup rather than degrading. See [plans/public-api-authorization](../plans/public-api-authorization.md).

### `BackgroundQueueHostedService` and `BackgroundTaskQueue`

`IBackgroundTaskQueue` is a singleton in-memory queue of
`Func<IServiceScopeFactory, CancellationToken, Task>`: a `ConcurrentQueue` plus a `SemaphoreSlim`
counting items. `BackgroundQueueHostedService.ExecuteAsync` loops: `DequeueAsync` (blocks until
an item is available), then runs it with the root `IServiceScopeFactory` and the host's stopping
token. Each work item creates its own scope, so it never touches the request's disposed
`DbContext`.

Properties that follow from that design:

- **Serial.** One consumer, so work items run one at a time, in order.
- **Unbounded and in-memory.** Nothing limits the queue length, and anything still queued at
  shutdown or on a crash is lost.
- **Failures are isolated.** An exception from a work item is logged ("An error occurred during
  execution of a background task") and the loop continues. The current callers also catch and
  log inside their own lambdas.

The current producers are all fire-and-forget logging writes:

| Producer | Work item |
| --- | --- |
| `DMController` (server-side page-view logging) | Add a `UsageLog` row, update the user's `LastActive` / `HitCount` |
| `UsageLogController` (API, `POST` batch of client-side events) | Add the `UsageLog` rows, update the user's `LastActive` / `HitCount` |
| `SongSearch` (search logging) | Insert or bump the `Searches` row for this user and query |

`DMController` and `SongSearch` skip enqueuing while `Database` is unhealthy. See
[usage-tracking](../observability/usage-tracking.md) and
[saved-searches](../search/saved-searches.md) for what those writes mean. Tests use
`m4d.Tests/TestHelpers/TestBackgroundTaskQueue.cs`, which captures work items so a test can run
them explicitly ([testing-patterns](../dev-testing/testing-patterns.md)).

## `DatabaseRecoveryService`

A singleton that inline middleware calls on every request, right after the 4xx-tracking
middleware and before forwarded headers and authentication. While `Database` is `Unavailable`
and a connection string exists, it starts a throttled, fire-and-forget probe (at most one every
`ServiceHealth:DatabaseRetryInterval`, one at a time). On success it runs any migrations startup
deferred (it stays unavailable if they fail), marks `Database` healthy and re-runs `FixupStats`
in a fresh scope, so the parts skipped during a cold start get done. If
`DanceStatsManager.Instance` is still null (the hosted service never loaded the stats at all), it
logs a warning and skips `FixupStats`. The full behavior, and the cooldown interaction that can
make `/health/ready` report ready between failed probes, are in
[service-resilience § Recovery](service-resilience.md#recovery) and its Known issues.

## Recompute jobs

`GET /api/recompute/{id}` (`RecomputeController.Get`) is the entry point for scheduled
maintenance. It isn't behind cookie authentication. Instead:

1. `TokenRequirement.Authorize` checks for `Authorization: Token {base64(key)}`, where the key is
   `Authentication:RecomputeJob:Key`. Otherwise `401`.
2. `AdminMonitor.StartTask(id)` takes the process-wide admin task slot. If another admin task is
   running, `409`.
3. It dispatches on the part of `id` before the first `-`:

| `id` | Work |
| --- | --- |
| `songstats` | `IDanceStatsManager.ClearCache(dms, fromStore: true)`: rebuild `DanceStatsInstance` from the search index (`LoadFromAzure`), write the runtime `dance-environment.json`, and save the index's tag types (`UpdateAzureIndex(null, ...)`). This also refreshes each dance's `SpotifyPlaylist` id on the dance pages. |
| `subscription` | Find users whose `SubscriptionEnd` is earlier than `DateTime.Now` and remove `PremiumRole` from any who still have it. |
| anything else | Releases the slot (`CompleteTask(false, ...)`) and returns `400`. |

The work runs **inside the request**, not on the queue, and the response is `200`
`{ changed: true, message }`. A failure inside the work is recorded in `AdminMonitor` (so
`/Admin/Status` shows it) but the HTTP response is still `200`, with a message beginning
"Failed to". A Logic App can't tell success from failure by status code.

**Who calls it.** The Logic App definitions live in Azure, not in this repo. The inventory in
[spotify-playlist-automation](../music-services/spotify-playlist-automation.md) lists
**UpdateSongStats**, which calls `/api/recompute/songstats` every 6 hours, and
**UpdateSubscriptions**, which calls `/api/recompute/subscription` daily.
The same token also guards `GET /PlayList/UpdateBatch` and `UpdateBatchStatus`, which compete for
the same `AdminMonitor` slot.

An admin can do the same stats rebuild interactively with `/Admin/Operations/ClearSongCache` (a POST from
**Admin > Site Operations**), which also
clears `DanceMusicController`'s JSON cache and `UsersController`'s cache. The recompute endpoint
does not clear those two.

## Fire-and-forget admin jobs and `AdminMonitor`

Long-running admin operations don't use the queue. They take the `AdminMonitor` slot, grab a
transient `DanceMusicCoreService` (`Database.GetTransientService()`, which has its own
`DbContext`), and start a `Task.Run` that the request doesn't await:

- The Admin area: `SongsController.ModifyBySearch` and `RefreshBySearch`,
  `SearchIndexController.ReloadAllSongs`, `CatalogJobsController.Artists` and `SeasonalCleanup`
- `SongController`: `BatchAdminModify` and the `BatchProcess` family (`BatchCleanupProperties`,
  `BatchReloadSongs`, `BatchValidateTempo`, …)
- `PlayListController`: `Update`, `UpdateAll` / `UpdateBatch`, `Restore`, `RestoreAll`

`AdminMonitor` (`m4dModels/AdminMonitor.cs`) is a static, process-wide, single-slot tracker:
`StartTask` fails if anything is running, `UpdateTask` sets the phase and iteration,
`CompleteTask` records success or failure plus the last exception. `/Admin/Status` shows the
current state and `/Admin/Status/Reset` (a POST from **Admin > Site Operations**, which also
shows the current task) force-clears it. Because it's in memory, a restart mid-job
loses both the job and its status, and a job that never calls `CompleteTask` holds the slot until
someone resets it. The individual jobs are documented in
[bulk-operations](../users-admin/bulk-operations.md),
[playlist-management](../music-services/playlist-management.md) and
[individual-artists](../songs/individual-artists.md).

Two other singletons start their own background tasks: `ServiceHealthManager` sends failure
emails in a `Task.Run` ([service-resilience § Admin notifications](service-resilience.md#admin-notifications)),
and `ArtistIndexCache` loads and rebuilds the artist snapshot in the background
([individual-artists](../songs/individual-artists.md)).

## Known issues

- **Startup report precedes migrations.** The comment says the report is generated "AFTER
  database migrations", but migrations run later in `UseM4dPipeline`, so a migration failure
  never reaches the report or the startup email.
- **Recompute failures return `200`.** Only `AdminMonitor` records the failure.
- **`TokenRequirement` caches the key forever.** `SetSecurityToken` uses `??=`, so rotating
  `Authentication:RecomputeJob:Key` in App Configuration needs a restart. A header whose token
  isn't valid base64 makes `Convert.FromBase64String` throw, so the caller gets a `500` rather
  than a `401`.
- **Dead code.** The `TokenAuthorization` policy registered in `AddM4dApplication` isn't
  referenced by any `[Authorize]` attribute (callers use `TokenRequirement.Authorize` directly).
  `RecomputeController` still has a commented-out `RecomputeInfo` class and an unused
  `DoHandleRecompute` delegate.
- **`DanceStatsHostedService` blames the database for everything.** Any `Initialize` exception
  marks `Database` unavailable, which then turns on the Identity-area block and the readiness
  `503` even if the database is fine.
- **The queue drops work on shutdown.** Usage and search log writes queued at shutdown are lost.
  This is acceptable for logging but would not be for anything that must happen.

## Future improvements

- Move the startup report and failure email after migrations, or report the migration result
  separately.
- Return a non-2xx status (or `{ changed: false }`) when a recompute job fails, so the Logic App
  run shows as failed.
- Read the recompute key from configuration on each request, and treat a malformed header as
  `401`.
- Remove the unused `TokenAuthorization` policy and the dead code in `RecomputeController`, or
  switch the token-guarded endpoints to `[Authorize(Policy = "TokenAuthorization")]`.
- Narrow `DanceStatsHostedService`'s catch so only database failures mark `Database` unavailable.
- Wrap `DanzQClientInitializer` like the other hosted services, so it can't block startup, before
  the public API is enabled anywhere that matters.
- Check `Database` health in the API `UsageLogController` before enqueuing, as the other
  producers do.

## History

- 2021-07 (PR 186): `DanceStatsHostedService` added, loading dance stats at startup.
- 2022-05 (PR 295): `BackgroundTaskQueue` and `BackgroundQueueHostedService` added, with search
  logging as the first producer. PR 372 (2023-03) cleaned up the background tasks.
- 2022-06 (PR 301): `recompute/subscription` expires premium subscriptions.
- 2025-12 (#95): `DanceStatsHostedService` passes `ServiceHealthManager` into the stats load.
- 2026-01 (#97): `StartupInitializationService` added; App Configuration connects after the app
  starts listening.
- 2026-05 (#163): `DanceStatsHostedService` catches failures and starts in degraded mode.
- 2026-05 (#172): EF migrations run synchronously before `app.Run()`.
- 2026-06 (#180): `DatabaseRecoveryService` added.
- 2026-08 (#250): Startup moved into `AddM4dApplication` / `UseM4dPipeline` so `m4d.Sandbox` can
  share it.
- 2026-09 (#254): `DanzQClientInitializer` added behind the `PublicApi` flag.
- 2026-10-01: This document created.
- 2026-10-06: `AppConfigurationRecoveryService` added after a production App Configuration
  startup timeout left the app degraded until a manual restart; it completes the load in place.
- 2026-11-05: `DatabaseRecoveryService` runs migrations that startup deferred.
- 2026-11-16: `RequestLogUploader` added: copies the app request log to blob storage hourly.
- 2026-11-23: renamed `LogFileUploader` and run once per log; it now also copies the app log.

## Related

- [hosting-and-identity](hosting-and-identity.md): environments, deployment, health check probe,
  startup sequence from the hosting side
- [service-resilience](service-resilience.md): per-service degradation and recovery,
  `ServiceHealthManager`, health endpoints
- [spotify-playlist-automation](../music-services/spotify-playlist-automation.md): the Logic App
  inventory and `UpdateBatch`
- [bulk-operations](../users-admin/bulk-operations.md): the admin jobs that run under
  `AdminMonitor`
- [usage-tracking](../observability/usage-tracking.md) and
  [saved-searches](../search/saved-searches.md): what the queued writes record
- [runbooks/refresh-fallback-snapshots](../runbooks/refresh-fallback-snapshots.md): the
  dance-stats file the startup load falls back to
