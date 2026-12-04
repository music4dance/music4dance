# Admin Section Reorganization

**Type:** Plan
**Status:** Partially implemented (phases 1 to 7 are done: role consolidation, navigation, removals, backups, the Site & Data and Songs & Tags pages, the Diagnostics pages, and the Admin area controller split)
**Last verified:** 2026-12-03
**Code:** `m4d/ClientApp/src/config/adminNav.ts`, `m4d/Areas/Admin/`, `m4d/Areas/Identity/UserManagerHelpers.cs`

Phases 1 to 7 have shipped; [Done so far](#done-so-far) says what changed from this plan along
the way. What's left is deleting the retired roles (8). The
shipped pages are described in [admin-pages](../users-admin/admin-pages.md). The "What's wrong today" section below describes the admin area before this
plan started.

The admin area has grown one link at a time. It now has 15 top-level entries, a menu and an index
that list different things, a 925-line Diagnostics page, and two grab-bag pages ("Initialization
and Cleanup" and "Uploads and Backups") that mix current tools with dead and broken ones from
before songs moved into the search index. This plan groups the admin area into six sections,
drives the menu and the index from one shared list, splits Diagnostics into pages, and removes
the legacy tools along with the code behind them.

## Goals

1. **One list of admin pages.** The menu and the index can't drift apart again.
2. **Two levels.** Sections with pages under them: expandable groups in the menu, a nested list
   on the index.
3. **Diagnostics becomes a section.** Its separate concerns get their own pages, and Ranked
   Search moves in with them.
4. **Every page has an obvious home.** Initialization and Cleanup and Uploads and Backups are
   split up by what each tool actually does.
5. **Remove what we don't use.** The old Tasks list, the title-based Merging list, the tail and
   delta backups, the per-customer upload presets, dead links and no-op actions all go, along with
   the code behind them.
6. **One admin role.** `showDiagnostics` and `dbAdmin` are held by the same people (the site
   owner and their aliases), so they become one role, `siteAdmin`.
7. **Tighten as we go.** Actions that change state become POSTs.

Non-goals: rewriting the Razor admin pages in Vue (the existing Vue admin pages stay as they
are), and changing the filter-driven batch tools in the song list's admin footer
(`AdminFooter.vue`). Those stay where they are, because they act on the current search.

## What's wrong today

### The menu and the index have drifted

`Index.cshtml` and the Admin dropdown in `MainMenu.vue` both carry a "keep in sync" comment, and
they've drifted anyway:

| Entry | Index | Menu |
| --- | --- | --- |
| Ranked Search (#457) | yes | **missing** |
| Partner API Unmatched Tracks (#452) | yes | **missing** |
| Raw Search | **missing** | yes |
| Tags | `/Admin/Tags` (a page of 5 links) | `/Tag/List` |
| Partner API keys (`/PartnerKeys`), Playlist Statistics | reachable only from inside other pages | same |

The index also shows its first block to `showDiagnostics` and the rest to `dbAdmin`, while the
menu shows everything, but only to `dbAdmin` (`MenuContext.isAdmin`).

### Diagnostics is several pages in one

`Diagnostics.cshtml` (925 lines) holds environment info, credential expiry, memory and GC,
memory dumps, logging controls, feature flags, diagnostic counters, song lookup forms ("History",
"Songs Modified By", "ListSongs"), the active search index switch, tag duplicates, rate limiting,
crawler throttle, Meta short-circuits, authentication security, the 4xx table and bot stats.
Every memory action (`ForceGarbageCollection`, `CreateMemoryDump`, `ResetAdmin`,
`DumpCleanupCount`) re-renders the whole page, so each one runs all of the security tracker
queries again.

### Initialization and Cleanup is a grab bag

| Block | What it actually is | Problem |
| --- | --- | --- |
| Search Indexing | Per-index operations (reset, reload all songs, add missing fields, update to the next version), Artists field status, individual-artists and seasonal-cleanup batch jobs | Index operations mixed with catalog data fixes |
| Initialization Tasks | Reload song stats and dances, export fallbacks, update sitemap | Site operations |
| Update Warning, Test Keys | Site operations | |
| Clean Up | A "Cleanup Properties" link to `/Admin/CleanupProperties` | **Dead link**: no such action. The working version is Clean > Properties in the song list's admin footer (`Song/BatchCleanupProperties`). |
| Merging | Four title-based Merge Candidates levels, Finish Merge Session, AutoMerge | Replaced by the shared-id review queue (#381) and the simple-merge editor (#383) |
| Merge Songs | A form with two hard-coded song GUIDs | Left-over scratch form |
| Old Tasks | `RestoreDatabase` (migrate and seed) and `Reseed` | Startup already applies migrations and runs `SeedData` (`M4dApplicationExtensions`). The private `RestoreDb` is still needed by `ReloadDatabase`'s Reload mode. |

### Uploads and Backups carries pre-index leftovers

See [data-layer § Admin backup files](../infrastructure/data-layer.md#admin-backup-files) for
the full table. In short:

| Link | State |
| --- | --- |
| Backup the Database; Users / Dances / Tags / Playlists / Searches | **Used.** The partial backups write the same `backup-YYYY-MM-DD.txt` file name as the full one, so a partial backup can be mistaken for a full one. |
| Backup – No Songs; Backup (with lookup history) | Same output as the full backup. Songs haven't been in SQL since 2016, and `useLookupHistory` only changes the file name. |
| Backup tail (150, 500, today, yesterday & today) | **Broken.** `SerializeSongs` is called without `await`, so the song section is a `Task` type name, and the playlist section is actually tags. |
| Backup Index | **Used** |
| Backup Index tail (150, yesterday & today) | `IndexBackup` ignores `count` and `from`, so these produce full backups |
| Export to CSV | Customer-style full CSV. Keep. |
| Backup Delta | **Broken, and obsolete.** Added in 2016: you upload a list of song ids you already have, and it returns every song *not* in that list. It existed to bring a local SQL copy up to date before songs moved to the index. It still reads songs from SQL, the form posts `FileUpload` while the action takes `file`, and the call isn't awaited. |
| Reload the Database (Reload / Update / Admin) | **Used** (`reload-local-data` skill) |
| Reload / Update the Index | **Used** (`reload-local-data` skill). The target indexes are three hard-coded submit buttons instead of `GetAvailableIds()`. |
| Clone the Index | Index operation, not a backup |
| Load Usage Data (non-production) | Used occasionally. Keep. |
| Fixup User | One-off repair for the username-reuse bug (Azure DevOps PR 537, 2025-01) |
| Upload Catalog presets: Ithaca, DWTS (hard-coded "Season 20 / Episode 5" tags), Paul, Rhett | Per-customer presets for one-time imports |

### Other dead or invisible tools

- `FlushTelemetry`: a no-op, and nothing links to it.
- `AzureFacets` (the "Azure Tags" links on `/Admin/Tags`): writes the facets at `Information`
  level, and the app's file logs keep only `Warning` and above, so in production the output goes
  nowhere.
- `DumpCleanupCount`: writes `Song.s_cleanupCounts` to `Trace`, which also goes nowhere in
  production. `DiagnosticCounters` already exists for exactly this.
- Diagnostics still shows the stale `Configuration:Registration:CaptchaEnabled` key (flagged in
  [configuration-and-feature-flags](../infrastructure/configuration-and-feature-flags.md)).

### Roles and HTTP verbs are inconsistent

- Two roles, `showDiagnostics` and `dbAdmin`, gate the admin area, but the same accounts hold
  both. The split only creates mismatches: the index shows part of its list to `showDiagnostics`,
  the menu shows only to `dbAdmin`, and a few `showDiagnostics` actions are more dangerous than
  some `dbAdmin` ones.
- These `GET` actions change state: `ResetSearchIdx` (empties an index, and needs only
  `showDiagnostics`), `UpdateSearchIdx`, `CloneIdx`, `ClearSongCache`, `ReloadDances`,
  `UpdateSitemap`, `ResetAdmin`, `RestoreDatabase`, `Reseed`, `AzureFacets`, `DumpCleanupCount`
  and `ExpireMySpotifyConnection`.
- `BackupDatabase` and `IndexBackup` need only `showDiagnostics`, but the user section contains
  password hashes, security stamps and emails (flagged in
  [contributor-test-environments](../dev-testing/contributor-test-environments.md)).

### AdminController is 2,735 lines

It holds commands, catalog uploads, backups, search index operations, diagnostics, the Spotify
service account and the batch jobs, all in one file.

## Proposed hierarchy

Six sections. Every existing URL that something outside the admin pages depends on is kept (see
[Things that depend on admin URLs](#things-that-depend-on-admin-urls)). New pages are marked
**new**, and pages carved out of an existing one are marked **split**.

```text
Admin (/Admin)
|
+-- Users & Activity
|   +-- Users                         /ApplicationUsers
|   +-- Activity Log                  /ActivityLog
|   +-- Usage Log                     /UsageLog
|   +-- Saved Searches (all users)    /Searches?user=all&showDetails=true
|
+-- Songs & Tags
|   +-- All Songs                     /Song/FilterSearch?filter=Advanced----------3
|   +-- Admin Search                  /Admin/Songs/Search           (modify/refresh by editor and dates)
|   +-- Raw Search                    /Song/RawSearchForm
|   +-- Song Lookup            new    /Admin/Songs/Lookup           (recently modified/created, songs by editor, list from id file)
|   +-- Shared Song Ids               /SharedIds
|   +-- Catalog Jobs           split  /Admin/CatalogJobs            (individual artists, seasonal tag cleanup)
|   +-- Upload Catalog                /Admin/UploadCatalog          (generic, Album, DWTS)
|   +-- Export Songs to CSV           /Admin/Songs/ExportCsv
|   +-- Tags                          /Tag/List                     (+ tag duplicates, cleanup, index facets)
|
+-- Playlists & Music Services
|   +-- Playlists                     /PlayList
|   +-- Playlist Statistics           /PlayList/Statistics
|   +-- Spotify Service Account       /Admin/SpotifyServiceAccount
|
+-- Partner API
|   +-- Clients                       /PartnerKeys/Clients          (per-client Usage from here)
|   +-- Unmatched Tracks              /PartnerKeys/Unmatched
|   +-- My Keys                       /PartnerKeys
|
+-- Site & Data
|   +-- Site Operations        split  /Admin/Operations             (was InitializationTasks)
|   +-- Search Index           split  /Admin/SearchIndex
|   +-- Backup & Restore       split  /Admin/Backups                (was UploadBackup)
|
+-- Diagnostics
    +-- Overview               split  /Admin/Diagnostics
    +-- Traffic & Security     split  /Admin/Traffic
    +-- HTTP 4xx Errors        split  /Admin/Http4xx
    +-- Memory                 split  /Admin/Memory
    +-- Logging                split  /Admin/Logging
    +-- Ranked Search                 /Admin/RankedSearch
```

Why these groupings:

- **Songs & Tags** holds everything that looks at or changes catalog content. The index-wide
  data fixes (individual artists, seasonal cleanup) move here from the Search Indexing block:
  they're song edits that happen to run over a whole index, not index maintenance. Export to CSV
  is a catalog export, not a backup you'd restore, so it's here too. Tags is small enough to be
  one entry here instead of its own section.
- **Site & Data** holds the three pages that act on the running site or its stores as a whole.
  Search Index gets its own page because it's the thing you check before and after every schema
  rollout (see [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md)).
- **Diagnostics** is read-mostly. It's where you look when something's wrong. Ranked Search is
  mostly a cache inspector (what each ranked list holds, when it was built, and a Clear button),
  so it belongs here.
- **Partner API** stays separate from Playlists & Music Services because it has its own users
  (partner developers) and its own page conventions.

### What goes on each split page

Every page below requires `siteAdmin`.

#### Site Operations (`/Admin/Operations`)

- Update warning banner (`UpdateWarning`, persisted or not)
- Reload song stats (from the store, or from the file), Reload dances
- Export fallbacks, Update sitemap
- Test keys toggle
- Current admin task status (`AdminStatus`) and Reset Admin

#### Search Index (`/Admin/SearchIndex`)

- A table with one row per available index: name, whether it's the active one, code and config
  version, Artists field present or absent, coverage, and the schema-cache refresh time
- Per-row actions: Make active (`SetSearchIdx`, moved from Diagnostics), Reset, Reload all songs,
  Add missing fields, Clone from the default index (moved from Backups)
- Update `{default}` to `{next}` when a next version exists
- The `ArtistIndex` feature flag state

**Backup & Restore** (`/Admin/Backups`); see [Backups](#backups) below.

#### Catalog Jobs (`/Admin/CatalogJobs`)

- An index picker (default: the active index), then Individual artists (Report / Apply /
  ApplyChanged) and Seasonal tag cleanup (Report / Apply)
- A note linking to All Songs that explains the filter-driven batch tools (Clean, Update,
  Multi-Edit) live in the song list's admin footer and act on the current search

#### Song Lookup (`/Admin/Songs/Lookup`)

- Songs sorted by modified date, songs sorted by created date
- Songs modified by a user (`Song/FilterUser`)
- List songs from an uploaded id file (`Song/List`)

#### Tags (`/Tag/List`, the existing page, extended)

- Tag duplicates (`TagManager.Duplicates`), moved from Diagnostics
- A link to the public tag cloud (`/Tag`), which replaces the `/Admin/Tags` page of links
- **Index facets**: three buttons (Dances, Song tags, Dance tags) that open `/Tag/Facets?set=…`, a
  read-only page that runs `SongIndex.GetTagFacets` and shows each category as a table of tag and
  count (top 100). The facet sets are the three the `/Admin/Tags` links use today. Each request
  is a search query, so the facets load on demand rather than every time the Tag List opens.

#### Diagnostics Overview (`/Admin/Diagnostics`)

- Start time and uptime, environment, build flavor, App Configuration sentinel
- Expiring credentials
- Feature flags
- Diagnostic counters (with the old `Song` cleanup counts folded in), music service call counters
- Search index summary: `Enviroment`, `Active Index`, and the code and config versions, with a
  link to Search Index. **The `reload-local-data` script scrapes these labels.** Keep them
  verbatim, or update the script in the same PR.
- An "at a glance" row that links to each sub-page: 4xx count in the last hour, rate-limited
  requests in the last hour, failed sign-ins in the last hour, working set
- Test hooks: Throw an exception, Expire my Spotify connection

**Traffic & Security** (`/Admin/Traffic`): rate limiting (by hour, top IPs, linking to
`/Admin/Traffic/IpDetail`), crawler throttle, Meta short-circuits, authentication security, bot stats.

**HTTP 4xx Errors** (`/Admin/Http4xx`): the filterable table and the CSV export
(`/Admin/Http4xx/ExportCsv`).

**Memory** (`/Admin/Memory`): GC snapshot, force GC, memory dumps (create, download, delete). The
memory actions redirect back here instead of re-rendering the whole Diagnostics page.

**Logging** (`/Admin/Logging`): current level, set level, emit a test log at each level.

## Navigation: one source for the menu and the index

Done in phase 2, and described in [admin-pages § Navigation](../users-admin/admin-pages.md#navigation).
Phase 2 pointed the tree at the pages of the time; phases 3 to 6 replaced the Site & Data, Songs &
Tags and Diagnostics entries with the pages below. The server drift-guard test was built (`AdminNavigationTests`), and its
`NotAPage` list shrinks as the later phases turn state-changing `GET`s into `POST`s.

Add `m4d/ClientApp/src/config/adminNav.ts`, a typed tree:

```ts
export interface AdminNavItem {
  title: string;
  href: string;
  description?: string; // shown on the index, not in the menu
}
export interface AdminNavSection {
  key: string; // "diagnostics"
  title: string;
  items: AdminNavItem[];
}
export const adminNav: AdminNavSection[] = [ ... ];
```

- **Menu** (`MainMenu.vue`): the Admin dropdown renders "Admin index" followed by one collapsible
  header per section. Clicking a header expands it in place (accordion: one section open at a
  time) and doesn't close the dropdown (`auto-close="outside"`). The open section is remembered in
  `sessionStorage`. On the page you're on, its section starts open. This works the same in the
  collapsed mobile navbar.

  ```text
  Admin v
  +--------------------------------+
  | Admin index                    |
  | > Users & Activity             |
  | > Songs & Tags                 |
  | > Playlists & Music Services   |
  | > Partner API                  |
  | > Site & Data                  |
  | v Diagnostics                  |
  |     Overview                   |
  |     Traffic & Security         |
  |     HTTP 4xx Errors            |
  |     Memory                     |
  |     Logging                    |
  |     Ranked Search              |
  +--------------------------------+
  ```

- **Index** (`/Admin`): becomes a small Vue page app (`src/pages/admin-index/`, wrapped in
  `PageFrame`) that renders the same tree as a nested list, with each item's description. With one
  admin role there's nothing to filter: whoever can open `/Admin` can open everything it lists.
  The `[Authorize]` attributes still decide access.
- **Menu visibility**: the Admin dropdown is shown when `MenuContext.isAdmin`, which checks for
  `siteAdmin`.
- **Breadcrumbs**: add `BreadCrumbItem.BuildAdminTrail(title, sectionTitle)` so every admin page
  shows Home > Admin > Section > Page. The section crumb links to `/Admin#<key>`, where the index
  renders an anchor per section.
- **Drift guard**: a Vitest test that checks every `adminNav` href is unique and every section has
  items, and that the menu renders every item for a `siteAdmin` context. Optionally, a server test
  that reflects over the admin controllers' parameterless `GET` page actions and checks that each
  one either appears in `adminNav.ts` or is on an explicit "not a page" allow-list. That makes
  "added to the index but not the menu" fail CI instead of being found later.
- Replace the two "keep in sync" comments with a pointer to `adminNav.ts`.

## Backups

The Backup & Restore page keeps what's used and drops the rest.

### Back up

- Back up the database: users, dances, tags, playlists and searches. `backup-YYYY-MM-DD.txt`.
- Back up one table: Users, Dances, Tags, Playlists or Searches. These are still useful for
  pulling one table, for example searches to debug [#329](https://github.com/music4dance/music4dance/issues/329).
  The file is named after the table, `backup-YYYY-MM-DD-users.txt`, so it can't be mistaken for a
  full backup. Take the sections as one `tables` parameter
  (`?tables=users,playlists`) instead of five negated booleans.
- Back up the index: `index-YYYY-MM-DD.txt`, with an index picker (`IndexBackup` already takes
  `name`).

### Restore

- Reload the database from a backup file, with the three modes explained inline: Reload (wipe and
  load), Update (incremental), Admin (incremental, with songs applied through `AdminEditSong`).
- Load an index from a backup file: a target index picker built from `GetAvailableIds()`, and a
  "Reset the index first" checkbox in place of the two near-identical forms. Ask for confirmation
  when the target is the production index.
- Load usage data (non-production only, unchanged).

### Removed

- Backup – No Songs, Backup with lookup history (`songs` and `useLookupHistory` parameters, and
  the commented-out DBKILL song block)
- The four Backup tail links and the `BackupTail` action
- The two index "tail" links
- Backup Delta and the `BackupDelta` action
- Fixup User: the form, `AdminController.FixupUser` and `SongIndex.FixupUser`. It took an index
  backup and a user name, found the edit blocks that user made in the backup, and in the live
  index put that name back on the matching edit blocks (matched by timestamp). It was a one-off
  repair for the username-reuse bug (2025-01) and has latent bugs: it dereferences a song that
  isn't in the live index, indexes at -2 when no timestamp matches, has the wrong stop condition,
  and reports only through `Trace`. Recover it from git history if a similar repair is ever
  needed.
- Clone moves to Search Index
- Catalog uploads and Export to CSV move to Songs & Tags

`ReloadDatabase`'s Reload mode still parses a song section it never saves (see
[data-layer § Future improvements](../infrastructure/data-layer.md#future-improvements)). That's
left as is.

`DanceMusicService.SerializeSongs` has no callers once `BackupTail` and `BackupDelta` are gone,
so it goes too. The `from` overloads of `SerializeUsers`, `SerializeDances` and `SerializeTags`
lose their only caller. `SerializeSearches(from:)` has tests (`SearchesTests`), so check whether
anything else relies on it before removing it.

**Upload Catalog**: keep the generic form, Upload Album and the DWTS preset. Drop the Ithaca,
Paul and Rhett presets. The DWTS preset hard-codes `Episode 5` and `Season 20` in its tags, so
each import means editing them. Have the preset fill in only the fixed tags
(`United States:Other|DWTS:Other`) and add Season and Episode fields to the form that become the
`Season N:Other` and `Episode N:Other` tags, built with the tag classes rather than by string
concatenation. Keep the presets as a small named list in the controller instead of hand-built
links in the view.

## Removals

| Remove | Code that goes with it | Notes |
| --- | --- | --- |
| Old Tasks: Restore the Database, Rerun seed function | `RestoreDatabase` and `Reseed` actions | Startup migrates and seeds. Keep the private `RestoreDb` for `ReloadDatabase`. |
| Merging list, Finish Merge Session, AutoMerge | Everything listed in the local draft `local/issue-legacy-merge-candidates.md`: `SongController.MergeCandidates` / `ClearMergeCache`, the `"MergeCandidates"` case in `SongFilter.VueName`, `MergeManager` candidate clustering and auto-merge, `MergeCluster`, the candidate cache in `DanceMusicCoreService`, `MergeManagerTests` / `FilterLengthTests`, and the matching sections of [song-merge-algorithm](../songs/song-merge-algorithm.md) | Keep `SimpleMergeSongs`, the title normalization `MergeFromTitle` uses, and `.NoMerge` (the shared-id queue honors it). That draft said to wait until the shared-id merge batch had run. It has, and the editor has been in use since 2026-11. |
| Merge Songs form with hard-coded GUIDs | View only | The Multi-Edit > Merge in the song list does this |
| Cleanup Properties link | View only (it points at an action that doesn't exist) | |
| `FlushTelemetry` | Action | No-op, nothing links to it |
| `AzureFacets` and the `/Admin/Tags` page | Action and view. `SongIndex.GetTagFacets` stays. | Replaced by the index facets on the Tags page |
| `DumpCleanupCount` | Action, `Song.DumpCleanupCount` | Fold `s_cleanupCounts` into `DiagnosticCounters`, so the counts appear on the Overview |
| Stale `CaptchaEnabled` line on Diagnostics | View only | |
| Backup leftovers | See [Backups](#backups) | |
| The retired `dbAdmin` and `showDiagnostics` roles | See phase 8 | |

## Roles and verbs

### One role: `siteAdmin`

Done in phase 1. `showDiagnostics` and `dbAdmin` are now one role, `siteAdmin`, and existing users
are converted at startup in every environment. See
[account-management § Roles](../users-admin/account-management.md#roles).

### Verbs

- **Every state-changing action is a `POST`** with `[ValidateAntiForgeryToken]`, and a JavaScript
  `confirm()` when it's destructive. That covers `ResetSearchIdx`, `UpdateSearchIdx`, `CloneIdx`,
  `ClearSongCache`, `ReloadDances`, `UpdateSitemap`, `ResetAdmin`, `ClearRankedSearch` (already a
  `POST`) and `ExpireMySpotifyConnection`.
- `BackupDatabase` and `IndexBackup` stay `GET`, because they're downloads with no side effects
  beyond writing the file.
- `ClearCache` on `UsageLog` and `ApplicationUsers` becomes a `POST` while those pages are being
  touched.

Extend `AdminControllerAuthorizationTests` with the newly POST-only actions. Add a test that
reflects over every controller and fails if any `[Authorize]` attribute still names `dbAdmin` or
`showDiagnostics`.

Out of scope, but worth a follow-up issue: the song list admin footer's Clean and Update entries
are `GET` links that start batch jobs over the current filter (`Song/Batch*`). They should become
`POST` forms too.

## Code organization

`AdminController` becomes an MVC area, `Admin`, with one controller per admin page (or per small
group of pages), all derived from one base class:

```csharp
[Area("Admin")]
[Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
public abstract class AdminControllerBase(...) : DanceMusicController(...)
```

- **Routes.** The standard area route, `{area:exists}/{controller=Home}/{action=Index}/{id?}`, gives
  every page a URL under `/Admin`: `/Admin` (the index, `HomeController`), `/Admin/Memory`,
  `/Admin/Memory/CreateDump`, `/Admin/Backups/LoadIndex`. Keeping the `/Admin` prefix keeps
  `CacheControlMiddleware`'s edge-cache exclusion, the breadcrumb root and the admin namespace.
- **Authorization** is declared once, on the base class, instead of on every action. A test
  checks that every controller in the area derives from it.
- **Dependencies.** Each controller takes only what it uses: the trackers go to Diagnostics,
  Traffic and HTTP 4xx, the logger options to Logging.
- **Shared helpers** (`StartAdminTask`, `CompleteAdminTask`, `FailAdminTask`, `EnsureAppData`)
  already live in `DanceMusicController`, so they need no move. A new
  `RedirectToAdminStatus()` there replaces the `RedirectToAction("AdminStatus", "Admin", ...)`
  calls in the song, playlist and shared-id controllers.
- **Views** move to `Areas/Admin/Views/{Controller}/`, with the area's own `_ViewImports` and
  `_ViewStart`. The partials shared across admin pages go to `Areas/Admin/Views/Shared/`.
- **Links** within the area need only the controller name. Links from the area to the rest of the
  site name `area = ""`, as the layout's footer links now do.
- **No redirects.** Nothing outside the site links to the old URLs, so the old names
  (`InitializationTasks`, `UploadBackup`, `Diagnostics?http4xxFilter=`) go rather than redirect.
  `BackupDatabase` still refuses its old per-table flags with a 400, because ignoring them would
  download the user table to someone who asked for a partial backup. The skills, scripts and docs that name admin URLs are
  updated in the same PR.

| Controller | Page | Actions |
| --- | --- | --- |
| `Home` | Admin index | `Index` |
| `Status` | Current admin task | `Index`, `Reset` |
| `Operations` | Site Operations | `Index`, `UpdateWarning`, `ClearSongCache`, `ReloadDances`, `ExportFallbacks`, `UpdateSitemap`, `ToggleTestKeys` |
| `SearchIndex` | Search Index | `Index`, `SetActive`, `Reset`, `ReloadAllSongs`, `AddFields`, `Clone`, `Update` |
| `Backups` | Backup & Restore | `Index`, `BackupDatabase`, `BackupIndex`, `ReloadDatabase`, `LoadIndex`, `LoadUsage`, `LoadUsageFromAppData` |
| `Songs` | Admin Search, Song Lookup, Export to CSV | `Search`, `ModifyBySearch`, `RefreshBySearch`, `Lookup`, `ExportCsv` |
| `CatalogJobs` | Catalog Jobs | `Index`, `Artists`, `SeasonalCleanup` |
| `UploadCatalog` | Upload Catalog | `Index` (GET form, POST upload), `Commit`, `Preview`, `CommitPreview` |
| `SpotifyServiceAccount` | Spotify Service Account | `Index`, `Connect`, `Callback` |
| `Diagnostics` | Overview | `Index`, `ExpireMySpotifyConnection`, `ThrowException` |
| `Traffic` | Traffic & Security | `Index`, `IpDetail`, `ToggleRateLimitLogging` |
| `Http4xx` | HTTP 4xx Errors | `Index`, `ExportCsv` |
| `Memory` | Memory | `Index`, `CaptureGcSnapshot`, `ForceGarbageCollection`, `CreateDump`, `DownloadDump`, `DeleteDump`, `DeleteAllDumps` |
| `Logging` | Logging | `Index`, `SetLevel`, `TestLog` |
| `RankedSearch` | Ranked Search | `Index`, `Clear` |

The users, partner API, playlist, shared-id and tag pages keep their own controllers and URLs
outside the area.

## Things that depend on admin URLs

Update these in the same PR as the change that affects them:

| Dependent | What it uses | Change |
| --- | --- | --- |
| `reload-local-data` skill and `reload-local-data.ps1` | `GET /Admin/UploadBackup` as a login check; `POST /Admin/ReloadDatabase` and `/Admin/LoadIdx`; scrapes `Enviroment` and `Active Index` from `/Admin/Diagnostics` | Point the login check at `/Admin/Backups` (the redirect would also work) Keep the scraped labels, or move the scrape to `/Admin/SearchIndex`. If `LoadIdx` gets a `reset` checkbox, keep the `reset` form field name. |
| `analyze-4xx` skill and the [triage-4xx](../runbooks/triage-4xx.md) runbook | `/Admin/Diagnostics` and `/Admin/Http4xxExportCsv` | Point to `/Admin/Http4xx`; the export is `/Admin/Http4xx/ExportCsv`. |
| Runbooks: [capture-memory-diagnostics](../runbooks/capture-memory-diagnostics.md), [respond-to-attack](../runbooks/respond-to-attack.md), [refresh-fallback-snapshots](../runbooks/refresh-fallback-snapshots.md), [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md), [analyze-usage-logs](../runbooks/analyze-usage-logs.md), [renew-automapper-license](../runbooks/renew-automapper-license.md) | Page names and sections | Update the navigation steps |
| Reference docs: [data-layer](../infrastructure/data-layer.md), [logging-and-diagnostics](../observability/logging-and-diagnostics.md), [bot-and-abuse-defense](../security/bot-and-abuse-defense.md), [configuration-and-feature-flags](../infrastructure/configuration-and-feature-flags.md), [service-resilience](../infrastructure/service-resilience.md), [custom-search-ranking](../search/custom-search-ranking.md), [song-merge-algorithm](../songs/song-merge-algorithm.md), [song-search-results](../search/song-search-results.md), [tag-system](../songs/tag-system.md), [payments-and-premium](../users-admin/payments-and-premium.md) | Page names, removed actions | Update. Fold the final hierarchy into [admin-pages](../users-admin/admin-pages.md). |
| `AdminControllerAuthorizationTests`, `MainMenu.test.ts` | Action names, menu items | Extend |

## Phasing

Each phase is one PR that leaves the site working.

1. **Role consolidation.** Done.
2. **Navigation.** Done. Add `adminNav.ts` with the six-section tree pointing at today's pages; build
   the expandable menu and the Vue admin index; add the section breadcrumbs and the drift-guard
   tests. This alone fixes the missing menu entries and the flat lists.
3. **Removals.** Done. Old Tasks, Merging and the legacy merge-candidate code, the scratch merge
   form, the dead Cleanup Properties link, `FlushTelemetry`, `DumpCleanupCount` (into
   `DiagnosticCounters`), the stale Captcha line, and `/Admin/Tags` with `AzureFacets` (replaced
   by the index facets on the Tags page, plus tag duplicates moved there).
4. **Backups.** Done. Simplify Backup & Restore (named partial backups, the `tables` parameter,
   the index picker, the reset checkbox), remove tail, delta and Fixup User and the serializer
   overloads they used, move Clone out, rename to `/Admin/Backups`, and update
   `reload-local-data`.
5. **Site & Data and Songs & Tags pages.** Done. Split Initialization and Cleanup into
   Operations, Search Index and Catalog Jobs; add Song Lookup; move the catalog uploads and Export
   to CSV; trim the presets to generic, Album and DWTS, and add the DWTS season and episode
   fields. Convert the state-changing `GET`s on these pages to `POST`s.
6. **Diagnostics.** Done. Split into Overview, Traffic & Security, HTTP 4xx, Memory and Logging;
   move Ranked Search in; make the memory actions redirect to Memory; update `analyze-4xx` and the
   runbooks.
7. **Controller split.** Done. Replace `AdminController` with the `Admin` area and its per-page
   controllers (see [Code organization](#code-organization)), move the views, and update the links,
   the authorization and navigation tests, `adminNav.ts`, the `reload-local-data` and
   `analyze-4xx` skills, and the docs. Done after the page changes so their diffs stay readable.
8. **Retire the old roles.** Remove the members of `dbAdmin` and `showDiagnostics` and delete the
   two roles (Identity rows only), and stop `UserManagerHelpers.ConsolidateAdminRoles` from
   converting their members at startup. Keep `CurrentRoleName`'s mapping (and
   `DanceMusicCoreService.RetiredAdminRoles`, which it reads), so older backups still load, and
   the `NoAuthorizeNamesARetiredRole` test. Phase 1 left the roles in place so a rollback to the
   previous build keeps working, so do this once phase 1 has been in production without a
   rollback. It's its own step because phases 1 to 5 shipped within days of each other.

Phases 7 and 8 are independent of each other.

## Done so far

What phases 3 to 7 did differently from the plan above, or in addition to it:

- **Upload Catalog presets.** Four, not three: the generic form is two presets, "Tab-separated
  with a header row" (what the `prepare-*-upload` scripts write) and "Title - Artist lines",
  beside Album and DWTS. They're `UploadCatalogPreset.All`, opened with
  `/Admin/UploadCatalog?preset=<key>`; any query field still overrides the preset. The DWTS preset
  shows required Season and Episode fields, which become `Season N:Other` and `Episode N:Other`
  through `TagList` and `TagGroup.BuildKey`.
- **Tags page.** The facet sets are `TagFacetSet`, shown by `/Tag/Facets?set=<key>`. `CleanupTags`
  became a `POST` too, and its redundant `RemoveRange` loop was fixed.
- **Search Index.** Each row shows the song count and Artists field coverage; Make active and
  Clone from active are offered only on rows that aren't active. An id with no index at the
  current schema version (e.g. `SongIndexExperimental` when only the next version is configured)
  gets a row with no actions instead of failing the page. `SetSearchIdx` now refuses an
  unknown id. The Diagnostics page keeps the `Enviroment` and `Active Index` lines (the
  `reload-local-data` script reads them) with a link to Search Index.
- **Load an index.** The checkbox posts `reset=false` through a hidden field when unchecked; with
  no `reset` field the action still resets, which is what `reload-local-data` sends. The form
  asks for confirmation when the target is `SearchServiceManager.ProductionId`.
- **Site Operations** also shows the current admin task, and `ResetAdmin`, `UpdateWarning` and
  `ToggleTestKeys` redirect back to it rather than re-rendering another page.
- **Song cleanup counts** are `DiagnosticCounters` named `SongCleanup.<action letter>`.
- **Merge code.** `Song.Equivalent`, `WeakEquivalent` and `TitleArtistEquivalent` and
  `SharedIdMatcher.WithinLengthTolerance` had no other callers, so they went with `MergeManager`.
- **Serializers.** `SerializeSearches(from:)` had no callers outside its two tests, so its `from`
  went too, with those tests.
- **Diagnostics (phase 6).** Every action on the Diagnostics pages is now a `POST` that redirects
  back to its own page with a `TempData` message, so nothing re-renders another page:
  `ExpireMySpotifyConnection` (to the Overview, which hides it in Production), `CaptureGcSnapshot`,
  `TestLog` and `ThrowException`, as well as the memory actions, `SetLogLevel` and
  `ToggleRateLimitLogging`. The Force GC before-and-after table became one line in that message.
  `ClearCache` on `UsageLog` and `ApplicationUsers` became a `POST` too.
- **No `SetupDiagnostics` filter.** It ran before every `AdminController` action, building the bot
  report and reading the log level on pages that never showed them. Each Diagnostics page now
  gathers only what it shows; the Overview's numbers are a `DiagnosticsOverviewModel`, read with
  one-pass last-hour counts (`RateLimitingTracker.LimitedLastHour`,
  `AuthenticationTracker.FailedLastHour`) rather than the trackers' full 48-hour `GetStats`.
- **Old Diagnostics links.** `/Admin/Diagnostics?http4xxFilter=…`, the 4xx table's old filter
  links, redirects to `/Admin/Http4xx?filter=…`. The Overview kept its URL and the `Enviroment` and
  `Active Index` labels, so `reload-local-data` didn't change. Rate Limit IP Detail's breadcrumb
  and back link go to Traffic & Security.
- **The Status block** went: Show status and Reset are on Site Operations, and the music service
  call counters moved under Diagnostic Counters.
- **Runbook fix.** [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md)
  said to roll back by clicking the production index under Diagnostics, but that list never
  showed the active index, and `SetSearchIdx` doesn't change the schema version. It now says a
  restart is the rollback.
- **Admin area (phase 7).** Built as [Code organization](#code-organization) describes, with the
  URLs it gives (`/Admin/Songs/Search`, `/Admin/Backups/LoadIndex`, `/Admin/Http4xx/ExportCsv`,
  ...). Nothing outside the site linked to the old URLs, so they now 404 rather than redirect. The
  unused `GET ReviewBatch` action went; `BackupDatabase` still refuses the per-table flags it
  dropped in phase 4. `SearchIndex/Update` now clears its banner when the rebuild fails as well as
  when it succeeds. Links from the area to the rest of the site carry `area = ""`;
  without it they'd render an empty `href`, so the layout's footer links got it too. The e2e
  shared-ids test waits for `/Admin/Status` instead of `/Admin/AdminStatus`.

## Decisions

Settled 2026-12-01:

- **Roles**: only the site owner and their aliases hold `showDiagnostics` and `dbAdmin`, so the two
  are merged into `siteAdmin`.
- **Upload Catalog presets**: DWTS is still used. Ithaca, Paul and Rhett go.
- **Azure facets**: show them on the Tags page.
- **ReloadDatabase Reload mode with a song section**: leave it as is.
- **Export to CSV**: moves to Songs & Tags.
- **Fixup User**: deleted (see [Backups](#backups)).

No open questions remain.

## Related

- [admin-pages](../users-admin/admin-pages.md): the Vue admin index pages; the final hierarchy is
  folded in here when this ships
- [data-layer § Admin backup files](../infrastructure/data-layer.md#admin-backup-files): the
  backup and restore actions and their known bugs
- [song-merge-algorithm](../songs/song-merge-algorithm.md): the merge-candidate code removed in
  phase 3
- [shared-id-review](../songs/shared-id-review.md): what replaced title-based merge candidates
- [logging-and-diagnostics](../observability/logging-and-diagnostics.md),
  [bot-and-abuse-defense](../security/bot-and-abuse-defense.md): what the Diagnostics pages show
- [contributor-test-environments](../dev-testing/contributor-test-environments.md): why the admin
  role can't be handed to contributors (it can export the user table)
- [account-management](../users-admin/account-management.md): roles and Identity
