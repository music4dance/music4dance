# Saved Searches Architecture

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-31 (filter format); 2026-12-24 (`QueryHash` lookup, case-insensitive); 2026-12-22 (logging skip conditions); 2026-10-05 (import/export section re-traced; rest code references only)
**Code:** `m4dModels/Search.cs`, `m4d/Controllers/SearchesController.cs`

## Overview

Saved searches allow authenticated (and optionally anonymous) users to have their song search queries automatically saved, tracked for how often they are revisited, and displayed in a "My Searches" page. The feature lets dancers quickly return to searches they perform frequently.

---

## Data Model

**Entity**: `m4dModels.Search` ([Search.cs](../../m4dModels/Search.cs))

| Column              | Type                    | Notes                                                                         |
| ------------------- | ----------------------- | ----------------------------------------------------------------------------- |
| `Id`                | `long` (PK, identity)   | Auto-increment                                                                |
| `ApplicationUserId` | `string` (FK, nullable) | `null` for anonymous users                                                    |
| `Name`              | `string` (nullable)     | User-defined label (currently unused in UI)                                   |
| `Query`             | `string` (required)     | Normalized serialized `SongFilter` string — **page is always stripped**       |
| `Favorite`          | `bool`                  | Reserved for future use                                                       |
| `Count`             | `int`                   | Number of times this search has been visited                                  |
| `Created`           | `DateTime`              | Timestamp of first visit                                                      |
| `Modified`          | `DateTime`              | Timestamp of most recent visit                                                |
| `MostRecentPage`    | `int?` (nullable)       | Last page the authenticated user was on; `null` or `1` → start from beginning |
| `QueryHash`         | `byte[]`, `binary(32)`  | SHA-256 of `Query`, computed by the database (not persisted); indexed with `ApplicationUserId`. See [The lookup](#the-lookup-queryhash) |

**Non-mapped (runtime) properties**:

- `Filter` — Deserializes `Query` back to a `SongFilter` object via `SongFilter.Create(false, Query)`
- `Spotify` — Populated at display time if the user has a Spotify playlist linked to this filter

**Database table name**: `Searches`
**Declared in**: `DanceMusicContext.OnModelCreating` — `builder.Entity<Search>().ToTable("Searches")`

---

## The Identity Key: Normalized Query String

The `Query` field is the business identity for a saved search. Two searches are considered the same if their normalized filter strings are equal.

Normalization is performed by `SongFilter.Normalize(userName)` ([SongFilter.cs](../../m4dModels/SongFilter.cs)):

1. Action is set to `"Advanced"` if it was `"index"` or `"advanced"` in any case, so a logged
   search reads the same whichever case its URL used. ([The lookup](#the-lookup-queryhash)
   ignores case anyway.)
2. The user field is handled based on `UserQuery.IsDefault(userName)`:
   - **Stripped (set to null)** only when the filter is the default "exclude my don't-liked songs" pattern — i.e., the modifier is `h` (hate/don't-like) **and** the username is either `"me"` or matches the current user. This is the baseline filter applied to every logged-in session (`SongFilter.GetDefault`) and carries no meaningful intent worth saving.
   - **Preserved as-is** for every other user-specific filter: likes (`l`), votes (`d`/`x`), any-opinion (`a`), filters referencing other users' usernames, etc. These represent real intentional filters and must survive normalization so the saved search continues to work correctly.
   - This design is correct: user-vote/like filters are meaningful and would produce nonsensical results with the wrong or absent username, so they are never stripped.
3. **`Page` is set to `null`** — page number is intentionally excluded from the identity key so that browsing page 3 of a search produces the same saved-search record as browsing page 1.

The lookup key in the database is always `(ApplicationUserId, Query)`, ignoring case in `Query`.

### The lookup: `QueryHash`

`Query` is `nvarchar(max)`, so it can't be an index key, and matching on it alone scanned the
whole table. Every logged search did that, and in December 2026 it was 99.9% of the production
database's CPU ([#504](https://github.com/music4dance/music4dance/issues/504)). So `Searches` has a
computed column, `QueryHash = CAST(HASHBYTES('SHA2_256', UPPER([Query])) AS binary(32))`
(`Search.QueryKeySql`), which isn't persisted, and the index
`IX_Searches_QueryHash_ApplicationUserId`.

Every lookup by query uses `Search.SameSearch(applicationUserId, query)`:
`QueryHash == Search.QueryKey(query) && ApplicationUserId == applicationUserId`. It's used by
`LogSearch`, and by the anonymize step of both deletes below. Against SQL Server, `QueryKey` is a
database function (`HasDbFunction` in `DanceMusicContext`) that EF translates to the column's
expression over the parameter, so the database uppercases and hashes both sides. That's still an
index seek. The hash alone is the identity; SHA-256 doesn't collide in practice.

- **Case.** Two queries that differ only in case are one search, kept in the spelling first
  logged. That's how the lookup worked before the hash too: it compared `Query` under the
  database's case-insensitive collation. Nothing in the filter string needs a case of its own to
  match: the action, dances, sort, purchase codes and user names are parsed case-insensitively,
  and the search text goes through Azure's lowercasing analyzer. Where case does change results
  (the `Artist:(…)` field syntax, tags in OData `eq` filters, raw admin filters), it did before
  as well; those searches are rare. Lowercasing the stored string instead would break those
  cells and change what My Searches shows.
- **Why `UPPER` runs in SQL.** .NET's `ToUpperInvariant` and SQL Server's `UPPER` (under
  `SQL_Latin1_General_CP1_CI_AS`) disagree on 546 characters of the Basic Multilingual Plane,
  among them `ș`, `ț`, `ı` and `µ`. A key computed in C# would miss the row for any query
  containing one. `QueryKey`'s C# body runs only in the in-memory provider and for the value
  `LogSearch` sets on a new row, which SQL Server ignores.
- **In-memory tests.** The in-memory provider doesn't compute the column. `LogSearch` and the test
  helpers set `QueryHash` on new rows; SQL Server ignores the value and computes its own.
- **SET options.** Writers need `QUOTED_IDENTIFIER ON` (and the other ANSI defaults) because of
  the index on a computed column. SqlClient's defaults are right; the ODBC `sqlcmd` needs `-I`.

---

## How Searches Are Logged

Logging is triggered inside `SongSearch.LogSearch()` ([SongSearch.cs](../../m4d/Services/SongSearch.cs)) on every call to `SongSearch.Search()`.

### Conditions for skipping

- The request is anonymous and came from a crawler: `SongController` passes
  `SpiderManager.IsCrawler` to `SongSearch` as `isCrawler`. Crawlers the BotFilter lists catch
  get the bot stub and never search; this catches the ones they miss, such as Meta's AI
  crawlers. A signed-in user's searches are always logged, because the crawler lists can match a
  real browser (see
  [bot-and-abuse-defense](../security/bot-and-abuse-defense.md#call-sites))
- The filter has an "empty user" context (`filter.IsEmptyUser(userName)`)
- The filter action is `"customsearch"`

### For authenticated users

1. Capture the current page from the filter before normalization (for `MostRecentPage` tracking).
2. Normalize the filter (strips page, resolves identity).
3. Look up an existing `Search` row by `(ApplicationUserId, normalized Query)`, seeking `QueryHash`
   ([The lookup](#the-lookup-queryhash)).
4. **If found**: increment `Count`, update `Modified` to now, and set `MostRecentPage` to the captured page (stored as `null` when page ≤ 1 or absent).
5. **If not found**: insert a new row with `Count = 1`, `Created = now`, `Modified = now`, `MostRecentPage = null`.
6. All database writes are enqueued to `IBackgroundTaskQueue` to avoid blocking the HTTP request.

### For anonymous users

The same code path runs, but `userId` is `null`. Anonymous searches are stored with a `null` `ApplicationUserId` and are not shown on any user's "My Searches" page.

---

## Display: SearchesController

**Controller**: `m4d.Controllers.SearchesController` ([SearchesController.cs](../../m4d/Controllers/SearchesController.cs))

### `Index` action

Accepts:

- `user` — which user's searches to display (defaults to current user; `"all"` shows everyone for admins)
- `sort` — `"recent"` for Modified-descending; anything else for Count-descending (**Most Popular**)
- `showDetails` — `bool` flag to show extra columns (admin-only toggle in the view)
- `spotifyOnly` — `bool` flag to filter the list to only searches that have a linked Spotify playlist

Processing:

1. Resolve the user (defaults to current authenticated user; `UserQuery.IdentityUser` sentinel → current user).
2. Authenticate: non-admins can only see their own searches.
3. Query `Searches` table filtered by user, ordered by `Modified` or `Count`, capped at the top 250 rows (hard-coded `Take(250)`). Users who have logged more than 250 searches will not see the older ones.
4. If showing a single user's searches, call `SetSpotify` to populate the runtime `Spotify` property for each row.
5. If `spotifyOnly`, filter the in-memory list to rows with a non-empty `Spotify` value.
6. Pass bag values `Sort`, `ShowDetails`, `SpotifyOnly`, `SongFilter`, `User` to the view.

### `Resume` action

Redirects the current authenticated user directly into their most-recently-modified saved search, restoring the page they were on. Looks up the user's most recently `Modified` search, reconstructs the filter, applies `MostRecentPage` if > 1, then redirects to `Song/Index`.

### Authentication / Authorization

- The controller has `[Authorize]` — all actions require login.
- Non-admin users can only view/delete their own searches (checked via `Authenticate(user)` which throws `AuthenticationException` on mismatch).
- The `siteAdmin` role bypasses the ownership check.

### `Delete` and `DeleteConfirmed` actions

GET/POST flow with anti-forgery token. After the POST, redirects back to `Index` with original `sort` / `showDetails` / `spotifyOnly` / `user` parameters preserved.

**Anonymize-rather-than-delete**: `DeleteConfirmed` does not hard-delete the row. Instead it applies the same anonymize/merge logic as `DeleteAllConfirmed`:

- If an anonymous row exists with the same `Query`: merge the user row into it (counts summed, date range widened to earliest `Created` / latest `Modified`), then remove the user row.
- Otherwise: set `ApplicationUserId = null` to detach the row from the user (the data is preserved for site-wide statistics).

The confirmation view (`Delete.cshtml`) reflects this: the title is **"Remove from History"** and the button reads **"Remove from History"** with an explanatory note that the underlying data is kept for site statistics.

---

## Display: \_SearchesCore Partial View

**Partial**: `m4d/Views/Shared/_SearchesCore.cshtml` ([\_SearchesCore.cshtml](../../m4d/Views/Shared/_SearchesCore.cshtml))

Rendered from:

- `m4d/Views/Searches/Index.cshtml` — the main "My Searches" page
- `m4d/Views/ApplicationUsers/_userDetails.cshtml` — embedded in the admin user-detail page (always sorted by Count)

### Column behavior

| Condition                       | Columns shown                                                                                        |
| ------------------------------- | ---------------------------------------------------------------------------------------------------- |
| `showDetails = false` (default) | Two columns: (Search buttons + Spotify icon + description) and (Count or Modified depending on sort) |
| `showDetails = true`            | All columns: Search, Query, User, Count, Created, Modified                                           |

When `showDetails = false`, the second column always shows the active ranking value — `Count` on Most Popular, `Modified` on Most Recent — so users can see relevance at a glance.

The **Search** button always goes to page 1. When `MostRecentPage > 1`, an additional **Page N** button (`btn-outline-success`) appears beside it, linking directly to the last-visited page.

For non-Azure filters, the action is forced to `"Advanced"` before building either link.

---

## Filter Serialization Format

The stored `Query` is `SongFilter.ToString()`, a hyphen-separated string described in
[song-filter](song-filter.md#wire-format). A search saved by a newer release that was then rolled back
stays in the list as "A search made with a newer version of music4dance".

For saved searches the stored `Query` always has `page` as empty/null (normalized out). On display the Filter is deserialized back and the page is not restored.

---

## Data Serialization / Import-Export

`DanceMusicService.SerializeSearches()` exports searches as tab-delimited rows:

```
userName\tname\tquery\tfavorite\tcount\tcreated\tmodified\tMostRecentPage
```

The 8th field (`MostRecentPage`) was added when that column was introduced. `DanceMusicService.LoadSearches()` reads this field if present, leaving `MostRecentPage = null` when loading older 7-field backup data. Both bulk and incremental import modes are supported. This is used by the admin backup/restore workflow and the index backup streaming feature.

`name` and `query` are free text (people paste `Title<TAB>Artist` into the search box), so
`EscapeSearchField` escapes them on write: backslash becomes `\\`, tab `\t`, newline `\n` and
carriage return `\r`. `UnescapeSearchField` reverses that on load and leaves any other backslash
alone, so backups written before escaping was added still load. Lines whose field count doesn't
match the first line's are skipped. `LoadSearches` returns how many it skipped, and
`ReloadDatabase` adds that count to its "Database restored" message so the loss isn't silent.
Backups written before escaping was added still lose any search that contained a raw tab or newline
([#329](https://github.com/music4dance/music4dance/issues/329)).

---

## Databases

Which database each environment uses, and how its connection string is resolved, is in
[data-layer](../infrastructure/data-layer.md#registration-and-lifetime).

Schema changes to `Searches` (such as `MostRecentPage`, migration
`20260326002120_SearchMostRecentPage`) go through the normal EF migrations workflow: the app
applies pending migrations synchronously at startup. See
[data-layer § Migrations](../infrastructure/data-layer.md#migrations) for the commands, the full
migration list and rollback.

The exception is `20261224220807_SearchesQueryHash`. In production its column and index were
built by hand before the deploy ([runbook](../runbooks/searches-query-hash-index.md)), because the
startup migration's 60 s timeout is too short for an index build on a busy S0. Its SQL skips
whatever already exists, so at startup it only recorded itself.

---

## Key Files Reference

| File                                                                               | Role                                                 |
| ---------------------------------------------------------------------------------- | ---------------------------------------------------- |
| [m4dModels/Search.cs](../../m4dModels/Search.cs)                                      | Entity model                                         |
| [m4dModels/DanceMusicContext.cs](../../m4dModels/DanceMusicContext.cs)                | EF Core DbContext, `Searches` DbSet                  |
| [m4dModels/SongFilter.cs](../../m4dModels/SongFilter.cs)                              | Filter serialization, normalization (page stripping) |
| [m4dModels/DanceMusicService.cs](../../m4dModels/DanceMusicService.cs)                | Serialize/load searches for backup                   |
| [m4d/Services/SongSearch.cs](../../m4d/Services/SongSearch.cs)                        | `LogSearch()` — creates/updates saved search records |
| [m4d/Controllers/SearchesController.cs](../../m4d/Controllers/SearchesController.cs)  | CRUD for My Searches page                            |
| [m4d/Views/Searches/Index.cshtml](../../m4d/Views/Searches/Index.cshtml)              | My Searches list view                                |
| [m4d/Views/Shared/\_SearchesCore.cshtml](../../m4d/Views/Shared/_SearchesCore.cshtml) | Shared search table partial                          |
| [m4dModels/Migrations/](../../m4dModels/Migrations)                                  | EF Core migration history                            |

---

## Anonymize / Merge Logic (shared by single-delete and bulk-clear)

Both `DeleteConfirmed` (single item) and `DeleteAllConfirmed` (bulk "Clear My Search History") use the same pattern rather than hard-deleting rows:

1. For each user-owned `Search` row, look for an anonymous row (`ApplicationUserId = null`) with the same `Query`
   (`Search.SameSearch(null, query)`, an index seek).
2. **Match found** — merge into the anonymous row:
   - `anon.Count += search.Count`
   - `anon.Created = Min(anon.Created, search.Created)`
   - `anon.Modified = Max(anon.Modified, search.Modified)`
   - Remove the user row.
3. **No match** — detach the user row: set `ApplicationUserId = null` (and `ApplicationUser = null`). The row continues to contribute to anonymous aggregate statistics.

This design preserves the statistical value of search data while honouring the user's intent to remove it from their personal history.

---

## Future Improvements

- **Pagination** — The My Searches list is currently capped at 250 rows. Power users who log many unique searches will silently lose visibility into older ones. The list should be paginated (server-side or client-side) so all searches are accessible.
- **Vue front-end** — The My Searches page (`Index.cshtml` + `_SearchesCore.cshtml`) is a classic Razor/Bootstrap view with full-page reloads for every sort, filter, and delete operation. Moving it to a Vue 3 component (backed by a JSON API endpoint) would enable:
  - In-place filtering and sorting without page reloads
  - Inline delete with optimistic UI updates
  - Easier integration with the existing client-side filter model (`SongFilter`, `DanceQueryItem`, etc.)
  - Co-location with other Vue pages and the main client-side routing model
