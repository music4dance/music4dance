# Admin Pages

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-03 (the Admin area and Diagnostics pages); 2026-12-02 (Navigation, Site & Data and Songs & Tags pages); 2026-10-02 for the rest (code references checked; behavior not re-traced)
**Code:** `m4d/ClientApp/src/config/adminNav.ts`, `m4d/ClientApp/src/components/AdminMenu.vue`, `m4d/ClientApp/src/pages/admin-index/`, `m4d/ViewModels/AdminSection.cs`, `m4d/Areas/Admin/`, `m4d/Controllers/ApplicationUsersController.cs`, `m4d/Controllers/PlayListController.cs`, `m4d/Controllers/SearchesController.cs`, `m4d/Controllers/ActivityLogController.cs`

Current-state reference for the `siteAdmin`-only admin index pages. All of these were originally
server-rendered Razor tables that became unresponsive in Chromium once the row count grew large
(the cost is DOM node count, not data volume). Each was converted to a pattern where the
controller serialises data as JSON via the `Vue3()` helper and a Vue page renders/filters/sorts/
paginates it client-side.

Auxiliary pages for each controller (Details, Edit, Delete confirmation, ChangeRoles, Create,
Merge, etc.) remain plain Razor views — there's no benefit to converting single-record forms.

## Navigation

One list, `m4d/ClientApp/src/config/adminNav.ts`, defines the admin area: six sections (Users &
Activity, Songs & Tags, Playlists & Music Services, Partner API, Site & Data, Diagnostics), each
with its pages. Two things render it:

- **The Admin dropdown** (`AdminMenu.vue`, shown when `MenuContext.isAdmin`): "Admin index", then
  one collapsible header per section. One section is open at a time, and clicking a header doesn't
  close the dropdown (`auto-close="outside"`). The section holding the current page starts open;
  otherwise the last section opened in this tab does (`sessionStorage` key `admin-menu-section`).
  Items marked `publicPage` (All Songs, Raw Search, Saved Searches, My Keys) are pages non-admins
  use too, so being on one doesn't open its section, and those pages keep their public
  breadcrumbs.
- **The admin index** (`/Admin`, the `admin-index` Vue page): every section as a list with each
  page's description. Each section has an anchor, `/Admin#<key>`.

Every admin page's breadcrumb is Home > Administration > Section > Page, and the section crumb
links to that anchor. Vue pages build it with `adminTrail(sectionKey, title)` from `adminNav.ts`;
Razor pages use `BreadCrumbItem.BuildAdminTrail(title, AdminSection.X)` (with an optional parent
page for pages reached from a listed one). `AdminSection` mirrors the section keys and titles for
the server.

To add an admin page, add it to `adminNav.ts` and give it the section breadcrumb. Two tests guard
the list:

- `adminNav.test.ts` and `MainMenu.test.ts` (client): unique hrefs, no empty sections, and the
  menu renders every page.
- `AdminNavigationTests` (server): the sections in `adminNav.ts` match `AdminSection`, and every
  `siteAdmin`-only `GET` action that needs no arguments is either listed in `adminNav.ts` or on
  the test's `NotAPage` list (downloads, state-changing actions, sub-pages). A new admin page that
  isn't in the nav fails CI.

What's left of [admin-section-reorganization](../plans/admin-section-reorganization.md)
(retiring the old roles) doesn't change the navigation.

## The Admin area

The Razor admin pages below live in an MVC area, `m4d/Areas/Admin`, with one controller per page
(or per small group of pages: `SongsController` holds Admin Search, Song Lookup and the CSV
export; `StatusController` the current admin task). The users, partner API, playlist, shared-id
and tag pages keep their own controllers outside the area.

- **Routes.** The `areas` route, `{area:exists}/{controller=Home}/{action=Index}/{id?}`, puts every
  page under `/Admin`: `/Admin` is `HomeController.Index` (the Vue admin index), `/Admin/Memory`
  is `MemoryController.Index`, and its actions are `/Admin/Memory/CreateDump` and so on. The
  `/admin` prefix is what `CacheControlMiddleware` keeps out of the edge cache.
- **Authorization.** Every controller derives from `AdminControllerBase`, which carries
  `[Area("Admin")]` and `[Authorize(Roles = SiteAdminRole)]`, so the actions don't repeat it.
  `AdminControllerAuthorizationTests` fails if a controller in the area doesn't derive from the
  base, allows anonymous access or names another role, and lists the actions that must be `POST`s
  with antiforgery.
- **Dependencies.** Each controller takes the `DanceMusicController` services plus only what it
  uses: the trackers for Diagnostics, Traffic and HTTP 4xx, the logger filter options for Logging.
- **Views** are in `Areas/Admin/Views/{Controller}/`, with the area's own `_ViewImports` and
  `_ViewStart` (the same layout choice as the site's). `_IndexPicker` and `_TempDataMessages`
  are in `Areas/Admin/Views/Shared/`; `Results` and `Error` still come from `Views/Shared/`.
- **Links.** Inside the area a link needs only the controller and action, because the `Admin` area
  value carries over. A link out of the area must say `area = ""` (for example
  `Html.ActionLink("…", "Details", "Song", new { area = "", id })`), or it would look for that
  controller in the area and render an empty `href`. The layout's footer links do this, so they
  work on admin pages too.
- **Background jobs** started anywhere (here, or the song, playlist and shared-id controllers)
  land on `/Admin/Status` through `DanceMusicController.RedirectToAdminStatus()`.

## Site & Data and Songs & Tags pages

These are Razor pages in the Admin area (`TagController` for Tags). Every action that changes
state is a `POST` with an antiforgery token, and the destructive ones ask for confirmation.

| Page | URL | What's on it |
| --- | --- | --- |
| Site Operations | `/Admin/Operations` | The current admin task, with Show status (`/Admin/Status`) and Reset; the update warning banner; reload song stats (from the index or the cached file), reload dances, update the sitemap, export the cold-start fallbacks; the test keys toggle |
| Search Index | `/Admin/SearchIndex` | One row per configured index: Azure name, active or not, song count, Artists and UserVotes fields and their coverage, schema refresh time. Per row: Make active and Clone from active (not on the active row), Add missing fields, Reload all songs, Reset. The schema upgrade button when a next version is configured, and the `ArtistIndex` flag state |
| Backup & Restore | `/Admin/Backups` | Back up the database (all tables, or one), back up an index; reload the database (Reload / Update / Admin), load an index (with "Reset the index first"), load usage data (non-production). See [data-layer § Admin backup files](../infrastructure/data-layer.md#admin-backup-files) |
| Admin Search | `/Admin/Songs/Search` | Songs edited by a user in a date range, and running a song modifier over them or re-indexing them ([bulk-operations](bulk-operations.md)) |
| Song Lookup | `/Admin/Songs/Lookup` | Songs by modified or created date, songs modified by a user, songs from an uploaded id list |
| Catalog Jobs | `/Admin/CatalogJobs` | An index picker with the individual-artists job (Report / Apply / ApplyChanged) and seasonal tag cleanup (Report / Apply) jobs ([bulk-operations](bulk-operations.md)) |
| Upload Catalog | `/Admin/UploadCatalog[?preset=…]` | The catalog upload form, starting from a preset (`UploadCatalogPreset`): tab-separated with a header row, title - artist lines, album, or DWTS (with Season and Episode fields) |
| Export Songs to CSV | `/Admin/Songs/ExportCsv` | A download: every song with a sample and a dance |
| Tags | `/Tag/List` | Tag groups with edit links, Clean up tags, the tag duplicates, and links to the index facets (`/Tag/Facets?set=…`) ([tag-system](../songs/tag-system.md)) |

The index pickers are the `_IndexPicker` partial, which lists `GetAvailableIds()` with the active
index selected.

## Diagnostics pages

Read-mostly Razor pages in the Admin area, where you look when something's wrong. Everything
they show is in memory and starts over when the server restarts. Each action on them is a `POST`
with an antiforgery token that redirects back to its own page with the result (`TempData`, shown
by the `_TempDataMessages` partial), so it doesn't recompute the other pages.

| Page | URL | What's on it |
| --- | --- | --- |
| Overview | `/Admin/Diagnostics` | The last hour at a glance (4xx responses, rate-limited requests, failed sign-ins, working set), each linking to its page; start time and uptime, environment, build flavor, App Configuration sentinel; the search index summary (`Enviroment` and `Active Index` are scraped by `reload-local-data.ps1`, so keep those labels); expiring credentials; feature flags; diagnostic counters and music service call counts; test hooks (Throw an exception, and Expire my Spotify connection outside Production) |
| Traffic & Security | `/Admin/Traffic` | Rate limiting by hour and top IPs (each links to its detail page, `/Admin/Traffic/IpDetail?ip=…`), the rate-limit logging toggle, Meta short-circuits, crawler throttle, authentication security, bot stats ([bot-and-abuse-defense](../security/bot-and-abuse-defense.md#admin-diagnostics)) |
| HTTP 4xx Errors | `/Admin/Http4xx[?filter=…]` | The top 100 4xx URLs with the attack filters, and the CSV export (`/Admin/Http4xx/ExportCsv`) |
| Memory | `/Admin/Memory` | A GC snapshot taken as the page loads; log a snapshot, force a GC, create, download and delete memory dumps ([logging-and-diagnostics](../observability/logging-and-diagnostics.md#memory-and-gc-diagnostics)) |
| Logging | `/Admin/Logging` | The current minimum log level; set it (until the next restart) or emit a test log at each level. `None` turns off all logging, errors included, so it asks first |
| Cached Search Lists | `/Admin/RankedSearch` | The list caches behind custom search pages and vote searches ([custom-search-ranking](../search/custom-search-ranking.md)) |

## Two paging strategies

| Strategy | Pages | How it works |
| --- | --- | --- |
| **Client paging** | `ApplicationUsers/Index`, `PlayList/Index` | Controller sends the full dataset as JSON once; Vue does all filtering/sorting/paging in-browser |
| **Server paging** | `Searches/Index`, `ActivityLog/Index` | Controller pages at the DB level (`Skip`/`Take`); each page/sort/filter change navigates the browser to a new URL |

Client paging is used where the underlying table is small enough to ship in one payload (users,
playlists). Server paging is used where the table can be very large (searches, activity log).

---

## ApplicationUsers/Index

**Controller**: `ApplicationUsersController.Index()` — builds `AdminUsersModel` (see
`m4d/ViewModels/AdminUsersModel.cs`) from `UserMapper.GetUserNameDictionary()`, the list of role
names, and the known music-service list, then returns
`Vue3("User Administrator", "Admin: User list", "admin-users", model)`.

**DTO security note**: `ApplicationUser` contains `PasswordHash`, `SecurityStamp`,
`ConcurrencyStamp`, etc. The page uses a dedicated `AdminUserSummary` DTO
(`m4d/ViewModels/AdminUsersModel.cs`) that only carries the fields the view needs — the full
entity is never serialized.

**Vue page**: `m4d/ClientApp/src/pages/admin-users/App.vue`, model in `AdminUsersModel.ts`.

### Filtering

The table shows one row per user. Filtering is entirely client-side and built around **four
independent, AND-combined filters** rather than mutually exclusive categories:

| Filter | Kind | Default | Rule |
| --- | --- | --- | --- |
| Roles | multi-select checkboxes, OR'd together | unfiltered (all roles shown) | Visible if the user has **any** checked role, or if no roles are checked at all |
| Private | tri-state (Any / Yes / No) | Any | "Yes" means `privacy !== 255`; "No" means `privacy === 255` |
| Unconfirmed | tri-state (Any / Yes / No) | No | "Yes" means `!emailConfirmed`. Pseudo/service users are always created with `EmailConfirmed = true`, so this can never spuriously match one |
| Pseudo | tri-state (Any / Yes / No) | No | "Yes" means `isPseudo` |

Each of the four filters narrows the set independently (AND across filters); "Any" on a tri-state
filter means it imposes no constraint. The role list comes from `model.allRoles` (all roles known
to the DB), rendered as a stacked checkbox group — leaving every role unchecked is the same as not
filtering by role at all. This replaced an earlier design built around mutually-exclusive
categories (Basic/Unconfirmed/Pseudo/Premium as one OR'd group, Private as a separate boolean
AND-filter), which couldn't express "any combination of roles" or isolate on privacy/unconfirmed/
pseudo independently of each other.

There is no dedicated "Premium" filter — a `/ApplicationUsers/PremiumUsers` Razor page that used to
show the premium-role-or-paid-lifetime-total user list, and `UserMapper.GetPremiumUsers`, were both
removed; checking the `premium` role in the Roles filter covers the role-based case directly (the
old `lifetimePurchased > 0` fallback for users without the role isn't reproduced by the current
filter set).

A free-text search box filters the already-filtered set further by username or email substring.

### Other page features

- Client-side **sorting** via `<BTable>` column headers (bootstrap-vue-next handles this natively)
- Client-side **pagination** via `<BPagination>` + a per-page `<BFormSelect>` (25/50/100/250)
- Summary stats (Total/Registered/Confirmed/Deleted users, per-role counts, per-login-provider
  counts, service-preference breakdown) are computed from the **unfiltered** user list, so the
  checkboxes only affect the table, not the stats
- Per-row action links (plain `<a>`, no fetch) to the Razor auxiliary pages: Details, Edit,
  Delete, ChangeRoles, ClearPremium, Merge (pseudo users only), plus cross-page links to
  `Song/FilterUser`, `Searches/Index`, `UsageLog/UserLog`, `ActivityLog/Index`, `PlayList/Index` for that
  user
- Top-of-page links: New Pseudo User (`Create`), Clear Cache, Voting Results, Delete Unconfirmed

### Delete Unconfirmed

`/ApplicationUsers/DeleteUnconfirmed` bulk-deletes users who have never confirmed their email and
signed up more than 90 days ago (`UnconfirmedRetentionDays` in `ApplicationUsersController`). The
GET action queries `Context.Users.Where(u => !u.EmailConfirmed && u.StartDate < cutoff)` and shows
a Razor confirm page listing each matching user; POST performs the delete.

Deletion follows the same anonymize-then-remove sequence as the single-user `DeleteConfirmed`
action: for each user, `Database.ChangeUserName(user.DecoratedName, user.Id)` reassigns their song
contributions (votes/tags/edits) to their GUID `Id` so they read as Anonymous instead of vanishing,
their searches are removed, then the user row itself is removed. If anonymization throws for a
given user, that user is skipped (logged, not deleted) and the batch continues — one bad record
shouldn't block the rest.

Both this action and the single-user `DeleteConfirmed` guard on `ServiceHealth.IsServiceHealthy
("SearchService")` before doing anything, returning a 503 if search is down — anonymization needs a
reachable search index to find the user's song contributions. This must be the optimistic
`IsServiceHealthy` (defaults to healthy for a service with no recorded status), not the pessimistic
`IsServiceAvailable` (defaults to unavailable for `Unknown` too) — `MarkHealthy("SearchService")` is
only called when `SongIndex.DoSearch` completes a live search successfully (see
[service-resilience § Recovery](../infrastructure/service-resilience.md#recovery)), so a service that
hasn't had cause to be queried yet still reads as available under `IsServiceHealthy` but not under
`IsServiceAvailable`, which would block every delete unconditionally in that case. Every other
search-health check in the codebase already uses `IsServiceHealthy`.

### Notes

- `ClearCache` is a POST with antiforgery (the page's Clear Cache button is a small form carrying
  `menuContext.xsrfToken`). It uses `RedirectToAction("Index")` (not `await Index()`) so it
  correctly bounces back through the Vue-serving action. Usage Log's `ResetCooldown` (also a POST,
  the **Retry Now** button) takes a `returnUrl` instead, so it goes back to the view and filters it
  was clicked on.
- The "Deleted Users" stat counts users whose `UserName` starts with `DEL:`. In current code,
  `ApplicationUsersController.DeleteConfirmed` renames a deleted user to their GUID `Id` and then
  hard-removes the row — no live user ever has a `DEL:`-prefixed name today. This stat (and the
  matching filter behavior, if it's ever revisited) is effectively vestigial; it's left alone
  since fixing it wasn't in scope for the filtering work and no bug was reported against it.

---

## PlayList/Index

**Controller**: `PlayListController.Index(PlayListType type, string user, bool showDeleted)` —
loads playlists of the given `type` (optionally scoped to `user`) and returns them via `Vue3()`.

**Vue page**: `m4d/ClientApp/src/pages/playlist/App.vue`, model in `PlayListPageModel.ts`.

### Controls

- **Type** (`SongsFromSpotify` / `SpotifyFromSearch`) is a server query parameter — switching it
  reloads the page. It is *not* a client-side filter.
- **User** filter is a text input pre-populated from the `user` URL param; it's a client-side
  substring filter over user/name/description/data1/id, not a server round-trip.
- **Show Active / Show Deleted** is fully client-side — both active and deleted playlists are
  always included in the payload; the toggle just switches which subset is displayed.
- `<BTable>` with sortable columns and per-page pagination; deleted rows are styled with
  `table-danger`.
- Per-row actions: Update / Edit / Details / Delete (active rows) or Undelete (deleted rows);
  Restore shown when `updated && !data2`.
- Sidebar actions: Create New, Restore All (SongsFromSpotify only), Update All, Delete All
  (requires a user filter + active rows + count > 0), BulkCreate (SpotifyFromSearch only),
  Statistics.

See `architecture/music-services/playlist-management.md` — **Vue Index Page** section — for full detail on the
playlist domain model itself.

---

## Searches/Index

**Controller**: `SearchesController.Index(string user, string sort, bool showDetails, bool
spotifyOnly, int page = 1)` — pages at the DB level (`Skip`/`Take`, page size 100), builds
`SearchesPageModel` (DTOs in `m4d/ViewModels/SearchesPageModel.cs`) with pre-built per-row URLs
(search URL, delete URL — both require `SongFilter` serialization, so they're built server-side),
and returns `Vue3("My Searches", "Search history", "searches", model)`.

**Vue page**: `m4d/ClientApp/src/pages/searches/App.vue`, model in `SearchesPageModel.ts`.

### Searches controls

- **Pagination**: each page click navigates the browser to `/Searches/Index?...&page=N` — there's
  no client-side page state to preserve.
- **Sort** (Most Popular / Most Recent) and **Spotify Only** are toggles that navigate to a
  recomputed URL; `Spotify Only` needs a `<script setup>` handler (`onSpotifyToggle()`) because
  Vue templates don't have `window` in scope for a direct `@change` binding.
- **Toggle Details** (admin-only) adds Query/User/Count/Created/Modified columns and navigates via
  a computed URL.
- Pagination UI: `BPagination` + a page-jump input (`Page [n] of N`), matching `SongFooter.vue`'s
  pattern. `total-rows="totalPages" per-page="1"` maps page numbers directly onto BPagination;
  `@page-click` intercepts BVN's internal routing and sets `window.location.href` to the
  server-rendered URL for the clicked page instead.

---

## ActivityLog/Index

**Controller**: `ActivityLogController.Index(int page = 1, string type = null, string user = null)`
— same DB-level paging pattern as Searches, with optional exact-match filters on the entry's
Action (`type`, since `action` is a reserved MVC route value) and user name (`user`). The model
also carries the total count, the active filters, and every distinct Action value (for the
dropdown; held in `IMemoryCache` for an hour, since `Action` is an unindexed `nvarchar(max)` and the
set barely changes). An out-of-range `page` is clamped to the last page. Tests:
`m4d.Tests/Controllers/ActivityLogControllerTests.cs`. It builds `ActivityLogPageModel` (`m4d/ViewModels/ActivityLogPageModel.cs`), returns
`Vue3("Activity Log", "Admin: Activity log", "activity-log", model)`. The controller requires
`siteAdmin` (class-level `[Authorize]`, since #326; before that the page had no
authorization).

**Vue page**: `m4d/ClientApp/src/pages/activity-log/App.vue`, model in `ActivityLogPageModel.ts`.
Same `BPagination` + page-jump pattern as Searches. A filter form (Action dropdown, user-name
input) navigates to a new server URL; page links carry the active filters. The Users page's
per-user **Activity** link opens it filtered to that user. A `type` missing from the cached
list (new action, hand-edited URL) is still shown as the selected option.

---

## Shared design decisions

1. **Date serialisation**: dates cross the wire as camelCase JSON strings; TypeScript models
   declare them `string` and format with plain `Date` parsing at render time.
2. **Browser history**: filter/toggle state on the client-paged pages (admin-users, playlist)
   does not sync to the URL — acceptable for admin-only tooling.
3. **Pagination widgets**: client-paged pages use BVN `<BTable>`'s built-in `current-page`/
   `per-page` props with `<BPagination>`. Server-paged pages (Searches, ActivityLog) use
   `<BPagination total-rows="totalPages" per-page="1">` plus a page-jump input, with `@page-click`
   redirected to a server URL instead of BVN's internal routing.
4. **`window` in templates**: Vue 3's template compiler doesn't expose `window` as a global —
   any navigation needing `window.location.href` must go through a `<script setup>` handler
   function, not an inline template expression.
5. **PageFrame**: every `src/pages/*/App.vue` wraps its content in `<PageFrame>` for nav/header/
   footer chrome. All four pages here comply.

---

## Column Definitions (Admin Users Table)

| Column | Meaning | Notes |
| --- | --- | --- |
| `EC` | Email Confirmed | Check icon means the user has confirmed email; hollow circle means not confirmed. |
| `UserName / Email` | User identity | Username link opens user details; email shown below username. Pseudo users are italicized. |
| `Signed Up` | Account creation date | `StartDate` value, rendered as local date (`M/D/YYYY`). |
| `Signed In` | Last active date | `LastActive` value, rendered as local date. `1900-01-01` sentinel is displayed as `Never`. |
| `PRV` | Privacy flag | Numeric privacy byte (`0` = private / anonymous behavior, `255` = fully public). |
| `Contact Prefs` | Communication permissions | Human-readable decoding of `CanContact` bit flags (not raw numbers): `music4dance promo`, `partner promo`, `surveys/blog`, or combinations. `None` means no communication consent selected. |
| `Services` | Music service interests | Human-readable service names decoded from `ServicePreference` CIDs (for example Spotify, YouTube, Apple Music). `None` means no service preference selected. |
| `CCF` | Credit card failures | `FailedCardAttempts` count. |
| `$` | Lifetime purchases | Total amount purchased by the user. |
| `HC` | Hit count | Total tracked user requests/activity count. |
| `Roles` | Identity roles | ASP.NET Identity roles assigned to the user. |
| `Logins` | External login providers | Linked provider list (for example Microsoft, Google, Spotify, Facebook). |
| `(blank actions column)` | Admin actions | Links for songs/searches/usage/playlists plus role, edit, delete, and premium reset actions. |

### Communication Preference Encoding Reference

`CanContact` is a bit field (`ContactStatus`) with these flags:

- `1` (`0x01`): direct music4dance promotional messages
- `2` (`0x02`): partner promotional messages
- `4` (`0x04`): surveys / feedback / blog participation

Composite values are sums of selected flags (for example `5` = `1 + 4`). The UI presents decoded
text, not the numeric value.
