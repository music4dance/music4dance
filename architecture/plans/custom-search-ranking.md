# Custom Search Ranking: Sort Seasonal Pages by How Many Sources Tagged the Song

**Type:** Plan
**Status:** Proposed; starting with option B (in-memory ranking), decided 2026-12-01
**Last verified:** 2026-12-01 (analysis of the 2026-11-23 index export and backup; code references checked)
**Code:** `m4dModels/SongFilter.cs` (`CreateCustomSearchFilter`), `m4d/Controllers/CustomSearchController.cs`,
`m4d/Services/SongSearch.cs` (`VoteSearch`, `PostSearch`), `m4dModels/SongIndex.cs` (`BuildIndexFields`,
`DocumentFromSong`, `StreamAll`, `StreamAllFromSnapshot`, `SnapshotSongIds`, `AddMissingIndexFields`),
`m4d/Controllers/PlayListController.cs` (`UpdateSpotifyFromSearch`, `BulkCreate`)

The Holiday, Christmas, Halloween and Broadway pages (`/customsearch?name=...[&dance=...]`) sort
by dance votes. The most-voted songs that pass the filter are mostly songs that one source tagged
by mistake, so the top of the Holiday page is Sinatra and Bublé standards rather than Christmas
songs. Sorting first by **how many distinct users tagged the song with one of the search's tags**,
then by dance votes, fixes that. This plan settles the ranking and lays out ways to build it.

## Decided (2026-12-01)

- **Rank by distinct users, counted once per user.** A user counts once, however many of the
  search's tags they added and however many of their playlists imported the song. Dance votes
  (`dance_{id}/Votes`, or `dance_ALL/Votes` with no dance) break ties.
- **Everyone counts the same.** People, bots (`batch-i`, `batch-s`, ...) and playlist owners each
  count as one user (`spotify` counts once, not once per editorial playlist). No weighting.
- **All four custom searches.** `holiday` and `christmas` (one tag set), `halloween` and
  `broadway`.
- **The filters don't change.** Which songs appear stays the same; only the order changes.
- **Start with option B** (in-memory ranking with a cache of slim lists). A stays the fallback if
  B's cache misses prove too slow. See [Direction](#direction).
- **The seasonal Spotify playlists use the same ranking as their page.** See
  [Spotify playlists](#spotify-playlists).

## Why: the data

The [genre tag quality](genre-tag-quality.md) analysis was re-run on the 2026-11-23 index export,
with the 2026-11-29 seasonal cleanup's rules applied, since the export predates it. It used the
same filters the custom search uses: 5,956 Holiday songs and 1,978 Halloween songs. The proxy for
"obviously right" is a seasonal word in the title (Christmas, Santa, Jingle, ...; ghost, monster,
witch, ...). It undercounts, more so for Halloween, so it's used to compare orders, not as a score.

Share of the top N songs with an obviously seasonal title:

| Page | Sort | Top 10 | Top 25 | Top 50 | Top 100 |
| --- | --- | --- | --- | --- | --- |
| Holiday, all dances | dance votes (today) | 0.00 | 0.16 | 0.22 | 0.32 |
| Holiday, all dances | distinct users, then votes | 0.70 | 0.80 | 0.76 | 0.80 |
| Holiday, Slow Foxtrot | dance votes (today) | 0.10 | 0.44 | 0.62 | 0.68 |
| Holiday, Slow Foxtrot | distinct users, then votes | 0.80 | 0.76 | 0.82 | 0.83 |
| Halloween, all dances | dance votes (today) | 0.10 | 0.16 | 0.16 | 0.13 |
| Halloween, all dances | distinct users, then votes | 0.70 | 0.56 | 0.48 | 0.41 |

Waltz, Cha Cha, East Coast Swing, Rumba, West Coast Swing and Jive show the same pattern.
Counting each playlist as its own source scored a little higher (0.88 at the top 25 for Holiday),
but it lets one account count a dozen times. The once-per-user count is simpler and easier to
explain.

Today's Holiday top 5 is Fly Me to the Moon, Sway, Wake Me Up Before You Go-Go, Breakaway and The
Way You Look Tonight, each held in by a Spotify artist genre alone. The first Christmas song is
number 19. Ranked by distinct users, the top 5 is Rockin' Around the Christmas Tree, All I Want for
Christmas Is You, Jingle Bell Rock, Like It's Christmas and Santa Tell Me, each tagged by 10–12
users. The Halloween top 5 goes from Candyman, Pon de Replay, Señorita, September and Havana to
Superstition, I'm In Love With a Monster, Disturbia, Witchcraft and Ghostbusters.

The fallback to votes matters too. 40% of Holiday songs and 91% of Halloween songs have a single
source, so below the top few hundred the order is still by votes.

The scripts are kept, uncommitted, in `local/seasonal-rank/`: `seasonal_rank.py` builds the data,
`compare.py` prints the tables, and `top.py` prints the lists side by side.

## The ranking, precisely

For a custom search with tag set *T*:

- **Rank key** = the number of users whose **current** tags on the song (after their `Tag-` and
  any `DeleteTag`) include a tag in *T*. Alias tags resolve to their primary first (`Hoiday:Other`
  is an alias of `Holiday:Other`). `Song.GetUserTags(user)` is the per-user view that
  `SeasonalTagCleanup` already uses.
- **Sort** = rank key desc, then the dance's votes desc (`dance_ALL` with no dance).
- **Tag sets**, taken from the filters in `CreateCustomSearchFilter`:

  | Search | *T* |
  | --- | --- |
  | `holiday`, `christmas` | `Holiday:Other`, `Christmas:Music`, `Holiday:Music` |
  | `halloween` | `Halloween:Other` |
  | `broadway` | `Broadway:Music`, `Show Tunes:Music`, `Musicals:Music`, `Broadway And Vocal:Music` |

  Broadway wasn't part of the analysis above (no title word marks a show tune), so look at its top
  25 once it's built.

The tag sets should live in one definition that both the filter and the rank use, so they can't
drift apart. Today the filter strings are written inline in `CreateCustomSearchFilter`.

## What constrains the design

- **Azure AI Search sorts only on single-valued sortable fields.** `$orderby` can't take an
  expression or count items in a collection. Tags are indexed as plain string collections
  (`OtherTags`, `GenreTags`), with no counts and no record of who added them.
- **Who tagged what exists only in the song's history.** That's the compressed `Properties` field,
  so computing the key at query time means loading every candidate song's history.
- **There are two consumers.** `CustomSearchController` goes through `SongSearch.Search()` to
  `SongIndex.Search`. `PlayListController.UpdateSpotifyFromSearch`, which refreshes the "Holiday
  Cha Cha"-style Spotify playlists monthly, calls `SongIndex.Search` directly and **overwrites any
  raw filter's sort** with `dance_{id}/Votes desc`. Whatever we build has to change that override,
  or the playlists keep the old order.
- **Fields can be added in place.** Azure allows adding fields to a live index without a version
  migration; `Artists` was added that way. Existing documents read the new field as null until
  they're re-uploaded. The schema cache (`HasFieldAsync`, 10 minutes) and the "upload is a full
  replace" trap apply. See [individual-artists §5](../songs/individual-artists.md#5-search-index-integration).
  Removing or redefining a field does need a [versioned migration](../search/search-index-versioning.md).
- **Memory is a known risk.** Production ran out of memory on B1 in October 2026 and now runs on B2
  (3.5 GB). Anything held in memory must be bounded, and a cache miss mustn't hold thousands of
  full `Song` objects at once.
- **Anonymous pages are edge-cached for 24 hours** (see [edge-cache](../runbooks/edge-cache.md)).
  Origin load from these pages is modest, and a change in order needs a purge of `/customsearch` to
  show up promptly.
- **Timing.** It's December 1st, and the Holiday page sees most of its traffic in the next three
  weeks.

## Options

### A. Computed rank fields in the index

Add sortable integer fields holding each song's rank key, computed in `DocumentFromSong`, and sort
on them.

- **Shape.** A complex field `TagSources` with one `Int32` sortable, filterable subfield per tag set
  (`TagSources/holiday`, `TagSources/halloween`, optionally `TagSources/broadway`). This is the same
  pattern as `dance_{id}/Votes`, which is already sorted on. A song with no tag in a set gets null
  for that subfield.
- **Query.** `CreateCustomSearchFilter` sets `SortFields` to
  `TagSources/holiday desc, dance_SFT/Votes desc`. One request per page; paging and total count
  work as they do today.
- **Freshness.** Automatic. Every edit re-uploads the song's document, and the key is recomputed
  with it.
- **Rollout.** This follows the `Artists` precedent:
  1. Add the field with `AddMissingIndexFields`.
  2. Write it once `HasFieldAsync` sees it. Wait out the schema cache, or restart, before the
     backfill.
  3. Backfill: re-upload the songs that match any custom search filter (about 8,000, not all
     103,000). Use an admin batch with Report and Apply modes, like `BatchSeasonalCleanup`.
  4. Switch the sort on behind a flag or setting once the backfill is verified.

  Until the backfill finishes, most matching songs read null and would sort as if no one had
  tagged them, so sorting waits on step 4.
- **Playlists.** As in [Spotify playlists](#spotify-playlists). Here, the rebuilt filter carries
  the new sort, and the override leaves custom searches alone.
- **Nulls.** Songs in a filter but with no tag in the set (via an alias, say) read null. We're
  fairly sure Azure sorts nulls last in a descending sort, and other code depends on it. Confirm
  it before relying on it here, or write 0 for those songs.
- **Sandbox.** `SongIndexLocal` needs the same sort for raw custom search filters.
- **Generalizing.** Not free, but cheaper than it looks. Adding a tag set means adding a subfield
  in place and backfilling only the songs that carry those tags. Changing an existing set's tags
  means another backfill of its songs. A dropped set leaves a dead subfield until the next index
  version.
- **Effort.** Small: one PR plus a backfill run. It could ship well before the holidays.

### B. In-memory ranking over the filtered candidates, with a cache of slim lists

This generalizes today's `PostSearch` (behind `VoteSearch` and `EditedBySearch`) into a "rank in
memory, then load one page" service.

- **On a cache miss:**
  1. Stream the candidates for the filter with `StreamAll`, selecting only `SongId`, `Properties`
     and the votes field.
  2. Compute `(SongId, rank key, votes)` for each song and let the `Song` go.
  3. Sort, and cache the slim list: about 24 bytes a song, so roughly 150 KB for the 6,000-song
     Holiday list.
- **On every request.** Slice the page's ids from the list and load just those songs by id
  (`search.in(SongId, ...)`, the way `StreamAllFromSnapshot` does), keeping the list's order. The
  total count is the list's length.
- **Cache.**
  - Key: the normalized filter string plus a ranker id.
  - Bounded LRU: a cap on lists and on total entries, for example 32 lists or 250,000 entries.
  - TTL around an hour.
  - Single-flight builds (a shared `Lazy<Task>` per key), so a crawler walking every dance page
    doesn't start parallel builds of the same list.
  - Staleness up to the TTL is acceptable, since the edge cache already serves day-old HTML. A
    global generation counter, bumped by `SaveSongs`, could make edits show up sooner.
- **Cost of a miss (estimate; measure it).**
  - The all-dances Holiday list streams about 6,000 song histories: six requests and a few
    megabytes, plus parsing. That's likely one to a few seconds.
  - A per-dance list is 100–400 songs, well under a second.
  - CPU and transient memory rise during a build. Selecting only the needed fields, and not
    keeping `Song` objects, bounds the memory.
- **What it fixes on the way.** `PostSearch` today re-streams everything **on every page** and keeps
  every matching `Song`, not just the page. With a ranker it becomes "a predicate plus a key over
  the same machinery". Vote searches get paging that doesn't rescan, and memory that scales with
  the page size.
- **Playlists.** `UpdateSpotifyFromSearch` calls the same service as the page; see
  [Spotify playlists](#spotify-playlists). Each seasonal playlist is a per-dance list, which is the
  cheap case, and the monthly refresh warms the cache for those pages as a side effect.
- **Generalizing.** Good. Any computable predicate or key works with no schema change and no
  backfill, including ones that change often.
- **Costs.**
  - First-hit latency.
  - More moving parts: the cache, its bounds, single-flight builds, and invalidation.
  - Per-instance caches.
  - No facets on ranked results; custom searches don't use them.
  - It puts Azure load on cache misses rather than on writes.
- **Effort.** Medium: the service, the cache, tests, moving `VoteSearch` and `EditedBySearch` over,
  and the playlist path.

### C. A resident rank table plus id-only queries (a hybrid of A and B)

Keep in memory a compact map, `SongId` to rank keys, for only the songs that carry a tracked tag
(about 8,000 entries, well under 1 MB).

- **Building the map.** Build it at startup in the background, or load it from a snapshot in the
  app data folder, as `dance-environment.json` is. Keep it current in `SaveSongs`, where documents
  are built anyway.
- **A query** then needs no histories. It does an id-and-votes pass (`SnapshotSongIds` with
  `Select` of `SongId` and the votes field, a few small requests), sorts by (map key, votes),
  caches the slim list as in B, and loads the page by id.
- **Pros.**
  - Cheap misses, a small fraction of B's.
  - No schema change.
  - It generalizes to any per-song computed value.
- **Cons.**
  - A second copy of derived data to keep in sync. Only the instance that saved a song sees the
    change until the next rebuild; that's fine on one instance, wrong on several.
  - The startup build streams the tagged songs' histories once.
  - A restart without a snapshot serves vote order until the build finishes.
- **Effort.** Medium-large.

### D. Precomputed ranked lists on a schedule

A recompute job (alongside `songstats`, or before the monthly seasonal playlist refresh) computes
the complete ordered id list for each custom search and dance. It writes them to the app data folder
or SQL. Pages and playlists read slices and load songs by id.

- **Pros.**
  - Zero ranking work at request time.
  - Pages and playlists see exactly the same order.
  - Easy to inspect.
- **Cons.**
  - Stale between runs. New holiday imports arrive daily in November and December, so a song
    added today wouldn't appear until the next run, unless new songs are merged in at the bottom.
  - Only predefined searches.
  - Another job to schedule and monitor.
  - Deleted songs must be skipped at render time.
- **Effort.** Medium.

### E. Tag-strength buckets in a filterable collection (general, but awkward)

Index a string collection like `TagStrength` with cumulative thresholds per tag that 2 or more
users added: `Holiday:Other>=2`, `>=3`, `>=5`, `>=10`.

- **Sorting.** `$orderby` still can't use them. A pager would facet once for the bucket counts, then
  query bucket by bucket (each sorted by votes) for the slice a page needs.
- **What it unlocks.** A general "at least N people tagged it" filter for any tag in Advanced
  Search, not just seasonal pages.
- **Cons.**
  - It ranks by one tag's count, not distinct users across a set (unless sets get their own
    entries).
  - It needs a full backfill of all 103,000 songs.
  - The pager is complex.
- **Effort.** Large. Worth it only if the threshold filter is wanted for its own sake.

### Not pursued

- **Scoring profiles instead of `$orderby`.** Magnitude functions boost on a numeric field, so they
  need A's fields anyway. They only help if we want a blended score rather than a strict
  sources-then-votes order. The data doesn't call for that.
- **Shipping the candidate set to the client and sorting there.** The Holiday list is 6,000 songs.
  Pages are server-rendered for crawlers and edge-cached, and the playlist refresh runs server-side.

### Related cleanup: indexing user votes

`VoteSearch` post-filters because a user's per-dance votes aren't indexed. A collection field like
`UserVotes` (`{user}|{danceId}|+` or `-`, next to the existing `Users` field that already holds
user names and likes) would make "songs I voted for in Foxtrot" a plain OData filter. That removes
`PostSearch`'s main consumer, whichever option is chosen here. The cost is an in-place field add and a
backfill of every song.

## Comparison

| | A. Index fields | B. In-memory + cache | C. Resident table | D. Scheduled lists | E. Buckets |
| --- | --- | --- | --- | --- | --- |
| Request cost | One query, as today | Miss: stream histories; hit: one by-id load | Miss: id-only pass; hit: one by-id load | One by-id load | Facet + 1–2 queries |
| Freshness | Immediate | Up to TTL | Immediate on this instance | Up to the schedule | Immediate |
| Schema change | Add fields in place | None | None | None | Add field in place |
| Backfill | ~8K songs | None | Startup build | Job run | All songs |
| Memory | None | Bounded LRU | < 1 MB + LRU | Small | None |
| Generalizes | Per tag set, additive | Any predicate or key | Any per-song key | Predefined searches | Any single tag |
| Spotify playlists | Run the page's filter (it carries the sort) | Same service as the page | Same service as the page | Read the list | Pager |
| Effort | Small | Medium | Medium-large | Medium | Large |

## Direction

**Start with B.** The first draft of this plan recommended A, as the fastest way to fix this
holiday season: one small PR plus a backfill. B was chosen instead because it needs no schema change
or backfill, and it builds the general machinery that `VoteSearch` and `EditedBySearch` need anyway.

Order of work:

1. **One custom search definition** per search: its URL names (`holiday` and `christmas` share
   one), tag set, OData filter, title and description. `CreateCustomSearchFilter`, the ranker,
   `CustomSearchController`'s description `switch` and the playlist helpers all read it. The cache
   keys on the definition, not the URL name, so `christmas` and `holiday` share lists.
2. **The ranked-search service** described in B.
   - It streams with `Select` limited to `SongId`, `Properties` and the votes field, computes the
     rank key per song, and doesn't keep the `Song`.
   - It sorts, caches the slim list, and loads each page by id.
   - Single-flight builds, a bounded LRU and a TTL.
   - It also works in the sandbox, since it's built on `StreamAll` and loading by id.
3. **Measure a miss** for the all-dances Holiday list against the test index. If it's several
   seconds, pre-warm the four all-dances lists at startup and when they expire. If that isn't
   enough, fall back to A.
4. **Wire `CustomSearchController`** through the service.
5. **Spotify playlists**, as below.
6. **After deploying**, purge `/customsearch` from the edge cache and run the seasonal playlist
   refresh once (`UpdateBatch?type=SpotifyFromSearch&seasonal=true`) rather than waiting for the
   monthly schedule.
7. **Later, separately:** move `VoteSearch` and `EditedBySearch` onto the service. That retires
   `PostSearch`'s rescan-every-page and keep-every-match behavior.

C, D and E stay on hold unless B's misses prove too slow even when pre-warmed (C), a stale but free
order is wanted for something new (D), or a general tag-threshold filter is wanted (E).

## Spotify playlists

**What's there.** The backup has 85 seasonal `SpotifyFromSearch` playlists: one per dance for
Holiday and for Halloween. There are none for Broadway; `BulkCreate`'s flavors are TopN, Holiday and
Halloween.

Their stored `Search` strings were written by `BulkCreate` over several years and are inconsistent:

- Most carry the old action name `holidaymusic`, including the Halloween ones.
- Some carry an invalid sort such as `dance_CSW desc`. That's why `UpdateSpotifyFromSearch`
  overwrites every raw filter's sort.

The playlist **name** is consistent: `"{Title} {DanceName}"`, for example "Holiday Bossa Nova". It's
already the key `CustomSearchController` uses to find a page's playlist.

**Recommendation:**

- **Make the name the explicit link.** One helper maps a custom search and dance to the playlist
  name. `BulkCreate`, the page's playlist lookup, and the refresh all use it. The refresh identifies
  a seasonal playlist by matching its `Name` against the names the helper gives for the known
  custom searches and dances. It enumerates those names rather than parsing the string.
- **Refresh a seasonal playlist from the page's search.** For a playlist the helper recognizes, the
  refresh ignores the stored `Search` and runs the same ranked custom search the page runs, through
  the same service, taking the top `Count` (100) songs. Page and playlist then can't drift apart,
  and the ranking matters most for exactly those top 100.
- **Leave everything else alone.** TopN playlists and people's own `SpotifyFromSearch` playlists
  keep today's path, including the sort override.
- **Optionally, rewrite the stored `Search`** of the seasonal rows to the current filter once, so the
  admin playlist page shows what runs. The refresh no longer reads it, so this is cosmetic.
- **A Broadway playlist flavor** is a separate choice. The helper and the refresh would cover it
  without changes.

**Why not the alternatives:**

- Patching the override to set the new sort only works for A; in B the order isn't in the filter.
- Rewriting the stored strings alone still needs the refresh to recognize custom searches, and the
  strings would drift again the next time a definition changes.

## Open questions

- B's cache numbers: the list cap, the TTL, and whether edits invalidate lists (a generation
  counter) or just wait out the TTL. Settle these after measuring a miss.
- Whether pre-warming is needed at all also depends on that measurement.

## Related

- [genre-tag-quality](genre-tag-quality.md): where seasonal mis-tagging comes from, and the cleanup
- [song-search-service](../search/song-search-service.md): `SongSearch`, `VoteSearch`,
  `PostSearch`, `StreamAll`
- [song-filter](../search/song-filter.md#customsearchcontroller-canned-raw-filters):
  `CreateCustomSearchFilter`
- [content-pages](../pages/content-pages.md#custom-searches-custom-search): the custom search page
- [individual-artists §5](../songs/individual-artists.md#5-search-index-integration): adding an
  index field in place, the schema cache, the backfill trap
- [spotify-from-search-maintenance](../runbooks/spotify-from-search-maintenance.md): seasonal
  playlist creation and refresh
- [tag-system](../songs/tag-system.md): tag rings and index tag fields
