# SongSearch: Search Orchestration Service

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-31 (access checks and redirects); 2026-12-30 (the rest)
**Code:** `m4d/Services/SongSearch.cs`, `m4d/Services/FilteredSearchService.cs`,
`m4d/Services/SongListCache.cs`

## Overview

`SongSearch` (`m4d/Services/SongSearch.cs`) is the layer between `SongController` and `SongIndex`
for every filter-driven search. `SongController.DoAzureSearch()` constructs one per request and
calls `Search()`; see [song-search-results](song-search-results.md) for how the controller actions get there and what
happens to the result afterward (`FormatSongList`, `SongListModel`, Vue rendering). This document
covers what `SongSearch` itself does: premium gating, user-query resolution/anonymization, search
logging, and the three search strategies it can dispatch to (direct Azure query, `PredicateSearch`,
`EditedBySearch`). For how `Filter` itself is built (Advanced Search form → wire format → OData
filter/`SearchOptions`), see [song-filter](song-filter.md).

`SongSearch` is constructed fresh per call (primary constructor, not a singleton/scoped service):

```csharp
public class SongSearch(SongFilter filter, string userName, bool isPremium, SongIndex songIndex,
    UserManager<ApplicationUser> userManager, IBackgroundTaskQueue backgroundTaskQueue,
    ServiceHealthManager serviceHealth = null, int? pageSize = null, bool isAdmin = false,
    FilteredSearchService filteredSearch = null, IndexCapabilities read = null)
```

`read` says which optional index fields the user filter may read: controllers pass
`DMController.ReadCapabilities()`, which turns on `UserVotes` when the `UserVotesFilter` feature
flag is on.

`filter` is **re-parsed** (`songIndex.DanceMusicService.SearchService.GetSongFilter(filter.ToString())`)
rather than stored by reference, so the `SongFilter` instance `SongSearch` mutates internally
(`Filter.User`, `Filter.Page` via `Page()`) never leaks back to the controller's ambient `Filter`.

---

## `Search()` — Entry Point

```csharp
// m4d/Services/SongSearch.cs
public async Task<SearchResults> Search()
```

In order:

1. **Access** — `SongSearch.AccessProblem(filter, isAuthenticated, isPremium, read)` returns the
   `RedirectException` that stops this caller, or null. `Search` throws it, and
   `ContentController.HandleRedirect` catches it. `GET /api/song?filter=` asks the same method and
   answers 401 or 403, so **anything new that runs a visitor's filter has to ask it too**. It checks,
   in order:
   - Premium: bonus content (`Level` set and not 0) →
     `RedirectException("RequiresPremium", PremiumRedirect.BonusContent())`. The model says why, and
     `HandleRedirect` adds the link back.
   - Sign-in: a clause naming `me`, or a filter that needs an in-memory predicate
     (`Filter.NeedsPredicate(read)`) → `RedirectException("Login", filter)` for an anonymous caller,
     who comes back to Advanced Search with the same filter. It's encoded twice, being a value inside
     `ReturnUrl`. Clauses that are plain OData stay open to everyone.
   - Premium: more than one activity clause (anything but favorites and blocked) →
     `RedirectException("RequiresPremium", PremiumRedirect.ExtraActivity())`.
2. **User-filter resolution** (`Filter.UserFilter`, every clause of the User cell; see
   [user-name-visibility](../users-admin/user-name-visibility.md) for the anonymization model this
   builds on):
   - Empty → no-op, search runs unscoped by user.
   - Each `me` resolves to the current caller, and each other named user is anonymized clause by
     clause (`UserMapper.AnonymizeFilter`) **unless** the caller `isAdmin` — admins can view any
     user's filter unscoped, regardless of that user's privacy setting.
   - Clauses past the limits (two list, four activity) are ignored and logged.
3. **Azure parameter build** — `SongIndex.AzureParmsFromFilter(await UserMapper.DeanonymizeFilter(Filter, ...), PageSize)`,
   with `IncludeTotalCount = true`. `DeanonymizeFilter` is the inverse of step 2: it resolves any
   anonymized user token in the filter back to a real user ID for the server-side query, after the
   anonymized token has already been chosen for client-facing display.
4. **`LogSearch(Filter)`** — fire-and-forget via `IBackgroundTaskQueue`; see [saved-searches](saved-searches.md) for
   the `Searches` table this writes to (upserts by normalized query string, tracks visit `Count` and
   `MostRecentPage`). Skipped for empty-user filters, `customsearch` action, or unhealthy DB.
5. **Dispatch**:

   | Condition | Strategy |
   | --- | --- |
   | `SongIndex.AppliesODataFilters && deanonymized.NeedsPredicate(read)` | `PredicateSearch(p)` |
   | otherwise | `SongIndex.Search(deanonymized, PageSize, cruft, read)` — direct Azure query (or, in the sandbox, `SongIndexLocal`'s in-memory evaluation of every clause) |

6. **Error handling** — Azure client errors (`"Azure Search service is unavailable"` or
   `"Client registration requires a TokenCredential"`) are caught, mark `ServiceHealth` unavailable,
   and degrade to an empty `SearchResults` rather than propagating a 500.

`EditedBySearch` is a second strategy with the same shape as `PredicateSearch` (a predicate run through
`FilteredSearchService`), but it is
**not** wired into `Search()`'s dispatch — it's called directly from admin code that already knows
it wants edited-by-user semantics. See [bulk-operations](../users-admin/bulk-operations.md#admin-search-and-modify-by-search).

---

## `PredicateSearch` — User-Filter Post-Filter

`PredicateSearch` runs a filter whose user clauses OData can't decide: a vote clause (`d`, `x`)
while the `UserVotes` field isn't read, and every tag clause (`t` holds a tag, `r` removed it). The
planner is `UserFilter` (`m4dModels/UserFilter.cs`):

- `GetODataFilter` writes the exact clauses (`l`, `h`, `a`, and votes on `UserVotes` when `read`
  allows), and for each include clause that needs the predicate a **push-down**: "the user touched
  the song" on `Users`, plus the tag for `t`. The push-down is a necessary condition, so Azure
  returns a superset. The tag is looked for where its category and the clause's scope allow: the
  song's `GenreTags`, `TempoTags` or `OtherTags`, and `dance_ALL/...` or, for a clause naming
  dances, each `dance_{id}/...` ([the user cell](song-filter.md#the-user-cell)).
- `PostPredicate` ANDs the clauses that need an in-memory test and names them in a key. Vote
  clauses test `Song.NormalizedUserDanceRating` over the clause's dances (its argument, or the
  filter's own dances when it has none, groups expanded to members); tag clauses read
  `UserActivity.Replay`, the same history replay `CustomSearch.Taggers` ranks by.

`PredicateSearch` resolves any remaining `me`, builds the predicate from the deanonymized filter,
and pages it through `FilteredSearchService`. A legacy `+user|d` with no argument and no dances
still means "touched the song" and needs no predicate.

**Every other caller that flattens a filter** has to apply `SongFilter.PostPredicate` itself and
pass `appliesPredicate: true` to `SongIndex.AzureParmsFromFilter`, which throws in a debug build
otherwise (a release build logs it): the admin batch paths and `DownloadJson` test songs in their
loops, the API's filter search tests its page, and `PlayListController.FindPlaylistSongs` pages a
stored search through `FilteredSearchService`.

## `EditedBySearch` — Edit-Attribution Post-Filter

```csharp
public async Task<SearchResults> EditedBySearch(SearchOptions options, string editorUser,
    DateTime from, DateTime to)
{
    return await PostFilteredSearch(options,
        $"editedby:{editorUser}|{from:o}|{to:o}", editorUser,
        s => s.WasEditedBy(editorUser, from, to));
}
```

Returns songs where at least one edit block is attributed to `editorUser` with a timestamp in
`[from, to]`. Same underlying mechanism as `PredicateSearch` — edit attribution isn't an indexed/filterable
field, so it's checked in memory via `Song.WasEditedBy`. Used by the admin bulk-edit-by-user flow;
see [bulk-operations](../users-admin/bulk-operations.md#admin-search-and-modify-by-search) for the controller-level usage.

## `FilteredSearchService` — Cached In-Memory Post-Filter

`PostFilteredSearch` turns the page's `SearchOptions` and the predicate into a
`FilteredSearchRequest` and asks the `FilteredSearchService` singleton for one page:

```csharp
public sealed record FilteredSearchRequest(
    string Key,                // names the search and what the predicate tests
    string SearchText,
    SearchOptions Options,
    CruftFilter Cruft,
    Func<Song, bool> Predicate,
    IReadOnlySet<string> Users // whose own edits change the result
);
```

A cache miss builds the whole list once: it asks Azure for the count (`SongIndex.CountMatches`,
one `Size = 0` request), streams the matches with `StreamAll` in the search's own order with
`SongId asc` added as the final tiebreak (`search.score() desc` first when there's no sort), tests
each song, and keeps only the ids that pass, 16 bytes a song. Every page, the first included, then
loads its songs by id (`SongIndex.LoadSongsInOrder`), so the tags and votes shown are current.

| Aspect | Detail |
| --- | --- |
| Key | The index (`SearchId`, `+next`), the cruft level, and the request's key: `SongSearch` builds that from the search text, the OData filter, the sort, the query type and mode, the search fields, the scoring profile and parameters, and the predicate (the user, vote and dances for a vote search). A `me` filter is resolved before this, so two people running the same named-user search share a list |
| Lifetime | 10 minutes. The cache is per instance; this bounds how long another instance shows a list from before a user's edit |
| Invalidation | Every save goes through `SongIndex.SaveSongs`, which calls `ISearchServiceManager.ReportSongsSaved`; the service registers for it (`AddSongsSavedHandler`). It drops the lists naming a user who edited a saved song (a new vote or tag can add it) and the lists holding a saved song (an undo or a deletion can take it out), then does the same again after `IndexDelay` (5 seconds), because Azure makes an uploaded document searchable about a second later and a list rebuilt in between holds the old version. Undo, admin edits, merges and batches are all covered. The vote search names the real (deanonymized) user, so the owner's saves drop a list someone else is viewing |
| Bounds | Its own pool, separate from the ranked custom search lists: 256 lists, 500,000 songs, 2 builds at a time |
| 100K limit | `StreamAll` pages with `$skip`, which Azure caps at 100,000. Past that count the build fails with `FilteredSearchTooLargeException`, which `SongController` shows as a "Search too broad" page asking for a narrower search, for the search itself, a Spotify playlist and a CSV export |
| Pagination | `SongSearch` pages by the exact `Skip` (`SearchFrom`), which needn't be a multiple of the page size. A page past the end is empty (not clamped as the ranked pages are), so callers that page until they get no songs stop. `TotalCount` is the list's length, the results' query is the filter's `SearchString`, and facets are empty |
| Error handling | Azure Search unavailability returns an empty `SearchResults` and marks `ServiceHealth` unavailable, same as the direct-query path in `Search()` |

`SongController.Search`, `CreateSpotify` and `PlaylistExport` pass the singleton in; a `SongSearch`
built without it (tests) makes its own, which lives as long as that `SongSearch`. The cache itself
(`SongListCache`) is shared with `RankedSearchService`: single-flight builds, a concurrency cap,
a bounded LRU, and the admin page at `/Admin/RankedSearch` ("Cached Search Lists"), which shows
both pools. See [custom-search-ranking](custom-search-ranking.md).

### `SongIndex.StreamAll` — Paging Primitive

`StreamAll` is the paging primitive underlying `FilteredSearchService` (and `SearchAll`, used by admin bulk
operations to collect the full sequence into a `List<Song>`). It yields songs from Azure one page
at a time (max 1000 per request, the Azure API limit):

```csharp
// m4dModels/SongIndex.cs
public virtual async IAsyncEnumerable<Song> StreamAll(
    string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft)
{
    const int azurePageSize = 1000;

    var originalFilter = parameters.Filter;
    var originalSize = parameters.Size;
    var originalSkip = parameters.Skip;
    var originalIncludeTotalCount = parameters.IncludeTotalCount;

    parameters.Size = azurePageSize;
    parameters.IncludeTotalCount = false;
    var skip = 0;

    try
    {
        while (true)
        {
            parameters.Filter = originalFilter;  // reset before each page so cruft isn't appended repeatedly
            parameters.Skip = skip;
            var response = await DoSearch(search, parameters, cruft);
            var page = await CreateSongs(response.GetResults());
            if (page == null || page.Count == 0) yield break;
            foreach (var song in page) yield return song;
            if (page.Count < azurePageSize) yield break;
            skip += azurePageSize;
        }
    }
    finally
    {
        parameters.Filter = originalFilter;
        parameters.Size = originalSize;
        parameters.Skip = originalSkip;
        parameters.IncludeTotalCount = originalIncludeTotalCount;
    }
}
```

Key implementation notes:

- `parameters.Filter` is reset before each page because `AddCruftInfo()` (called inside `DoSearch`)
  appends to the filter; without the reset, the cruft clause would compound across pages.
- `IncludeTotalCount` is forced to `false` because Azure computes the total on every page request,
  and `StreamAll`/`FilteredSearchService` never use it.
- All mutated fields are restored in `finally`, so the caller's `SearchOptions` is unchanged after
  the call.

---

## `Page()`

```csharp
public void Page()
{
    if (Filter.Page.HasValue) Filter.Page += 1;
    else Filter.Page = 2;
}
```

Advances the internal `Filter` to the next page. Used by callers that drive `Search()` in a loop
against the same `SongSearch` instance — e.g. `SongController.CreateSpotify` paging through results
25 at a time while building a Spotify playlist.

---

## `LogSearch`

```csharp
internal async Task LogSearch(SongFilter filter)
```

Fire-and-forget background task (`IBackgroundTaskQueue`) that upserts a `Searches` row keyed by
`(ApplicationUserId, Query)`, where `Query` is `filter.Normalize(UserName).ToString()`. It finds the
row with `Search.SameSearch`, which ignores case, an index seek on the computed `QueryHash` (see
[saved-searches § The lookup](saved-searches.md#the-lookup-queryhash)). Increments
`Count` and updates `Modified`/`MostRecentPage` on repeat visits, or inserts a new row. Skipped
entirely when the request is anonymous and the `SongSearch` was built with `isCrawler: true`
(`SongController` passes `SpiderManager.IsCrawler` for the request's user agent; a signed-in
user's searches are always logged), `filter.IsEmptyUser(UserName)`,
`filter.Action == "customsearch"`, or the database is marked unhealthy. See [saved-searches](saved-searches.md) for the full data model and normalization rules this feeds.

---

## Supporting Types

### `UserQuery` vote modifiers (`m4dModels/UserQuery.cs`)

| Modifier | Meaning |
| --- | --- |
| `d` | Up-voted (`IsUpVoted`) |
| `x` | Down-voted (`IsDownVoted`) |
| `l` | Liked (`IsLike`) |
| `h` | Disliked / blocked (`IsHate`) |
| `a` | Any opinion (`IsAny`) |

`IsVoted` is `true` when the modifier is `d` or `x`.

### `Song.NormalizedUserDanceRating(string userName, string danceId)`

Returns `-1`, `0`, or `+1` based on the user's raw dance rating for the given song and dance.

### `Song.WasEditedBy(string editorUser, DateTime from, DateTime to)`

Scans the song's edit blocks for one attributed to `editorUser` with a `Time` header in range.

---

## Related Code

| File | Purpose |
| --- | --- |
| `m4d/Controllers/SongController.cs` | `DoAzureSearch` constructs `SongSearch` and calls `Search()`; see [song-search-results](song-search-results.md) |
| `m4d/Services/SongSearch.cs` | `Search`, `PredicateSearch`, `EditedBySearch`, `PostFilteredSearch`, `Page`, `LogSearch` |
| `m4d/Services/FilteredSearchService.cs` | `FilteredSearchRequest`, the filtered list cache, `InvalidateUser` |
| `m4d/Services/SongListCache.cs` | The cache both list services share |
| `m4dModels/SongIndex.cs` | `StreamAll`, `SearchAll`, `Search`, `AzureParmsFromFilter` |
| `m4dModels/UserQuery.cs` | Vote modifier parsing (`IsVoted`, `IsUpVoted`, `IsDownVoted`, `IsIdentity`) |
| `m4dModels/Song.cs` | `NormalizedUserDanceRating`, `WasEditedBy` |
| `m4dModels/SongFilter.cs` | `UserQuery` property, `DanceQuery` property, `Normalize` |
| `m4d/Utilities/UserMapper.cs` | `AnonymizeFilter` / `DeanonymizeFilter` |
