# Spotify Playlist Automation

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-03 (batch failures logged and emailed; Logic App definitions checked)
**Code:** `m4d/Controllers/PlayListController.cs`, `m4d/Utilities/AdmAuthentication.cs`,
`m4d/Utilities/ServiceAccountPrincipal.cs`, `m4d/Services/ServiceAccountTokenStore.cs`,
`m4d/Services/ServiceAccountMonitor.cs`, `m4d/Utilities/MusicServiceManager.cs`,
`m4d/APIControllers/RecomputeController.cs`, `m4dModels/PlaylistBatchPolicy.cs`

How the recurring Spotify playlist jobs run, split by what triggers them and which Spotify
identity they run as. The manual procedures, including connecting the service account and
setting up the Logic Apps, are in
[runbooks/spotify-from-search-maintenance](../runbooks/spotify-from-search-maintenance.md).

Companion docs: [playlist-management.md](playlist-management.md) covers the `PlayList` data model,
admin UI, and CRUD. [music-service-api-calls.md](music-service-api-calls.md) covers the HTTP
layer and the Spotify OAuth token lifecycle. This doc covers only **what runs when, and as
whom**.

---

## Three Spotify identities

Every Spotify call gets its `Authorization` header from
`AdmAuthentication.GetServiceAuthorization(configuration, ServiceType.Spotify, principal)`
(`m4d/Utilities/AdmAuthentication.cs`). Which token that returns depends only on `principal`:

| `principal` | Token | Can do |
| --- | --- | --- |
| `null` / anonymous | App token: `SpotAuthentication`, `grant_type=client_credentials`, static `s_spotify` | Read public catalog data and **public playlists**. **Can't write any playlist.** |
| Signed-in user whose auth cookie carries Spotify tokens | User token: `SpotUserAuthentication`, `grant_type=refresh_token`, cached per username in `s_users` | Everything in the granted scopes (`playlist-modify-public`, `ugc-image-upload`, `user-read-email`), **as that Spotify user** |
| `ServiceAccountPrincipal` (server jobs that write) | Service-account token: `SpotServiceAccountAuthentication`, `grant_type=refresh_token`, refresh token loaded from the `ServiceAccountTokens` table, cached in `s_serviceAccounts` | The same scopes, **as the music4dance Spotify account**, with no browser session |

A user's refresh token exists only inside their ASP.NET auth cookie (`SaveTokens = true` →
`props.StoreTokens(...)` in `ExternalLogin.cshtml.cs`) and in the in-memory `s_users` cache, so
a request with no cookie can't act as that user. The **service account** fills that gap for the
music4dance Spotify account: an admin connects it once, and the refresh token is stored in the
database.

### The service account

- **Connecting.** `/Admin/SpotifyServiceAccount` (siteAdmin) shows the connection and a
  Connect/Reconnect button. `/Admin/SpotifyServiceAccount/Connect` challenges the normal `Spotify` OAuth
  handler with an `m4d:service-account` item on the `AuthenticationProperties`, which makes the
  handler add `show_dialog=true` (so the admin can switch to the music4dance Spotify account) and
  record the granted scopes. The handler's callback is the usual `/signin-spotify`, so no new
  redirect URI has to be registered with Spotify. It signs the result in to the Identity
  *external* cookie and redirects to `/Admin/SpotifyServiceAccount/Callback`, which reads the tokens,
  clears the external cookie and stores the connection. The admin's own site login doesn't
  change.
- **Storage.** `ServiceAccountTokenStore` (`IServiceAccountTokenStore`, singleton) keeps one
  `ServiceAccountTokens` row per `ServiceType`: the refresh token as an ASP.NET Data Protection
  payload (purpose `m4d.ServiceAccountToken.v1`), the Spotify account id and name, the granted
  scopes, `AuthorizedAt` (the start of the 6-month clock) and who connected it, plus
  `InvalidatedAt`/`InvalidReason` and `LastAlertSent`. `ExpiresAt` is `AuthorizedAt + 6 months`.
  If the Data Protection keys change so the token can't be decrypted, it's marked invalid.
- **Auth path.** Pass `new ServiceAccountPrincipal(ServiceType.Spotify, store)` (or
  `ServiceAccountMonitor.SpotifyPrincipal`) as the principal to any `MusicServiceManager` call.
  `SetupService` checks for that type **before** anything else. The principal's identity is
  unauthenticated, so it never touches `s_users`, and it never falls back to the app token: when
  the account isn't connected or is invalid, the call throws `SpotifyAuthExpiredException`.
- **Rotation.** If Spotify returns a new `refresh_token` on refresh, `CreateToken` swaps it into
  memory as before and calls `OnRefreshTokenRotated`, which the service-account auth overrides to
  write it back to the store. Rotation doesn't restart the expiry clock.
- **Rejection.** When Spotify rejects the refresh token, `GetServiceAuthorization` drops the
  cached service-account auth and marks the row invalid. `UpdateSpotifyFromSearch` lets
  `SpotifyAuthExpiredException` propagate, so the batch stops with a failed `AdminMonitor` status
  instead of failing every playlist one by one, and then runs the monitor check, which emails
  right away.
- **Expiry monitoring.** `ServiceAccountMonitor.CheckSpotify` runs after every `songstats`
  recompute (every 6 hours; `ServiceAccountMonitor` is one of the `IExpiringCredential`s that
  `CredentialExpiryMonitor` checks) and after a batch that hit a rejected token. It confirms Spotify still
  accepts the refresh token (only a real network call when no access token is cached), then,
  from 14 days before `ExpiresAt`, after it, or once the token is invalid, logs a warning and
  sends an **Action Needed** admin email through `ServiceHealthNotifier` (the
  `ServiceHealth:AdminNotifications` recipients). It emails at most once a day, except that a new
  rejection is reported at once.

Spotify refresh tokens expire **6 months after the original authorization**, and refreshing
doesn't reset the clock (see music-service-api-calls.md § Spotify Refresh-Token Expiration
Handling), so reconnecting the service account about twice a year is the remaining manual step.

---

## Category 1: Server-side, triggered by Azure Logic Apps

### Entry point

`GET /PlayList/UpdateBatch?type={PlayListType}&seasonal={true|false}` (`PlayListController.UpdateBatch`)

- `[AllowAnonymous]`, gated by `TokenRequirement.Authorize`: header
  `Authorization: Token {base64(key)}`, where the key is config
  `Authentication:RecomputeJob:Key`. It shares that key with `GET /api/recompute/{id}`
  (`songstats`, `subscription`).
- Accepts `type=SongsFromSpotify` (the default) and `type=SpotifyFromSearch`; any other type gets
  a `400`.
- `SpotifyFromSearch` runs as the service account. If it isn't connected, or its token was
  rejected, the response is **`424`** with `{success:false, reason:"The Spotify service account
  isn't connected"}` (or "needs to be reconnected"). 424 isn't in the Logic App's default retry
  list, so it fails once instead of retrying.
- `seasonal` applies only to `SpotifyFromSearch` (`400` otherwise). Omitted, it refreshes every
  active row. `seasonal=false` refreshes only the non-seasonal rows (the per-dance top-N lists),
  `seasonal=true` only the seasonal ones. `PlayList.IsSeasonal` is true for a name that starts
  with a non-TopN `BulkCreateFlavor` and a space ("Holiday Salsa", "Halloween Rumba"), which is
  how `BulkCreate` names them.
- Takes the single `AdminMonitor` slot (`"UpdateAllPlayLists"`). If another admin task holds
  it, the response is `409` with `{success:false, reason:"Another Admin Task is already running"}`.
- Starts `UpdateAllBase` in the background and returns **`200`**
  `{success:true, reason:"Kicked off Update Batch"}` right away. It returns `200` rather than
  `202` because the Logic App's HTTP *polling trigger* only fires a run on `200`.
- `GET /PlayList/UpdateBatchStatus` (same token) returns `{IsRunning, Succeeded, Status}` from
  `AdminMonitor`, for polling the outcome. The status starts with a count ("64 of 66 updated, 0
  unchanged, 0 not found, 2 failed, 0 skipped (owner not found)") ahead of the per-playlist
  results, and `Succeeded` is false for a batch that alerted (below) or stopped. It's replaced by
  the next admin task (the `songstats` recompute, at the latest), so it doesn't keep.
- **Failures are reported.** Each playlist update returns a `PlaylistUpdateResult` whose outcome
  is Updated, Unchanged, NotFound, Failed or SearchUnavailable (`m4dModels/PlaylistBatchPolicy.cs`).
  When a batch has failures, or `SongsFromSpotify` rows skipped because their owner isn't a site
  user, it logs one warning listing them, which reaches the production log files. A scheduled run
  (`UpdateBatch`, not the admin's `UpdateAll`) also sends a **Scheduled Task Failed** admin email,
  once per run and unthrottled, when `PlaylistBatchPolicy.ShouldAlert` says so:
  - `SpotifyFromSearch`: any failure, since each is a music4dance playlist left with old tracks.
    A seasonal search that finds no songs is Unchanged, not a failure: `BulkCreateHoliday`'s
    25-song gate counts all of a dance's songs, so a dance can get a Holiday or Halloween playlist
    with nothing seasonal to put in it. An empty Top 100 search is a failure.
  - `SongsFromSpotify`: only a run where nothing worked, counting 404s (NotFound) as not working,
    since some of the ~800 imports fail on any day. When that email arrives, check the Spotify
    connection first; a single failing import is left to the daily status.
  - If the search service is down, a `SpotifyFromSearch` batch stops at the first playlist rather
    than failing every one, and the email says to rerun once it's back (ServiceHealth's own
    Service Failure email covers the outage).
  - A batch that throws logs an error and emails too, except for a rejected service-account
    token, which `ServiceAccountMonitor` already emails about.

  Only `SongsFromSpotify` needs the row's owner (the import adds songs as them), so only that type
  skips a row whose `User` isn't found; `SpotifyFromSearch` writes as the principal it's given.

The Logic App definitions live in Azure (resource group `m4d-Web`), not in this repo. They call
the App Service's default host, `https://msc4dnc.azurewebsites.net`, rather than `www`, so they
skip the Cloudflare edge and its bot challenges (see
[cloudflare-migration](../plans/cloudflare-migration.md)). The app doesn't redirect that host,
and the calls carry a token rather than a cookie, so the host makes no difference to the app.

| Logic App | Call (on `https://msc4dnc.azurewebsites.net`) | Schedule (Pacific) |
| --- | --- | --- |
| UpdatePlaylists | `GET /playlist/updatebatch` (no `type`, so `SongsFromSpotify`) | Daily, midnight |
| UpdateSongStats | `GET /api/recompute/songstats` | Every 6 hours |
| UpdateSubscriptions | `GET /api/recompute/subscription` | Daily |
| RefreshTopNPlaylists | `GET /playlist/updatebatch?type=SpotifyFromSearch&seasonal=false` | Weekly, Sunday 1 am |
| RefreshSeasonalPlaylists | `GET /playlist/updatebatch?type=SpotifyFromSearch&seasonal=true` | Monthly, the 1st at 2 am |
| UpdateSpotify (disabled) | `GET /playlist/updatebatch` | Weekly; an older copy of UpdatePlaylists |

The owner chose weekly for the top-N lists and monthly, year round, for the Holiday/Halloween
lists (2026-10-08). The seasonal lists stay public all year, so a monthly refresh keeps them
current without churning them every week. Setting up the two refresh Logic Apps is a step in the
[runbook](../runbooks/spotify-from-search-maintenance.md#steps-set-up-the-scheduled-refreshes).
UpdateSongStats every 6 hours also means the dance-page playlist links refresh on their own (see
below) and the service account's expiry is checked four times a day.

### What each playlist type does under `UpdateBatch`

| `type` | Work | Spotify calls | Identity |
| --- | --- | --- | --- |
| `SongsFromSpotify` (default) | For each active playlist: `LoadServicePlaylist` → `LookupPlaylist` reads the tracks. New tracks (not in `SongIds`) become songs via `SongsFromTracks`, are merged with `MatchSongs(…, Merge)`, and are committed via `CommitCatalog`. `Name`/`Description` are refreshed. | Read only (`GET /playlists/{id}`, tracks) | App token (public playlists) |
| `SpotifyFromSearch` | For each active playlist (filtered by `seasonal`): run the saved search (`Data1`), take the Spotify ids, then `SetPlaylistTracks` | **Write**: `PUT /playlists/{id}/tracks` for the first 100, `POST` for the rest | Service account |

**Spotify-generated mixes aren't followed.** A Spotify id starting `37i9dQZF1E` is a generated
mix (genre, mood and seasonal mixes, radios, Daily Mixes; editorial playlists start
`37i9dQZF1D`), and `PlayList.IsSpotifyGeneratedMix` says so. An algorithm chooses a mix's contents
and they drift: three Halloween mixes kept adding non-Halloween Salsa and Bachata songs, with the
Halloween and Holiday tags, after the season. Those three rows were soft deleted by hand
(2026-11-29; SQL, not code), so the batch skips them, and nothing stops a new one being added, so
don't add one. Seasonal playlists people built (and Spotify's editorial ones) are imported all
year as before: the tags their owners chose are trusted. The tags the mixes had already added are
removed by the seasonal tag cleanup
([bulk-operations](../users-admin/bulk-operations.md#seasonal-tag-cleanup)).

`SetPlaylistTracks` splits the tracks into calls of at most 100 (Spotify's per-call limit): a
replace sends the first 100 with a `PUT` and appends the rest with `POST`s. An empty replace
still sends one `PUT`, which clears the playlist. Spotify itself enforces ownership: a row whose
playlist isn't owned by the service account reports `Failed to set playlist` and the batch goes
on to the next row.

`RecomputeController` (`/api/recompute/songstats`, `/api/recompute/subscription`) is also
Logic App-driven and shares the token. It competes for the `AdminMonitor` slot. `songstats`
rebuilds `DanceStatsInstance`, which publishes each dance's `SpotifyPlaylist` id (the
`SpotifyFromSearch` playlist whose `Name` matches the dance name) to the dance pages, and then
runs the service-account expiry check.

---

## Category 2: Browser-driven admin actions

These run from the admin UI (`/PlayList`, see playlist-management.md § Vue Index Page) and pass
the signed-in admin's `User` as `principal`. Before starting, each one calls
`SpotifyAuthorization()`, which primes the `s_users` cache from the current cookie. Any playlist
they write to belongs to **whichever Spotify account the admin's cookie is connected to**, so the
admin has to be signed in to the site through the music4dance Spotify account. (The owner signs
in to the site with that Spotify account for these.)

| Job | Action | Cadence | What it does |
| --- | --- | --- | --- |
| Refresh search-driven playlists by hand | `GET /PlayList/UpdateAll?type=SpotifyFromSearch` (or per-row `Update`) | Ad hoc; the scheduled runs above cover the routine refresh | The same work as `UpdateBatch?type=SpotifyFromSearch`, as the signed-in admin. These are the per-dance "Top 100 {Dance}" playlists linked from the dance pages, plus the seasonal ones. |
| Create top-N playlists | `GET /PlayList/BulkCreate?flavor=TopN` | When new dances pass 25 songs | For each dance with ≥ 25 songs that's missing its Spotify playlist or its `PlayList` row: `CreatePlaylist` (`POST /users/{id}/playlists` + cover image `PUT`), then adds a `SpotifyFromSearch` row (dance-votes search, `Count` 100, `User` = the signed-in admin). **It doesn't fill in tracks.** Fill them with `Update`/`UpdateAll`, or wait for the next scheduled refresh. |
| Create seasonal playlists | `GET /PlayList/BulkCreate?flavor=Holiday` / `Halloween` | Yearly, before the season | The same as above for "Holiday {Dance}" / "Halloween {Dance}", using `CreateCustomSearchFilter(occasion, dance)` and `Count = -1` (100). |
| Playlist statistics | `GET /PlayList/Statistics` | Ad hoc | `MusicServiceManager.GetPlaylists`, which lists the signed-in Spotify account's playlists (id, name, track count, description, link) through `GET /v1/me/playlists`, paged. Read-only. BulkCreate uses the same call, so this page is a safe pre-flight check. |
| Restore import bookkeeping | `GET /PlayList/Restore` / `RestoreAll` | Ad hoc / repair | Re-derives `SongIds` for `SongsFromSpotify` playlists. Read-only on Spotify. |

`BulkCreate` stays manual: it's rare, and it's where the duplicate-name and orphan issues below
bite, so it's worth a human look each time.

Customer-facing writes (`SongController.CreateSpotify` export and the
`SpotifyPlaylistController` "add to playlist" widget) also need a user token, but it's the
*customer's* own token and playlists. They're working as designed and aren't part of this
automation.

---

## Known issues

1. ~~**`UpdateBatch` held the HTTP request for the whole run.**~~ Fixed in #299.
2. ~~**Silent failure for `SpotifyFromSearch` in `UpdateBatch`.**~~ Fixed in #299 (rejected with
   `400`), and since superseded: it now runs as the service account.
3. ~~**`UpdateBatch` returned 500 on a bad token, and pseudo-JSON.**~~ Fixed in #299.
4. ~~**Track cap.**~~ Fixed with the service account: `SetPlaylistTracks` sends at most 100
   tracks per call.
5. **Shared-key naming.** `Authentication:RecomputeJob:Key` guards playlist updates too.
   That's fine, but the name is misleading.
6. ~~**`Restore` and `RestoreAll` have no `[Authorize]` attribute.**~~ Fixed in PR #296. Still
   open: `Restore` and `Update` call `AdminMonitor.StartTask` before loading the playlist
   and checking `Deleted`, so a bad or deleted id leaks the admin task slot.
7. **Name-keyed `ToDictionary` throws on duplicate names.** `BulkCreate` (both the Spotify list
   and the `PlayList` rows, deleted rows included) and `DanceStatsInstance.FixupStats` key by
   name. Two same-named playlists or rows throw `ArgumentException`, so BulkCreate fails with a
   500. On the `ClearSongCache` → `BuildInstance` path, FixupStats doesn't catch it (it only
   catches `SqlException`), so the cache rebuild fails too. The startup path, loading from
   AppData, logs it and skips the rest of FixupStats.
8. **BulkCreate orphans playlists when a row survives its Spotify playlist.** If the row exists
   but the Spotify playlist doesn't, `metadata ??= CreatePlaylist(...)` makes a new Spotify
   playlist, then `if (m4dExists) continue;` skips updating the row. The row keeps the dead id,
   and each later run creates yet another orphan.
9. **Dead branch in TopN sizing.** Dances with `SongCount < 25` are skipped at the top of the
   loop, so the later `if (ds.SongCount < 25) count = 25;` never runs.
10. ~~**`GetPlaylists` calls `GET /v1/playlists`.**~~ Fixed in #333: it calls `GET /v1/me/playlists`.
11. ~~**Token responses are logged.**~~ Fixed in #338: `AdmAuthentication` no longer logs the raw
    token response, rotated refresh tokens, or the access token, so the service account's tokens
    stay out of the logs too. Tokens logged before #338 remain in App Service log history.
12. ~~**Batch failures were silent.**~~ Fixed 2026-12-03: per-playlist failures went only into the
    `AdminMonitor` status and the Logic App saw a 200, so the seasonal playlists missed two monthly
    refreshes unnoticed (see History). Now logged and, for scheduled runs, emailed.
13. ~~**`SpotifyFromSearch` rows needed an owner with an account.**~~ Fixed 2026-12-03: the batch
    skipped any row whose `User` wasn't found, though the update writes as the service account
    and never uses the owner.

## Future improvements

- Apple Music curated playlists can reuse the same shape: `ServiceAccountTokens` and the store
  are keyed by `ServiceType`, and `ServiceAccountPrincipal` carries the service. Apple would need
  its own connect flow (a Music User Token, also about a 6-month lifetime), a
  `SetupServiceAccount` branch, and different "refresh" semantics, since Apple's playlist API is
  mostly add-only.
- A token-gated `BulkCreate`, if creating new seasons' playlists by hand becomes a chore.

## History

- 2026-09-25: Documented from the code; Logic App inventory taken. The daily UpdatePlaylists
  run "failed, then succeeded on retry". The first call timed out because `UpdateBatch` held the
  request for the whole import. The retry got `200 {success:false, "Another Admin Task is
  already running"}`, which the Logic App counted as success, while the real import finished
  unobserved.
- 2026-09-29 (#299): `UpdateBatch` returns immediately with real status codes, rejects
  `SpotifyFromSearch`, and gained `UpdateBatchStatus`. Interactive `UpdateAll` also runs in the
  background now.
- PR #296: `[Authorize(Roles = "dbAdmin")]` added to `Restore` / `RestoreAll`, with a test that
  every action declares authorization.
- 2026-10-01: The runbook and the automation plan moved to their own documents.
- 2026-10-08: The Spotify service account shipped (the plan is folded in here and deleted):
  `ServiceAccountTokens` table, the admin connect flow, `ServiceAccountPrincipal`, expiry
  alerts from `songstats`, `UpdateBatch?type=SpotifyFromSearch&seasonal=`, and chunked
  `SetPlaylistTracks`. Schedules chosen: weekly top-N, monthly seasonal.
- 2026-11-04: Inventory retaken (six Logic Apps, including UpdateSubscriptions and the disabled
  UpdateSpotify). All six moved from `www.music4dance.net` to `msc4dnc.azurewebsites.net` ahead
  of the Cloudflare proxy.
- 2026-11-29: The three Spotify-generated mixes were soft deleted, and imports no longer fetch
  album and artist genres (Spotify deprecated them). See
  [genre-tag-quality](../plans/genre-tag-quality.md).
- 2026-12-03: The Holiday and Halloween playlists hadn't been rewritten by the 2026-11-01 or
  2026-12-01 RefreshSeasonalPlaylists runs: their Updated dates were 2026-09-21 or 2026-11-17 (a
  manual run), while the Top 100 rows updated weekly. Both Logic App runs got a 200, and the
  Logic App URL, the playlists' owner and the service account all checked out. The per-playlist
  results were gone, so the cause isn't confirmed; the likely one is the playlists' stored
  searches, which #457 (deployed 2026-12-02) stopped using for seasonal playlists. A manual
  Run Trigger then updated every seasonal playlist. Batch failures are now logged and emailed
  (Known issue 12).

## Related

- [runbooks/spotify-from-search-maintenance](../runbooks/spotify-from-search-maintenance.md)
- [playlist-management](playlist-management.md)
- [content-pages](../pages/content-pages.md): where `SpotifyFromSearch` playlists are embedded (dance details, custom searches)
- [music-service-api-calls](music-service-api-calls.md)
- [background-work-and-startup](../infrastructure/background-work-and-startup.md): `RecomputeController`, the shared token, and `AdminMonitor`
- [service-resilience](../infrastructure/service-resilience.md): `ServiceHealthNotifier` and the admin notification emails
- [payments-and-premium](../users-admin/payments-and-premium.md): what `/api/recompute/subscription` does
- [dance-domain-model](../dances/dance-domain-model.md): what the `songstats` recompute rebuilds
