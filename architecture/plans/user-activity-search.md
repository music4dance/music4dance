# User Activity Search

**Type:** Plan
**Status:** Partially implemented. PR A (`SongListCache`, `FilteredSearchService`, vote searches
on it) is done. PR B (`IndexCapabilities`, the `UserVotes` field, coverage on the Search Index page)
is done; its production rollout (steps 2–5 below) is pending. PR C (`UserFilter`, `t` and `r`,
`UserActivity.Replay`, the planner, the call-site audit, the `UserVotesFilter` flag) is in code.
D is proposed.
**Last verified:** 2026-12-14
**Code:** `m4d/Services/SongSearch.cs` (`Search`, `PredicateSearch`, `EditedBySearch`),
`m4dModels/UserFilter.cs`, `m4dModels/UserActivity.cs`, `m4d/ClientApp/src/models/UserFilter.ts`,
`m4d/Services/RankedSearchService.cs`, `m4dModels/UserQuery.cs`, `m4dModels/SongFilter.cs`,
`m4dModels/SongIndex.cs` (`BuildIndexFields`, `DocumentFromSong`, `AddMissingIndexFields`,
`StreamAll`), `m4dModels/CustomSearch.cs` (`Taggers`), `m4d/Utilities/UserMapper.cs`,
`m4d/ClientApp/src/models/UserQuery.ts`, `m4d/ClientApp/src/models/SongFilter.ts`,
`m4d/ClientApp/src/pages/advanced-search/App.vue`

Search by what particular users did to songs: "songs I haven't marked as a favorite that User1
voted for as Salsa and User2 tagged Holiday". It takes three changes:

1. **Cached post-filtered search.** Run any search that needs an in-memory predicate through the
   list cache built for the custom search pages, so a search streams its matches once, not once
   a page. Add tag clauses (the user added, or removed, a tag) as a second predicate.
2. **Several user clauses in one filter.** The filter's `User` cell holds a list of clauses, each
   with its own user, action and dance or tag. Advanced Search keeps favorites and blocked apart
   from these activity rows.
3. **A `UserVotes` index field.** Votes become an ordinary OData filter, so a vote clause needs
   no in-memory pass.

**Constraint: no version bumps.** The index stays at `CodeVersion` 3: `UserVotes` is added in
place, the way `Artists` was. The filter keeps its cells and its `v2-` prefix: the `User` cell's
grammar grows, and every filter string that's valid today still means the same thing.

## Today

- **`UserQuery`** is one clause, `[+|-]{user}|{modifier}`. `l` and `h` are favorites and blocked,
  `a` is "touched the song" (the UI calls it "tagged"), and `d` and `x` are voted for and voted
  against. `l`, `h` and `a` become OData on the `Users` field, which holds one entry per user in
  `ModifiedBy` (`name`, `name|l` or `name|h`).
- **`d` and `x` aren't in the index.** When the filter also has dances, `SongSearch.Search` sends
  it to `VoteSearch`, which tests `NormalizedUserDanceRating` against each of the filter's dances
  (groups expanded). The vote's dances are the filter's dances, so "User1 voted for Salsa" can't
  be combined with a search over other dances. With no dances, `d` falls through to OData and
  means "touched the song".
- **`PostSearch`** streams every match of the OData part with `$skip` paging, keeps every matching
  `Song` in memory, and slices out one page. It does all of that again for every page. A Spotify
  export from a vote search (`SongSearch.Page()` in a loop) streams the whole set once for each 25
  songs. `EditedBySearch` (Admin Search) works the same way.
- **`RankedSearchService`** already solves the paging problem for the custom search pages: it
  streams once, keeps a slim list of ids, loads each page by id
  (`SongIndex.LoadSongsInOrder`), and caches lists with single-flight builds, a concurrency cap,
  a bounded LRU and an admin page. See [custom-search-ranking](../search/custom-search-ranking.md).
  That doc's Future improvements list moving `VoteSearch` and `EditedBySearch` onto it, and
  indexing user votes. This plan does both.

## 1. Cached post-filtered search

### The list cache

Split the cache half of `RankedSearchService` (`GetList`, single flight, `MaxConcurrentBuilds`,
the LRU, `Snapshot`, `Remove`, `Clear`) into a `SongListCache` class with its own bounds and
lifetime. Two singletons use it:

| Cache | Used by | Lifetime | Bounds |
| --- | --- | --- | --- |
| Ranked (as today) | Custom search pages, seasonal playlists | 6 hours | 512 lists, 250,000 songs |
| Filtered (new) | Any search with a post-filter: user clauses, `EditedBySearch` | 10 minutes | 256 lists, 500,000 songs |

Separate pools mean a burst of user searches can't evict the custom search lists that crawlers
and the seasonal playlists depend on. The admin page (`/Admin/RankedSearch`) shows both pools,
and its title becomes "Cached search lists".

### What a filtered list holds

A filtered list keeps the search's own order rather than ranking. The build:

1. Takes the search's `SearchOptions` and adds `SongId asc` as a final tiebreak (and
   `search.score() desc` first when the sort is relevance), as `SnapshotSongIds` does, so `$skip`
   pages are stable.
2. Streams the matches with `Select` of `SongId` and `Properties`, tests each song against the
   predicate, and keeps the id when it passes. The song is let go.
3. Stores the ids in streamed order, 16 bytes a song.

Pages load with `LoadSongsInOrder`, as the ranked pages do, and `TotalCount` is the list's length.
Facets stay empty, as they are in `PostSearch` today.

**The 100K `$skip` limit.** `StreamAll` pages with `$skip`, which Azure caps at 100,000. The build
asks for the count first (one `Size = 0` request) and, past 100,000, fails with a message asking
for a narrower search. The push-down filters below keep real searches far under that. Key-set
paging would lift the limit but loses Azure's sort order, since the list would have to be sorted
in memory by a reimplementation of every `SongSort`.

### The service

```csharp
public sealed record FilteredSearchRequest(
    string Key,                // identifies the predicate; the cache can't key a lambda
    string SearchText,
    SearchOptions Options,
    CruftFilter Cruft,
    Func<Song, bool> Predicate,
    IReadOnlySet<string> Users // the users whose edits change the result, for invalidation
);

public class FilteredSearchService
{
    public Task<SearchResults> Search(SongIndex index, FilteredSearchRequest request, int page, int pageSize);
    public IAsyncEnumerable<Song> StreamAll(SongIndex index, FilteredSearchRequest request);
    public void InvalidateUser(string userName);
}
```

`PostSearch` goes away. `VoteSearch` and `EditedBySearch` become callers that build a request.
Any other lambda can do the same; the caller supplies a key that names what the lambda tests.

**The key** is the index (`SearchId`, plus `+next`), the filter as `SongFilter.Normalize` writes it
with the page removed and every `me` resolved to the signed-in user, the cruft level, and the
predicate key. Two people who run the same search share a list. A search that names `me` gets one
list per user.

**Freshness.** A user who votes for a song while browsing their own vote search expects to see it
on the next search. Three things cover that:

- The song save path calls `InvalidateUser(editor)`, which drops every list whose `Users` includes
  that user. Only the user's own edits change their votes and tags; an admin's `DeleteTag` or a
  merge waits for the lifetime.
- The lifetime is 10 minutes, which bounds staleness on other instances. The cache is per
  instance, as the ranked cache is.
- Songs load fresh for every page, so the tags and votes shown are always current. Only joining or
  leaving the list waits.

### Push-down

Every include clause on a user's activity implies the user touched the song, which the index
already knows. The planner (section 2) adds that clause's OData, `Users/any(t: t eq 'user2' or t
eq 'user2|l' or t eq 'user2|h')` (what `UserQuery` writes for `a`), to the Azure filter. A tag
clause also adds the tag through `TagQuery`, with ring expansion. These are necessary conditions,
so the Azure query returns a superset and the predicate trims it. For most users this shrinks the
stream to the few hundred songs they've touched. Bots (`batch-s`, `tempo-bot`) have touched tens
of thousands, which is still well under the limit. Exclude clauses can't push down.

## 2. Several user clauses

### Wire format

The `User` cell becomes a list of clauses separated by `;`:

```text
clause    = sign user "|" modifier [ ":" argument ]
sign      = "+" (include) | "-" (exclude)
modifier  = "l" | "h" | "a" | "d" | "x" | "t" | "r"
```

| Modifier | Meaning | Argument |
| --- | --- | --- |
| `l` | In the user's favorites | none |
| `h` | In the user's blocked list | none |
| `a` | The user touched the song (edited, voted or tagged) | none |
| `d` | The user voted for the dance | dance ids, comma-separated, any of them; groups expand to members. **No argument: the filter's own dances, as today** |
| `x` | The user voted against the dance | as for `d` |
| `t` (new) | The user holds the tag: added it and hasn't removed it | one tag, `Value:Category` |
| `r` (new) | The user removed the tag: their last action on it was a removal | one tag |

Example, "not in my favorites, User1 voted for Salsa, User2 tagged Holiday":

```text
-me|l;+user1|d:SLS;+user2|t:Holiday:Other
```

In the whole filter string the cell is escaped as every cell is (`-` becomes `\-`).

Why this needs no version bump:

- A cell with one clause and no argument parses exactly as today, so saved searches, the
  `Searches` table, bookmarks and the default `-me|h` keep their meaning.
- Usernames can't contain `:`, `;`, `,`, `|` or `@`
  ([account-management](../users-admin/account-management.md#allowed-characters)), so `;` and the
  `:` after the modifier can't be confused with a name. A tag argument is the last thing in its
  clause, so the `:` inside `Holiday:Other` is safe. Tags aren't barred from `;`, so the argument
  escapes `;` and `\` with a backslash.
- No new cell, so nothing moves and no `v3-` prefix is needed.

**Case.** `UserQuery` lowercases its whole string today. The new parser lowercases the user and
modifier only, keeps the argument as written, and resolves a tag argument to its primary through
the `TagManager` before building OData, since `OtherTags/any(t: t eq ...)` is case-sensitive.

**Limits.** At most two list clauses (`l`, `h`) and four activity clauses. The server ignores
clauses past those (and logs it). The UI doesn't offer more.

**Who can use what** (decided 2026-12-13):

- **Sign-in.** A search that needs a predicate requires sign-in; anonymous visitors get the same
  `RedirectException("Login", Filter)` that a `me` clause gets today. Crawlers don't sign in, so
  they never start a build, and the anonymous edge cache never holds these pages. Clauses that
  are plain OData (`l`, `h`, `a`, and `d` and `x` once `UserVotes` is read) stay open to everyone.
  This closes today's anonymous `+user|d` vote search until the `UserVotes` read switch is on.
- **Premium.** Every signed-in user gets one activity clause; premium (and trial) users get up to
  four. More than one activity clause without premium throws `RedirectException("RequiresPremium")`,
  as a `Level` filter does. List clauses aren't limited by subscription.

### The model

- **`UserFilter`** (server and client, new) is the list of clauses, with `Parse`, `ToString`
  (canonical order: list clauses, then activity clauses as entered), `Description`, `IsDefault`,
  `IsEmpty`, and per-clause anonymize and deanonymize.
- **`UserQuery`** stays the single clause and gains `Argument`, `IsTagged` (`t`) and `IsUntagged`
  (`r`). On the client, `parts` maps any unknown modifier to `"T"`, which is what `a` reads as:
  `t` needs its own code there before anything writes it. As built, `t` is `"G"` and `r` is `"R"`.
- **`SongFilter.UserFilter`** returns every clause. `SongFilter.UserQuery` keeps returning one
  clause (the first) for the callers below that only make sense for a single user.

### Evaluating clauses in memory

`UserActivity.Replay(song, tagManager)` walks the song's history once, the way
`CustomSearch.Taggers` does, and yields per user: the tags held (song-level and any dance-level
`Tag+`, resolved to primaries) and the tags removed. As built, a tag counts where the index has
its class (Music on the song, Style on a dance, the rest on either), so the push-down stays a
superset; votes aren't part of the replay, since `d` and `x` read `NormalizedUserDanceRating`. `DeleteTag` removes a
tag from everyone's held set without counting as anyone's removal. `CustomSearch.Taggers` then
becomes a thin caller of the same replay, so the rank key and the filter agree on what "tagged"
means. `d` and `x` keep using `NormalizedUserDanceRating`'s sum, so this doesn't change which songs
a vote search finds.

### Planning a search

`SongFilter.BuildOdataFilter` asks the `UserFilter` for its OData, passing what the index can
do (whether the `UserVotes` read switch is on). Each clause is one of:

| Clause | `UserVotes` off | `UserVotes` on |
| --- | --- | --- |
| `l`, `h`, `a` | Exact OData on `Users` | same |
| `d`, `x` include | Push-down (`Users`) plus predicate | Exact OData on `UserVotes` |
| `d`, `x` exclude | Predicate only | Exact OData on `UserVotes` |
| `t`, `r` include | Push-down (`Users`, and the tag for `t`) plus predicate | same |
| `t`, `r` exclude | Predicate only | same |

`UserFilter.PostPredicate(tagManager, capabilities)` ANDs the clauses that need a predicate, or
returns null when none do. `SongSearch.Search` dispatches on that: null goes straight to
`SongIndex.Search`, as now, and anything else goes to `FilteredSearchService` with the predicate's
key built from the clauses. The `IsVoted && DanceQuery.Dances.Any()` special case goes, since a
legacy `d` clause with no argument just takes its dances from the filter.

For the example above with `UserVotes` on, Azure does all but the tag test:

```text
Users/all(t: t ne 'me|l')                            -me|l, exact
and UserVotes/any(t: t eq 'user1|SLS|+')             +user1|d:SLS, exact
and Users/any(t: t eq 'user2' or ... )               +user2|t:..., push-down
and OtherTags/any(t: t eq 'Holiday')                 +user2|t:..., push-down
```

and the predicate replays only the songs that pass, checking that User2 still holds the tag.

### Other code that reads the user cell

Every path that turns a filter into a query has to either go through the planner or apply the
predicate. Otherwise it gets the push-down superset and silently returns songs the clause should
have dropped.

| Code | Change |
| --- | --- |
| `SongSearch.Search` | Resolve `me` and anonymize per clause. Sign-in is needed if any clause is `me` or the search needs a predicate; premium for more than one activity clause. Dispatch as above |
| `UserMapper.AnonymizeFilter`, `DeanonymizeFilter` | Rewrite clause by clause. Today's `filter.User.Replace(userName, ...)` would corrupt a second name that contains the first |
| `SongFilter.Normalize`, `IsEmptyUser`, `Description`, `SwapUser`, `GetDefault` | Work on the clause list. The default is still exactly `-me\|h` |
| `SongController.CreateSpotify`, `PlaylistExport`, `SpotifyFromFilter` | Already go through `SongSearch`; they now page a cached list instead of re-streaming |
| `PlayListController.FindPlaylistSongs` (users' own search playlists) | Go through `FilteredSearchService` when the stored search has a predicate |
| Admin `SongsController` batch modify and refresh by search, `SongController` batch paths using `StreamAll` and `StreamAllFromSnapshot` | Apply `PostPredicate` in the loop. These build single-clause filters today, so this guards hand-built ones |
| `SongController` export title and `IsUserOnly` | True only for a single clause, as now |
| `DanceBuilder`, `SongIndex` favorites counts, `DanceMusicCoreService` | Build their own single-clause filters; no change |
| `SongIndexLocal` (sandbox) | Evaluates `UserFilter` through the same replay, so the sandbox lists the same songs |

### Advanced Search

The "By User" row splits into two groups.

**Lists**, for one user (default `me`):

- Favorites: Any (default), Only my favorites, Not my favorites
- Blocked: Hide my blocked list (default), Show them, Only my blocked list

That's zero to two clauses. "Not my favorites" with "Hide my blocked list" is the common "find me
something new" search, which one select can't express today.

**User activity**, rows of:

```text
[Include | Exclude] [user name] [voted for | voted against | tagged | removed tag | edited] [dance or tag] [x]
```

- The dance picker offers dances and groups; the tag picker is the one the page's Tags field uses.
  "edited" takes neither.
- "+ Add user activity" adds a row: one for a signed-in user, up to four for premium. For a user
  without premium the button stays, with a "Premium content" link like the one under Bonus
  content, and the server enforces the limit. Anonymous visitors see
  the section with a sign-in prompt in place of the rows.
- The old "Include all songs I voted for Salsa, Rumba" option, which took the page's dances, is
  gone. Loading a legacy `+me|d` filter turns it into a row with the filter's dances filled in.
- The live description above Submit reads, for the example, "excluding songs in my favorites,
  including songs user1 voted for Salsa and that user2 tagged Holiday".

The results page headers (`SearchHeader`, `SongLibraryHeader`) show the same description. "Change"
round-trips through the filter string, so it needs nothing new.

**Server and client descriptions** are separate implementations, as for every filter field. Add a
shared JSON file of filter strings and expected descriptions that both test suites read, starting
with the user cell.

## 3. The `UserVotes` index field

### The field

```csharp
new(UserVotesField, SearchFieldDataType.Collection(SearchFieldDataType.String))
{
    IsSearchable = false, IsSortable = false, IsFilterable = true, IsFacetable = false
}
```

One entry for each user and non-group dance with a non-zero net vote, `{user}|{danceId}|+` or
`|-`: the user lowercased as `Users` has it, the dance id as the dance fields have it. The vote is
`NormalizedUserDanceRating`, unconfirmed sources included (the clause names the user, so whether
the source is trusted doesn't matter). Group votes aren't indexed, as group dance fields aren't;
a group in a clause expands to `search.in` over its members.

```text
+user1|d:SLS        UserVotes/any(t: t eq 'user1|SLS|+')
+user1|d:LTN        UserVotes/any(t: search.in(t, 'user1|CHA|+,user1|RMB|+,...', ','))
-user1|x:SLS        UserVotes/all(t: t ne 'user1|SLS|-')
```

It's filterable only: no suggester (a field that already exists can't join one without a
rebuild), not searchable, not facetable. The partner API's aliases point at the same index and
ignore fields they don't select.

### Rollout, following the `Artists` field

The steps and the trap are the ones in
[individual-artists § 5–6](../songs/individual-artists.md#5-search-index-integration), and
[artist-index-operations](../runbooks/artist-index-operations.md) is the runbook to copy:

1. **Generalize capability detection.** `DocumentFromSong(song, includeArtists)` becomes
   `DocumentFromSong(song, IndexCapabilities)`, a record of the optional fields the live index has,
   read once a batch through `SearchServiceInfo.HasFieldAsync`. `Artists` and `UserVotes` both use
   it, and the next in-place field costs one property.
2. **Add the field** in `BuildIndexFields` (which `SongIndexNext` inherits), then
   **Admin > Search Index > Add missing fields** on test, then production.
3. **Wait out the schema cache** (10 minutes) or restart. `Upload` replaces whole documents, so an
   instance that still thinks the field is missing would null out backfilled values.
4. **Backfill** by re-saving every song (**Reload All Songs**). No partial merges, for the reasons
   in individual-artists § 6.2.
5. **Verify coverage** on the Search Index page. Its UserVotes column shows how many documents
   carry the field and how many have a confirmed dance rating (`dance_ALL/Votes ne null`) but no
   `UserVotes`. That second number should be zero; a larger one means step 3 was skipped, so run
   step 4 again.
6. **Turn on the read switch**, feature flag `UserVotesFilter`, which tells the planner `d` and `x`
   are exact OData. With the flag off, vote clauses take the in-memory path, so the flag can be
   turned off again at any time.

Reloading the local index from an `index-*.txt` export taken before the backfill leaves the field
empty, so the `reload-local-data` skill needs step 4 afterwards until the exports carry it.

## Pull requests

Separate PRs, in this order. The `UserVotes` write side doesn't depend on the others and can go
first, so the backfill is done by the time the planner reads it.

| PR | Contents | Visible change |
| --- | --- | --- |
| A | `SongListCache` split out; `FilteredSearchService`; `VoteSearch` and `EditedBySearch` moved onto it; `InvalidateUser` from the save path; both pools on the admin page | Vote searches and exports page without re-streaming |
| B | `IndexCapabilities`; `UserVotes` field and `DocumentFromSong`; coverage on the Search Index page. Then the rollout steps 2–5 in production | None until the flag |
| C | `UserFilter` (server and client), the `t` and `r` modifiers, `UserActivity.Replay` (and `Taggers` on top of it), the planner and push-down, the call-site audit, sandbox support, the `UserVotesFilter` read switch | Hand-built multi-clause filters work |
| D | Advanced Search lists and activity rows, the descriptions, the shared description fixtures | The feature |

When D ships, fold the design into [song-filter](../search/song-filter.md) (the user cell),
[song-search-service](../search/song-search-service.md) (dispatch, `FilteredSearchService`) and
[custom-search-ranking](../search/custom-search-ranking.md) (the shared cache), and delete this plan.

## Testing

- **Wire format:** every `UserQuery` string in the current tests parses and writes back unchanged;
  multi-clause round trips, escaping of `;` and `-`, argument case kept. The same vectors run on
  the server and the client.
- **Replay:** `Tag+`, `Tag-`, re-add after removal, `DeleteTag`, dance-level tags, tag rings,
  `UserProxy`, votes summed across edits.
- **Planner:** for each clause type, the OData with `UserVotes` off and on, and whether a predicate
  remains; the push-down is a superset (property test against the replay over the test songs).
- **Cache:** a key per resolved `me`; `InvalidateUser` drops only lists naming that user; the
  100K count guard; pages past the end.
- **`SongSearch`:** legacy `+me|d` with dances finds what it found before; identity in a second
  clause needs sign-in; a predicate search needs sign-in and a plain-OData one doesn't; a second
  activity clause needs premium.
- **`UserVotes`:** `DocumentFromSong` with and without the capability; group expansion.
- **Client:** Advanced Search builds the example filter from rows and loads it back; legacy `d`
  becomes a row; at most four rows.
- **Sandbox e2e:** an activity search over seeded users in `m4d.Sandbox`.

## Risks

- **Crawler cost.** Each new user-clause URL can start a build. The build cap (2 at a time) and the
  push-down bound the cost per build. Requiring sign-in for predicate searches keeps crawlers
  from starting builds at all.
- **Privacy.** Searching by another user's votes and tags is possible today (`+user|d`), and the
  same names show in song history subject to anonymization. Anonymizing per clause keeps today's
  rules; it doesn't widen them.
- **Stale order across instances.** Another instance's list can be up to 10 minutes behind a
  user's edit.
- **A missed call site** returns the push-down superset without error. The audit table above is
  the checklist, and PR C adds a debug assertion in `AzureParmsFromFilter` when a filter with a
  predicate is flattened by a caller that hasn't said it applies the predicate. As built it throws
  in a debug build and logs in a release build; callers say so with `appliesPredicate: true`.

## Decisions

Settled 2026-12-13:

1. **Sign-in** is required for searches that need a predicate (see "Who can use what").
2. **Premium:** one activity clause for every signed-in user, up to four for premium.
3. **Dance-level tags:** `t` and `r` match a tag on the song or on any of its dances. A
   dance-scoped argument (`t:International:Style@SLS`) can be added later if wanted.

## Alternatives considered

- **A `UserTags` field** (`{user}|{tag}`) alongside `UserVotes` would make `t` exact OData too. It
  would be several times larger (the service bots tag most songs with several genres), and with the
  push-down the tag predicate only sees songs the user touched that carry the tag. Revisit if tag
  clauses turn out slow.
- **A new filter cell for activity clauses** would keep `User` as it is, but needs a new prefix or
  shifts every later cell: a filter version bump.
- **Key-set streaming with an in-memory sort** lifts the 100K limit but has to reproduce Azure's
  sort for every `SongSort`, including relevance, and pages would differ from the same search
  without user clauses.
- **Keeping matched `Song`s in the cache** instead of ids saves one request a page, but costs
  kilobytes a song rather than 16 bytes, and shows stale tags and votes.

## Related

- [custom-search-ranking](../search/custom-search-ranking.md): the list cache this builds on
- [song-search-service](../search/song-search-service.md): `SongSearch`, `VoteSearch`, `PostSearch`
- [song-filter](../search/song-filter.md): the wire format and `UserQuery`
- [individual-artists](../songs/individual-artists.md#5-search-index-integration): adding a field in
  place, capability detection, the backfill trap
- [search-index-versioning](../search/search-index-versioning.md): what a version bump would have
  cost
- [user-name-visibility](../users-admin/user-name-visibility.md): anonymization rules for user names
  in filters
- [tag-system](../songs/tag-system.md): `Tag+`, `Tag-`, `DeleteTag` and tag rings
