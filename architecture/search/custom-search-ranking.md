# Custom Search Ranking

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-13
**Code:** `m4dModels/CustomSearch.cs`, `m4d/Services/RankedSearchService.cs`,
`m4d/Services/SongListCache.cs`,
`m4d/Areas/Admin/Controllers/RankedSearchController.cs` (`Index`, `Clear`),
`m4d/Areas/Admin/Views/RankedSearch/Index.cshtml`,
`m4d/Controllers/CustomSearchController.cs`, `m4d/Controllers/PlayListController.cs`
(`FindPlaylistSongs`, `BulkCreateHoliday`), `m4dModels/SongIndex.cs` (`LoadSongsInOrder`,
`IndexedVotes`)

The Holiday, Christmas, Halloween and Broadway pages (`/customsearch?name=...[&dance=...]`) and the
seasonal Spotify playlists ("Holiday Salsa", "Halloween Jive", ...) list their songs by **how many
distinct users tagged the song with one of the search's tags**, then by dance votes. Azure AI Search
can't sort on that, so `RankedSearchService` ranks the matches in memory and caches the order.

## Why this order

Sorting by dance votes alone put songs that one source tagged by mistake at the top: on the
2026-11-23 index export, the Holiday page's top 5 was Fly Me to the Moon, Sway, Wake Me Up Before
You Go-Go, Breakaway and The Way You Look Tonight, and the first Christmas song was number 19.
Share of the top N songs with an obviously seasonal title (a proxy that undercounts, more so for
Halloween):

| Page | Sort | Top 10 | Top 25 | Top 50 | Top 100 |
| --- | --- | --- | --- | --- | --- |
| Holiday, all dances | dance votes (before) | 0.00 | 0.16 | 0.22 | 0.32 |
| Holiday, all dances | distinct users, then votes | 0.70 | 0.80 | 0.76 | 0.80 |
| Holiday, Slow Foxtrot | dance votes (before) | 0.10 | 0.44 | 0.62 | 0.68 |
| Holiday, Slow Foxtrot | distinct users, then votes | 0.80 | 0.76 | 0.82 | 0.83 |
| Halloween, all dances | dance votes (before) | 0.10 | 0.16 | 0.16 | 0.13 |
| Halloween, all dances | distinct users, then votes | 0.70 | 0.56 | 0.48 | 0.41 |

40% of Holiday songs and 91% of Halloween songs have a single source, so below the top few hundred
the order is still by votes. The analysis scripts are kept, uncommitted, in `local/seasonal-rank/`.
See [genre-tag-quality](../plans/genre-tag-quality.md) for where the mis-tags come from.

## The definitions: `CustomSearch`

`CustomSearch` (in m4dModels) holds one definition per search. Everything that needs to know about a
custom search reads it: the filter, the rank, the page text, and the playlist names.

| Search | URL names | Tags | Excluded |
| --- | --- | --- | --- |
| `Holiday` | `holiday`, `christmas` | `Holiday:Other`, `Christmas:Music`, `Holiday:Music` | `Halloween:Other` |
| `Halloween` | `halloween` | `Halloween:Other` | |
| `Broadway` | `broadway` | `Broadway:Music`, `Show Tunes:Music`, `Musicals:Music`, `Broadway And Vocal:Music` | |

- **`ODataFilter`** is generated from the tags: `Other` tags against `OtherTags`, `Music` tags
  against `GenreTags`, and excluded tags as `.../all(t: t ne ...)`. `ODataFilterFor(dance)` adds
  `DanceTags/any(t: t eq '{canonical name}')`. `SongFilter.CreateCustomSearchFilter` wraps it in
  the raw `customsearch` filter the page round-trips (its `dance_{id}/Votes desc` sort only shows if
  something runs that filter directly).
- **`Description`** is the quoted tag values the page shows ("Holiday" or "Christmas").
- **`CountTaggers(song, tagManager)`** is the rank key. It replays the song's history once:
  `User=`/`UserProxy=` sets the current user, song-level `Tag+` and `Tag-` add and remove that
  user's tags, and `DeleteTag` removes the tag from everyone. Tags resolve to their primary through
  the tag manager first (`Hoiday:Other` counts as `Holiday:Other`). Dance-level tags (`Tag+:SLS=`)
  don't count. The key is the number of users left holding at least one of the search's tags. Each
  user counts once, and people, bots and playlist owners count the same (`spotify` once, however
  many editorial playlists imported the song).
- **`PlaylistName(danceName)`** is `"{Title} {danceName}"`, and **`FromPlaylistName(name)`** goes
  the other way by enumerating every search and dance type and comparing names (it doesn't parse).
  `Title` is the search's own (`Holiday`), so `?name=christmas&dance=Salsa` embeds "Holiday Salsa".

## `RankedSearchService`

A singleton, registered in `AddM4dApplication`.

- **Building a list (a cache miss).** `StreamAll` over the filter, ordered by `SongId` so `$skip`
  pages are stable, with the default `Select` of `SongId` and `Properties`. Each song becomes a
  `RankedSong(SongId, Rank, Votes)` and is let go. `Votes` is `SongIndex.IndexedVotes`, the same
  value `DocumentFromSong` writes to `dance_{id}/Votes` (or `dance_ALL/Votes`), with null sorting
  last. The list sorts by rank desc, votes desc, then `SongId`. A list costs about 24 bytes a song.
  Cruft filtering is `NoCruft`, as the raw filter had.
- **Serving a page.** Slice the ids and load them with `SongIndex.LoadSongsInOrder`, one
  `search.in(SongId, ...)` request that keeps the list's order and drops ids that have since been
  deleted or merged. `TotalCount` is the list's length. A page past the end (or one so large the
  offset would overflow) is served as the last page and numbered as such.
- **Cache.** A `SongListCache`, the generic list cache that `FilteredSearchService` (vote searches,
  see [song-search-service](song-search-service.md#filteredsearchservice--cached-in-memory-post-filter))
  also uses, each service with its own pool and bounds, so a burst of vote searches can't evict
  these lists. Keyed by index (`SearchId`, plus `+next` for `SongIndexNext`), search and dance, so
  `holiday` and `christmas` share lists.
  - `Lifetime` 6 hours, the cadence of the related scheduled updates. After that, the next request rebuilds the list while concurrent requests get
    the expired one.
  - Single-flight: one build per key. Other requests for a key with no list yet wait for that build.
  - At most `MaxConcurrentBuilds` (2) builds run at once across all keys; more misses queue. A
    crawler fetching every dance's page in parallel doesn't stream them all at once.
  - A failed rebuild serves the expired list, to the request that started it as well as to the
    rest, and the key isn't retried for `RetryAfterFailure` (5 minutes). A failed first build
    throws, and the key then fails fast with `SongListUnavailableException` for the same
    window instead of streaming again on every request.
  - Bounded LRU: `MaxLists` 512 (3 searches by about 110 dances, plus the all-dances lists) and
    `MaxSongs` 250,000. Lists being built aren't evicted, and a list's last use is stamped when its
    build finishes, so the list just built isn't the one evicted.
  - Edits change the order when the list expires; nothing invalidates a list early (an admin can
    drop it). Songs are loaded fresh for every page, so the tags and votes shown are always
    current. Only a song's position waits for the rebuild, as does a newly tagged song joining
    the list or an untagged one leaving it.
- **Logging.** Each build logs `Ranked {key}: {count} songs in {ms} ms` (`Filtered ...` for the
  other pool).
- **Admin page.** `/Admin/RankedSearch`, "Cached Search Lists" (`siteAdmin`; under Admin >
  Diagnostics), lists this instance's two pools, ranked and filtered (a filtered list also shows
  the users whose edits drop it). For the ranked pool: each list's songs, age, build time, last use and state (fresh, expired,
  building, failed with the error). Picking a search and dance shows that list 100 songs a page:
  position, title, artist, the rank key, votes, and the users counted, with the tags each holds on
  hover. Above it, a count of songs at each rank key. Viewing a list that isn't cached builds it.
  `siteAdmin` can drop one list or all of them (`ClearRankedSearch`), e.g. after a batch that retags
  songs, so the next request rebuilds from the index. The cache is per instance, so with more than
  one instance the page shows only the one that served it.

Measured against `SongIndexTest` (2026-12-01, local dev server): the all-dances Holiday list
(1,776 songs) took 2.4 s on the first request, including warm-up; Halloween (1,761) 0.8 s;
Broadway (179) 0.2 s; Holiday Salsa (48) 60 ms. Hits served in 0.1–0.2 s. Production's Holiday
list is about 6,000 songs, so expect a few seconds every six hours, paid by one request. That's why
there's no pre-warming. Anonymous pages are also edge-cached for 24 hours (see
[edge-cache](../runbooks/edge-cache.md)).

**Sandbox.** `SongIndexLocal` overrides `StreamAll` (every saved song; like its raw `Search`, it
doesn't evaluate OData) and `LoadSongsInOrder`. It reports `AppliesODataFilters` false, so the
service applies `CustomSearch.Matches` (the filter evaluated against the song's tag summary and
dance ratings) while building, and the sandbox page lists the same songs the real one would.

## Consumers

- **`CustomSearchController.Index`** trims and validates `name` and `dance`, keeps the bot check,
  then calls `RankedSearch.CustomSearch(SongIndex, search, dance, page)` (25 a page). It no longer
  goes through `SongSearch`, which for a raw filter only passed it through to `SongIndex.Search`.
  Search-service errors land in the same `IsSearchServiceError` catch as before. Any other failure
  is logged and renders an empty page, as `SongIndex.Search`'s catch-all did before, rather than a
  500. The page text says the songs the most people tagged come first.
- **Seasonal Spotify playlists.** `UpdateSpotifyFromSearch` calls `FindPlaylistSongs`. A playlist
  whose name `CustomSearch.FromPlaylistName` recognizes ignores its stored `Search` and takes
  `CustomSearchTop`: the first `Count` (100) songs of the page's list that have a Spotify id,
  loaded in chunks until there are enough. Page and playlist share the cached list, so they can't
  drift apart. Everything else (Top N playlists, users' own) runs its stored `Search` with the
  dance-votes sort override, as before. Before this, the override always used `dance_ALL/Votes` for
  raw filters, since `IsSingleDance` is false for every raw filter.
- **`BulkCreateHoliday`** names new playlists with `PlaylistName`, and its stored `Search` comes
  from the generated filter. The stored strings on existing seasonal rows are inconsistent (most say
  `holidaymusic`, some carry sorts like `dance_CSW desc`), but nothing reads them for seasonal
  playlists any more.

## After deploying a change to the ranking

1. Purge `/customsearch` from the edge cache ([edge-cache](../runbooks/edge-cache.md)), or wait
   up to a day.
2. Refresh the seasonal playlists rather than waiting for the monthly run:
   `UpdateBatch?type=SpotifyFromSearch&seasonal=true` (see
   [spotify-from-search-maintenance](../runbooks/spotify-from-search-maintenance.md)).

## Alternatives considered

The 2026-12-01 plan (in git history as `architecture/plans/custom-search-ranking.md`) weighed:

- **A: computed rank fields in the index.** A `TagSources` complex field with one sortable `Int32`
  per tag set, added in place and backfilled for about 8,000 songs. One query a page and immediate
  freshness, but a schema change and a backfill for each new tag set. It's the fallback if misses
  get too slow. Confirm that Azure sorts nulls last in a descending sort before relying on it.
- **C: a resident rank table** kept current in `SaveSongs`, with id-only queries; **D: lists
  precomputed on a schedule**; **E: tag-strength buckets** in a filterable collection. All on hold.

## Future improvements

- Index user votes (a `UserVotes` collection) so vote searches become plain OData. Planned, with
  several user clauses per search, in [user-activity-search](../plans/user-activity-search.md).
- A Broadway playlist flavor for `BulkCreate`. `FromPlaylistName` already recognizes the names.
- Optionally rewrite the stored `Search` of the seasonal playlist rows to the generated filter, so
  the admin playlist page shows what runs.

## History

- 2026-12-01: custom search pages and seasonal Spotify playlists ranked by distinct taggers, then
  votes (`CustomSearch`, `RankedSearchService`). Replaced the inline filters in
  `CreateCustomSearchFilter` and the plan `plans/custom-search-ranking.md`.
- 2026-12-13: the cache split out as `SongListCache`, shared with the new `FilteredSearchService`
  (vote searches, `EditedBySearch`), which replaced `SongSearch.PostSearch`; the admin page shows
  both pools (PR A of [user-activity-search](../plans/user-activity-search.md)).

## Related

- [song-filter](song-filter.md#customsearchcontroller-canned-raw-filters): the raw `customsearch`
  filter and the page's rendering
- [song-search-service](song-search-service.md): `SongSearch`, `FilteredSearchService`, `StreamAll`
- [content-pages](../pages/content-pages.md#custom-searches-custom-search): the custom search page
- [spotify-playlist-automation](../music-services/spotify-playlist-automation.md) and
  [spotify-from-search-maintenance](../runbooks/spotify-from-search-maintenance.md): creating and
  refreshing the seasonal playlists
- [genre-tag-quality](../plans/genre-tag-quality.md): where seasonal mis-tagging comes from
- [tag-system](../songs/tag-system.md): tag rings and the index tag fields
