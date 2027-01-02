# SongFilter: Query Model, Wire Format, and the Advanced Search Pipeline

**Type:** Reference
**Status:** Current
**Last verified:** 2027-01-01 (sorts and dance thresholds); 2026-12-31 (version handling and cell escaping); 2026-12-30 (the user cell and Advanced Search's By User section); the rest 2026-10-01 (code references checked, behavior not re-traced)
**Code:** `m4dModels/SongFilter.cs`, `m4dModels/SongFilterNext.cs`, `m4d/ClientApp/src/models/SongFilter.ts`, `m4dModels/UserFilter.cs`, `m4d/ClientApp/src/models/UserFilter.ts`, `m4d/ClientApp/src/pages/advanced-search/userCell.ts`, `m4d/Controllers/CustomSearchController.cs`

## Overview

`SongFilter` is the compact, serializable query state that drives every song search on the
site — dance selection, keywords, tags, tempo/length range, user/vote scoping, sort order, and
purchase-service filtering. It exists in **parallel implementations** that must stay in sync:

| Layer  | File                                                                  |
| ------ | --------------------------------------------------------------------- |
| Server | `m4dModels/SongFilter.cs` (+ `SongFilterNext`, the v2-schema variant) |
| Client | `m4d/ClientApp/src/models/SongFilter.ts`                              |

Both serialize to and parse the same hyphen-delimited cell string (below), so a filter built by
the client and a filter parsed by the server for the same query string produce equivalent query
objects. This document covers the filter's wire format, the sub-query classes that give each field
meaning, how the **Advanced Search** page (`m4d/ClientApp/src/pages/advanced-search/App.vue`)
builds one from form state, and how the server turns it into an Azure Search OData filter and
`SearchOptions`.

It intentionally does **not** re-document `SongSearch`'s orchestration (premium gating, user
anonymization, vote/edited-by post-filters) or the controller-to-Vue results rendering — see
[song-search-service](song-search-service.md) and [song-search-results](song-search-results.md) for those. This doc is the layer _between_ the
form and that pipeline: how the query itself is represented and compiled. It also covers
`CustomSearchController` (below), a second, independent producer/consumer of `SongFilter` that
builds canned raw filters for the Holiday/Halloween/Broadway pages rather than reading one off an
Advanced Search form.

---

## Wire Format

`SongFilter.ToString()` (server) / `.query` (client) produce a single hyphen-separated string:

```
[v2-]action-dances-sortorder-searchstring-purchase-user-tempomin-tempomax[-lengthmin-lengthmax]-page-tags-level
```

- **Version**: a `v2-` prefix (checked case-insensitively) adds the `lengthMin`/`lengthMax` cells
  after `tempoMax`. Without it, length filtering isn't representable — `SongFilter.Create(bool
nextVersion, ...)` picks `SongFilterNext` vs `SongFilter` based on
  `ISearchServiceManager.NextVersion` (index schema version), not client choice.
- **Newer versions**: a `v3-` or later prefix is a string this build can't read, from a release that
  was rolled back. The server parses nothing in it and sets `IsNewerVersion`; `ToString()` gives the
  string back unchanged, so saving, logging and cloning keep it. `GetOdataFilter` throws
  `NewerFilterVersionException`, so a caller that forgets to check fails instead of searching for
  everything. `SongController`'s search, export and Spotify actions show a "Search not available"
  page (400), and `api/song` returns 400. The client never gets one of these strings from the server,
  so it has no check. The v3 format itself has a parser, writer and v2 converter on both sides
  (`m4dModels/Query/`, `m4d/ClientApp/src/models/Query/`), but `SongFilter` doesn't use them yet: see
  [search-builder](../plans/search-builder.md).
- **Cell escaping**: literal `-` inside a cell (e.g. a dance-group tag name) is escaped as `\-`
  before joining, then unescaped after splitting. The server splits on a `-` with no `\` before it;
  the client swaps `\-` for `U+001A` while it splits. A cell value of `.` or empty means "not set"
  (`ReadCell`/`readCell` both special-case it).
- **Forgiving values**: on both sides, a tempo or length range the wrong way round is swapped, a limit
  of 0 is no limit, a missing action is `Index`, and a sort that doesn't exist is the default sort.
  Sort names, `AND` and service letters are read in any case.
- **Trimming**: trailing `.`/`-` cells are stripped from the output. The server writes a plain
  `index` as `""`; the client writes `v2-index`. A last cell whose
  own text ends in `.` or `-` loses that character too (on both sides).
- **Server and client**: `song-filters.json` has cases that both test suites run, including the few
  deliberate differences and why. See
  [Shared Cases](../dev-testing/testing-patterns.md#shared-cases-for-code-in-both-languages).
- This string is what appears in the `filter` query-string parameter on every search-driving route
  (`/song/filtersearch?filter=...`, `/song/azuresearch?filter=...`, etc.) and is what
  `GetFilterFromContext` (`m4d/Controllers/DMController.cs`) reads to rehydrate the ambient
  `Filter` on every request — see [song-search-results](song-search-results.md) for that side.

### Raw filters

When `Filter.IsRaw` (action is `azure+raw*` or `customsearch`), the cells are reinterpreted: `Dances`
holds a literal OData filter string, `User` holds Azure `SearchFields`, `SortOrder` holds literal
OData sort clauses, and `Tags` holds free-form flags (e.g. `singleDance`) instead of a tag query.
`RawSearch` (`m4dModels/RawSearch.cs`) is the strongly-typed form model this round-trips through —
`new RawSearch(songFilter)` unpacks a raw `SongFilter` back into named fields for the Raw Search
admin form, and `RawSearch.GetAzureSearchParams(pageSize)` builds `SearchOptions` directly from
those fields (no OData synthesis — the filter _is_ already OData). `RawDanceQuery` gives raw
filters a best-effort `DanceQueryItem` view for display purposes only (regex-extracts a single
dance name out of the OData `DanceTags/...` clause) — it can't represent arbitrary raw queries, just
the common single-dance case produced by `SongFilter.CreateCustomSearchFilter` (see
"CustomSearchController: Canned Raw Filters" below) and admin Raw Search tooling. Advanced Search
never produces a raw filter; this section exists because `SongFilter` is shared machinery.

---

## Sub-Query Classes

Each non-scalar `SongFilter` field is a mini query language of its own, parsed from its cell string
on demand (a `SongFilter` property getter, not cached). Every one of these has a matching
client (`m4d/ClientApp/src/models/*.ts`) and server (`m4dModels/*.cs`) implementation with the same
parsing rules, so the client can preview a filter's `.description` and build its query string
without a round-trip, while the server independently re-derives the same structure to build the
Azure query.

| Field          | Class (server / client)                                               | Cell syntax                                                                                                                  | Responsibility                                                                                                                                                                                                                                                                   |
| -------------- | --------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Dances`       | `DanceQuery` / `DanceQuery.ts`                                        | `AND,` prefix (optional) + comma-separated `DanceQueryItem` values, e.g. `AND,WCS+2,CHA-1\|GenreTags`                        | Which dances, combined `and`/`or`; each item can carry a vote threshold and a dance-scoped `TagQuery`                                                                                                                                                                            |
| —              | `DanceQueryItem` / `DanceQueryItem.ts`                                | `{danceId}[*[{targetId}]][+\|-]{threshold}[\|{tagQuery}]` — regex `^([a-zA-Z0-9]+)(\*)?([a-zA-Z0-9]+)?([+-]?)(\d*)\|?(.*)?$` | One dance selection: id, optional `*` "scope dance" marker with an optional explicit member `targetId` (see below), vote threshold (`+n`/`-n`, default `1`), optional nested tag filter scoped to that dance                                                                     |
| `Tags`         | `TagQuery` / `TagQuery.ts`                                            | `^` prefix (optional, "exclude dance_ALL tags") + `TagList` syntax (`+`/`-` qualified, `\|`-delimited)                       | Song-level (and optionally dance-level) tag include/exclude, classified into Music/Style/Tempo/Other with different OData shapes per class                                                                                                                                       |
| `User`         | `UserFilter` / `UserFilter.ts` (clauses: `UserQuery` / `UserQuery.ts`) | `[+\|-]{userName}\|{modifier}[:{argument}]`, clauses separated by `;` | Identity/named-user scoping: include vs. exclude, and a modifier — `l`=liked, `h`=disliked/blocked, `a`=touched, `d`=up-voted, `x`=down-voted (argument: dance ids), `t`=holds a tag, `r`=removed a tag (argument: one tag). A single clause with no argument is the original format. See [The user cell](#the-user-cell) below, and [song-search-service](song-search-service.md) for how clauses OData can't decide go to `PredicateSearch`'s in-memory path |
| `SearchString` | `KeywordQuery` / `KeywordQuery.ts`                                    | plain text, or `` `Field:(value) ... `` (Lucene, leading backtick) for per-field search                                      | Free-text search; a leading backtick switches Azure `QueryType` to `Full` (Lucene) and enables per-field (`Title:`/`Artist:`/`Albums:`) syntax via `KeywordQuery.Update`/`Fields`. Field values escape `\`, `(` and `)`. The field syntax is the only Lucene a user gets: `KeywordQuery.AzureSearch` escapes every other special character in the text (and lowercases `AND`/`OR`/`NOT`) before `SongIndex` sends it, so `IAMSU!` or `AC/DC` is searched literally instead of failing with a 400. It keeps repeated fields and drops blank ones (an empty group is also a 400). Filter callers pass `SongFilter.AzureSearchText`, which leaves a raw admin search as typed                                                                                                |
| `SortOrder`    | `SongSort` / `SongSort.ts`                                            | `{fieldId}[_asc\|_desc]`                                                                                                     | Sort field + direction; `fieldId` must be one of a fixed allow-list (`s_directional`/`s_intrinsic`/`s_numerical` in the server class) or it's silently dropped                                                                                                                   |
| `Purchase`     | (no class — `SongFilter.SplitPurchase`/`splitPurchase` static helper) | service-code letters, optionally split by a literal `N`: `{include}[N{exclude}]`                                             | Which `MusicService` codes (`I`=ITunes, `S`=Spotify, `R`=ISRC/admin-only, etc.) a song must/must-not be available on                                                                                                                                                             |

`TempoMin`/`TempoMax`, `LengthMin`/`LengthMax`, `Page`, and `Level` (a `CruftFilter` bitmask — "not
in a publisher catalog" / "not categorized by dance" / "not confirmed by a dancer") are plain
scalar cells with no sub-class. See [unconfirmed-dance-votes](../songs/unconfirmed-dance-votes.md) for the third `CruftFilter` bit
(songs whose only dance votes come from an unconfirmed/auto-import source).

**Always go through these classes to build or parse a filter field** — this is the same rule as
[CLAUDE.md](../../CLAUDE.md)'s "Filter / Tag Construction" guidance, and this table is the map of which class
owns which field. `DanceQueryItem.fromValue`/`FromValue` and `TagQuery`'s `TagList` parsing in
particular have escaping/regex edge cases (threshold sign, `|`-delimited nested tag queries) that
are easy to get subtly wrong by hand.

### The user cell

The `User` cell is a list of clauses separated by `;`:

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
| `d` | The user voted for the dance | dance ids, comma-separated, any of them; groups expand to members. No argument: the filter's own dances |
| `x` | The user voted against the dance | as for `d` |
| `t` | The user holds the tag: added it and hasn't removed it | a tag argument (below) |
| `r` | The user removed the tag: their last action on it was a removal | a tag argument |

"Not in my favorites, User1 voted for Salsa, User2 tagged Holiday" is
`-me|l;+user1|d:SLS;+user2|t:Holiday:Other`; in the whole filter string the cell is escaped as
every cell is (`-` becomes `\-`).

A tag argument is one tag, optionally followed by where on the song it has to be:

```text
tag argument = Value [ ":" Category [ ":" scope ] ]
scope        = dance and group ids, comma-separated | "^"

+me|t:Flop:Other             anywhere on the song
+me|t:Flop:Other:CHA         on Cha Cha
+me|t:Flop:Other:CHA,RMB     on Cha Cha or Rumba
+me|t:Flop:Other:^           on the song itself
```

- A scope needs an explicit category: `Flop:CHA` is the tag `Flop` in category `CHA`. Tag values
  and categories can't contain `:`, so the third part is unambiguous.
- Groups expand to their members. An id the site doesn't know matches nothing, so a scope of only
  unknown ids finds no songs for an include clause.
- A category the scope can't hold matches nothing: a `Music` tag is only ever on the song, a
  `Style` tag only on a dance.
- With a scope, `t` means the user holds the tag at one of those places, and `r` that they removed
  it from at least one of them and hold it at none.
- Code older than 2027-01 reads a three-part argument as an invalid tag and ignores the clause,
  which widens the search. That matters only during a deploy or after a rollback.

- **Compatibility.** A cell with one clause and no argument parses exactly as the single clause
  always did, so saved searches, the `Searches` table, bookmarks and the default `-me|h` keep their
  meaning, with no filter version bump. User names can't contain `:`, `;`, `,`, `|` or `@`
  ([account-management](../users-admin/account-management.md#allowed-characters)), so neither
  separator can be confused with a name. A tag argument is the last thing in its clause, so its own
  `:` is safe; it escapes `;` and `\` with a backslash.
- **Case.** The user and modifier are lowercased; the argument keeps its case, and the server
  resolves a tag to its primary before building OData, which is case-sensitive.
- **Order and limits.** `ToString` writes list clauses (`l`, `h`) first, then activity clauses as
  entered. At most two list clauses and four activity clauses are read; the rest are ignored (and
  logged by `SongSearch`), as is a tag clause without a usable tag.
- **One clause for single-user callers.** `SongFilter.UserFilter` / `userFilter` returns every
  clause; `UserQuery` / `userQuery` the first, for callers that only make sense for one user.
- **Who can use what.** A search that needs the in-memory predicate requires sign-in; more than one
  activity clause requires premium. See [song-search-service](song-search-service.md#search--entry-point).
- **Scope in descriptions.** "including songs I tagged Flop for Cha Cha or Rumba", or "on the song
  itself" for `^`; "excluding songs user2 took the tag Flop off for Salsa". A scope of only
  unknown ids reads "for an unknown dance".
- **Descriptions.** `UserFilter.Description` (server) and `describe` (client) are separate
  implementations that read the same: "excluding songs in my favorites, including songs user1 voted
  for Salsa and that user2 tagged Holiday". A run of include clauses is joined with "and" and a run
  of exclude clauses with "or"; `me` reads as "I" and "my", other users go by their display name
  ("Anonymous" for an anonymized name, "Spotify" or "Tempo Bot" for a service or bot), and a dance
  id the site doesn't know is left out. `r` reads "user3 took the tag Rock off", so a clause can
  follow it. The `trivial` form, for a filter with nothing else to describe (both sides decide that
  the same way), drops the first lead ("All songs in charlie's favorites", "All songs except those
  charlie edited"). Both test suites read the cases, trivial ones included, in
  `m4d/ClientApp/src/models/__tests__/user-filter-descriptions.json`.

Two designs were set aside: a new filter cell for activity clauses (it needs a new prefix or shifts
every later cell, a version bump), and a `UserTags` index field that would make `t` exact OData (it
would be several times the size of `UserVotes`, and the push-down already narrows the tag
predicate to songs the user touched that carry the tag). The `UserVotes` field that makes `d` and
`x` exact is in [user-votes-index-operations](../runbooks/user-votes-index-operations.md).

### Explicit dance scoping (`*` marker) for rating sort, tempo sort, and tempo filter

Three behaviors read from a single dance's fields instead of the song's own overall ones
whenever exactly one non-group dance is selected — `SongFilter.SingleDanceId` (server) /
`SongFilter.scopeDanceName`-and-friends (client) is the shared chokepoint all three consult. The
"overall" values are not derived from the dances currently selected in the query — `dance_ALL/Votes`
is the sum of the song's vote weight across **every** dance it's rated for (`SongIndex.DocumentFromSong`),
and the tempo default is simply `Song.Tempo`, the song's own tempo attribute:

| Behavior             | 1 dance selected   | 2+ dances, no scope marker                | 2+ dances, one marked `*` |
| -------------------- | ------------------ | ----------------------------------------- | ------------------------- |
| Sort by Dance Rating | `dance_{id}/Votes` | `dance_ALL/Votes` (song's overall rating) | `dance_{markedId}/Votes`  |
| Sort by Tempo        | `dance_{id}/Tempo` | `Song.Tempo` (song's own tempo)           | `dance_{markedId}/Tempo`  |
| Tempo range filter   | `dance_{id}/Tempo` | `Song.Tempo` (song's own tempo)           | `dance_{markedId}/Tempo`  |

When more than one dance is selected, exactly one `DanceQueryItem` can carry the `*` marker (right
after the dance id, before the threshold sign — see the table above) to opt into the same
per-dance behavior explicitly, without changing which dances are actually being searched for.
`DanceQuery.PrimaryDanceId` (server) / `primaryDanceId` (client, `DanceQueryBase`/`DanceQuery.ts`)
resolves the marked item to a real (non-group) dance id: a marked plain dance is its own target,
but a marked dance _group_ has no per-dance `Votes`/`Tempo` fields of its own (the same restriction
the implicit single-dance case already has), so it only resolves when the marker also carries an
explicit **member** target — `{groupId}*{memberId}`, e.g. `LTN*CHA` (Latin, scoped to Cha Cha). A
plain dance ignores any target and is simply its own id (`RMB*` — no target needed, kept for
backward compatibility with the original single-item marker). If the named target isn't actually
one of the group's members (stale/hand-built filter), the marker is ignored as if unset. If more
than one item is marked (a hand-built/corrupted filter), the first item that resolves to a valid
id wins.

`SongFilter.SingleDanceId` folds this in as a fallback: the implicit single-dance id if there's
exactly one dance, otherwise the explicit `PrimaryDanceId`. Everything downstream — `ODataSort`'s
tempo-sort dispatch, `GetOdataFilter`'s tempo-field selection, `DanceQuery.ODataSort`'s rating-sort
dispatch — reads through that one property, so the marker "just works" for all three behaviors at
once rather than needing three separate wire-format fields. `Description`/`description` call out
the scope dance in two places: the existing tempo-range qualifier (`"having for {Dance} tempo
between..."`) now fires for the explicit case too (previously implicit-single-dance only), and a
new trailing sentence (`"Using {Dance} for rating and tempo."`) covers the case where the sort is
Dance Rating or Tempo but no tempo range is set, so the scope choice wouldn't otherwise appear in
the description at all. Since the server's `Description` is what's persisted for saved searches and
used for page titles (see [song-search-service](song-search-service.md)'s `LogSearch`), the client's `SongFilter.ts`
`description` getter reimplements the same two additions independently — they're expected to
produce identical text for the same filter string, but there's no shared code enforcing that
(same caveat as every other client/server description pair in this doc).

On **Advanced Search**, the scope choice is a "Sort and Filter by:" dropdown
(`m4d/ClientApp/src/pages/advanced-search/App.vue`) populated by `scopeDanceOptions`: every
selected top-level item is expanded into real (non-group) dances — a plain dance contributes
itself, a selected **group** contributes all of its members — deduped by id, so a dance reachable
two ways (selected directly _and_ via a group) only appears once. This means the selector renders
whenever two or more scopable dances are reachable this way, which can happen even from a single
top-level selection — e.g. selecting just "Latin" alone still surfaces Cha Cha, Rumba, Bolero, etc.
as scope choices, addressing what otherwise looked like a group being silently ignored. It defaults
to "Overall" (no marker — today's song-level behavior described above).

Picking an option calls `matchScope(itemId, scopeId)` for each top-level item to find which one
_owns_ the chosen scope dance and flags that item before serialization: a plain dance owns the
scope by matching its own id; a group owns it when the chosen id is one of its expanded members, in
which case the group's `DanceQueryItem` is marked with that member recorded as its explicit target
(`LTN*CHA`, not a new top-level item — the actual dance selection is untouched). A `watch` on the
selected dance list clears the choice back to "Overall" whenever it's no longer reachable through
`scopeDanceOptions` (the scoped dance's group was deselected, or fewer than two scopable dances
remain and the selector itself would disappear), so the filter never round-trips a marker pointing
at a dance the query can no longer resolve. The existing "Tempo range for {dance} (BPM):" label
(previously single-dance-only) now reflects the explicit scope choice too — including the
group-plus-target case, where `scopeDanceName` has to fall through past the "exactly one top-level
dance selected" shortcut, since that lone selection is a group with no name of its own to display.
The default option's value is `null`, not `undefined` — matching the existing `sortId`/`sortOptions`
pattern in the same file, since `BFormSelect` doesn't reliably render a default-selected option
bound to `undefined`.

The "Sort By:" dropdown's "Dance Rating" option is similarly disambiguated: a `danceRatingLabel`
computed appends the scope dance's name (`"Dance Rating (Balboa)"`) whenever `scopeDanceName` is
set — implicit single-dance or explicit marker, same as everywhere else on this page — and falls
back to the plain `"Dance Rating"` label otherwise. `computedDefault()` (the "Default: ..." option
at the top of the list) reuses the same label, so the default-sort text stays consistent with the
explicit option below it — it joins with a colon (`"Default: Dance Rating (Balboa)"`) rather than
wrapping in another layer of parens, since `danceRatingLabel` may already be parenthesized.

---

## Building a Filter: The Advanced Search Page

`AdvancedSearchForm` (`m4d/Controllers/SongController.cs`) serves the `advanced-search` Vue page
(`m4d/ClientApp/src/pages/advanced-search/App.vue`) with `danceEnvironment: true, tagEnvironment:
true` so the dance/tag databases are available client-side. This is reached via the main menu
(`/song/advancedsearchform`), not through `SongFilter`'s own routing.

> There is also a legacy `AdvancedSearch` GET action (`SongController.cs`, individual
> `searchString`/`dances`/`tags`/... query parameters) that mutates the ambient `Filter` field-by-field
> and calls `DoAzureSearch()` directly. It predates the Vue form and isn't linked from the current
> UI — the Vue page below builds and submits a complete filter string itself rather than posting
> discrete fields.

### Initialization

On load, `getQueryFilter()` reads the ambient `?filter=` query param (if the page was reached via
"edit this search") and parses it with `SongFilter.buildFilter()`. Each form control is seeded from
a parsed sub-query:

```ts
const filter = getQueryFilter();
const danceQueryInit = new DanceQuery(filter.dances);
const danceQueryItems = ref(danceQueryInit.danceQueryItems);
const danceConnector = ref(danceQueryInit.isExclusive ? "all" : "any");
...
const defaultUser = context.isAuthenticated ? "me" : undefined;
const userLists = ref<UserLists>(listsFromFilter(filter.userFilter, defaultUser));
const activityRows = ref<ActivityRow[]>(
  rowsFromFilter(filter.userFilter, danceQueryInit.danceQueryItems.map((d) => d.id)),
);
...
const purchaseParts = SongFilter.splitPurchase(filter.purchase);
const services = ref(purchaseParts.include ? purchaseParts.include.split("") : []);
```

### Assembly

A `songFilter` computed property rebuilds a fresh `SongFilter` from current form state on every
change (`m4d/ClientApp/src/pages/advanced-search/App.vue`, the `songFilter` computed):

```ts
const songFilter = computed(() => {
  const scopeId = scopeDanceId.value;
  const danceQuery = DanceQuery.fromParts(
    danceQueryItems.value.map((t) => {
      // matchScope finds which top-level item owns scopeId - itself for a plain dance, or
      // the group that expands to include it - and returns the primaryTargetId to record.
      const match = scopeId ? matchScope(t.id, scopeId) : { primary: false };
      return new DanceQueryItem({
        id: t.id,
        threshold: t.threshold,
        tags: t.tags,
        primary: match.primary || undefined,
        primaryTargetId: match.target,
      }).toString();
    }),
    danceConnector.value === "all",
  );
  const filter = new SongFilter();
  filter.action = "advanced";
  filter.searchString = keyWords.value;
  filter.dances = danceQuery.query;
  filter.sortOrder = SongSort.fromParts(
    sortId.value ?? undefined,
    sortDirection.value,
  ).query;
  filter.user = buildUserCell(userLists.value, activityRows.value);
  filter.purchase = SongFilter.joinPurchase(
    services.value,
    excludeServices.value,
  );
  filter.tempoMin = tempoMin.value === 0 ? undefined : tempoMin.value;
  filter.tempoMax = tempoMax.value >= 400 ? undefined : tempoMax.value;
  filter.lengthMin = lengthMin.value === 0 ? undefined : lengthMin.value;
  filter.lengthMax = lengthMax.value >= 400 ? undefined : lengthMax.value;
  filter.tags = excludeDanceTags.value
    ? `^${tagString.value}`
    : tagString.value;
  filter.level = level ? level : undefined;
  return filter;
});
```

Notable details for anyone adding a new advanced-search field:

- **Every field composition goes through the sub-query class's own builder** —
  `DanceQuery.fromParts`, `UserQuery.fromParts` (through `buildUserCell`), `SongSort.fromParts`,
  `SongFilter.joinPurchase` —
  never manual string concatenation of the filter cell itself.
- **Range fields use sentinel-at-default, not the literal value**: `tempoMin`/`tempoMax` only
  populate the filter when they differ from the slider's full range (`0`/`400`); same for
  `lengthMin`/`lengthMax` (`0`/`600`, though the assembly code's upper check is `>= 400`, a
  pre-existing mismatch with the slider's declared `600` max — worth confirming before relying on
  length-max filtering at the top of the range).
- `songFilter.value.description` is rendered live in a `BAlert` above the submit button — this is
  the same `Description` getter documented in the sub-query table, giving the user a plain-English
  preview before they search.
- The **By User** section has two parts, read from and written to the user cell by the pure
  helpers in `advanced-search/userCell.ts`:
  - **Lists**, for one user (`me` for a signed-in user): "Include songs that are" with three
    checkboxes, in my favorites, in neither list, in my blocked list. Every song is in exactly one
    of the three, so the checkboxes say which to keep, and each set maps to zero to two clauses:
    all three is no clause, favorites and neither is `-me|h` (the default), neither alone is
    `-me|l;-me|h` ("something new"), favorites alone `+me|l`, blocked alone `+me|h`, neither and
    blocked `-me|l`. Favorites and blocked without neither can't be written (clauses are ANDed),
    and nor can nothing: the form shows a note and the filter keeps the last choice that can be.
  - **User activity**, rows that read as a sentence, `[Include songs | Exclude songs] [I | User]
    [name] [voted for | voted against | tagged | removed tag | edited]`, with a `DanceSelector`
    (dances and groups) for a vote and a `TagCategorySelector` (one tag) for a tag. A tag row has a
    second `DanceSelector`, "On dances (optional)", which writes the tag argument's scope; empty
    means anywhere on the song. It's a separate field from a vote row's dances and always starts
    empty, so a tag row isn't narrowed by dances chosen for something else. With a dance chosen the
    tag picker offers only the categories a dance can carry, and a musical genre tag makes the row
    say it goes on the song. "Add user
    activity" adds up to four rows; the first one added starts with the dances already chosen in the
    form (the common case is "songs I voted for" those dances), later ones start empty; a user
    without premium sees a "Premium content" note once they have one, which turns into "remove all
    but one to search, or upgrade" past one (the server enforces the limit). The remove button sits
    in the row's top-right corner so it stays put when the row wraps. Anonymous visitors get a
    sign-in link in place of the rows. A legacy vote clause with no argument loads as a row with the
    filter's dances filled in. An incomplete row (no user, a vote row without a dance, a tag row
    without a tag, a musical genre tag on a dance) writes nothing and says what it's missing: a vote clause with no dances would be
    the legacy form, which takes the filter's dances, not "any dance".
  - **Read-only clauses ("Also in this search").** A cell loaded from a link can hold clauses the
    form can't edit. `loadUserCell` puts them in a list under the rows, each as a sentence
    ("Including songs dwgray voted for Salsa") with a remove button. They're written back
    unchanged, so opening a link and searching never changes what it searches for. They are: list
    clauses for a second user (`-charlie|h` next to `+me|l`); a list set that keeps nothing
    (`+me|l;+me|h`, which leaves the checkboxes on everything); a legacy vote clause with no dances
    in the filter to fill in; a tag clause for the song only (`^`, which no control writes) or for a `Music` tag on a dance; and, for
    a signed-out visitor, every activity clause. A note says
    to sign in to change them, and that a clause on "I" needs sign-in to run. Clauses past the
    limits, or unusable (`UserFilter.ignored`), aren't kept, since the server ignores them: a
    warning above the section says how many were removed. See
    [bot-and-abuse-defense](../security/bot-and-abuse-defense.md#limitations) for what a signed-out
    visitor (or a bot) can run from such a link.
  - **Whose:** a signed-in user never types `me`. The lists have a "My lists / Another user's
    lists" dropdown, and each row has "I / User". The name box shows only for another
    user, and the labels follow the choice ("in my favorites", "in charlie's favorites"). Which
    one is shown is read from the user name (`me`, in any case, is me), and switching the lists
    back from me restores the name typed before. Anonymous visitors get just the name box. An
    anonymized name (a filter shown to someone other than its owner) shows as "Anonymous" in a
    box that can't be edited, and the labels say "in Anonymous's favorites". Choosing "I" or "My
    lists" replaces it.
- The `showDiagnostics` query param (`?showDiagnostics=1`) reveals a raw dump of every ref plus
  `songFilter` and `songFilter.query`, useful for debugging a filter that isn't matching what the
  form shows.
- The "Sort and Filter by:" scope-dance selector (`scopeDanceId` ref, rendered once
  `scopeDanceOptions` — selected dances plus the expanded members of any selected group —
  has 2+ entries) is a UI-only choice, not a new filter field — it's applied by flagging the
  owning `DanceQueryItem` (the dance itself, or its containing group) with the `*` marker at
  assembly time, see "Explicit dance scoping" above.

### Submission

```ts
async function onSubmit(): Promise<void> {
  ...
  const query = songFilter.value.encodedQuery;
  window.history.replaceState(null, "", window.location.pathname + `?filter=${query}`);
  window.location.href = `${loc.origin}/song/filtersearch?filter=${query}`;
}
```

`encodedQuery` is `encodeURIComponent(this.query)` — the full wire-format string from above. This
is a hard navigation (`window.location.href`, not an API call): the browser round-trips to
`SongController.FilterSearch`, which re-enters the standard filter-driven search pipeline
documented in [song-search-results](song-search-results.md) (`DoAzureSearch()` → [song-search-service](song-search-service.md) →
`FormatSongList()` → `song-index` Vue page). `FilterSearch` itself only special-cases an explicit
`page` query param (pagination, see [song-search-results](song-search-results.md)'s "Pagination Convention"); otherwise it
re-parses whatever `Filter` the query string already encodes and searches unchanged.

### Shareable links

`onSubmit`'s one-time `replaceState` above used to be the only way the form's own address reflected
its state. The shared `useUrlQuerySync` composable (`m4d/ClientApp/src/composables/`, see
[tempo-list-page](../pages/tempo-list-page.md) "Shareable URLs" for the general mechanism) now makes that continuous: a
`watchEffect` declared at the end of `App.vue`'s `<script setup>` (after `onReset`, so it doesn't
read a ref before it exists) keeps `?filter=` and `?showDiagnostics=` live as
every form field changes, using the raw `songFilter.value.query` rather than `.encodedQuery` — the
composable does its own `URLSearchParams`-based encoding, so passing the already-percent-encoded
`.encodedQuery` through it would double-encode values like `~`.

A **Copy Link to This Search** button (`CopyLinkButton`, next to Submit) copies a link to the
clipboard, but not the form's own (live-synced) address — a `resultsLink` computed override points
it at `` `${origin}/song/filtersearch?filter=${songFilter.value.encodedQuery}` `` instead, since the
results page is the link actually worth sharing; the form's own URL is only useful to someone who
wants to keep editing. The results page itself needs no live sync (its own URL is already the
correct, current link) — `SearchHeader.vue` and `SongLibraryHeader.vue` (the two headers rendered
above `song-index`'s results table) each just place a bare `CopyLinkButton` (default
`window.location.href`) next to their existing "Change"/search controls.

---

## From `SongFilter` to Azure `SearchOptions`

Once the server has a rehydrated `Filter` (via `GetFilterFromContext` → `SongFilter.Create`/parsed
constructor), two independent things are derived from it before the query reaches Azure:

### 1. The OData filter — `SongFilter.GetOdataFilter(DanceMusicCoreService dms)`

```csharp
public virtual string GetOdataFilter(DanceMusicCoreService dms)
{
    var usingSingleDanceTempo = SingleDanceId != null &&
        (TempoMin.HasValue || TempoMax.HasValue || SongSort.Id == SongSort.Tempo);
    var tempoFieldPath = usingSingleDanceTempo
        ? $"dance_{SingleDanceId}/{SongIndex.DanceTempoSubField}"
        : Song.TempoField;
    return BuildOdataFilter(dms, tempoFieldPath);
}
```

`BuildOdataFilter` ANDs together, in order, whichever of these are non-null:

1. A numeric-sort guard (`(field ne null) and (field ne 0)`) when sorting by a numeric field, so
   unset values don't cluster at one end.
2. `DanceQuery.GetODataFilter(dms)` (or `RawDanceQuery`'s passthrough for raw filters) — per-dance
   `dance_{id}/Votes ge|le {threshold}` clauses, ORed within an expanded dance group and combined
   `and`/`or` across selected dances per `IsExclusive`. Each dance's own `TagQuery` (from
   `DanceQueryItem.TagQuery`) is folded in here via `TagQuery.GetODataFilterForDanceField`.
3. `UserQuery.ODataFilter` — `Users/any(t: t eq '{user}|{modifier}')`-shaped clauses (`null` for
   identity queries, which are resolved to a concrete user elsewhere — see [song-search-service](song-search-service.md)).
4. Tempo range, using the single-dance-tempo field path from above when applicable so a per-dance
   tempo override (rather than the song's base tempo) is what gets range-checked.
5. Length range (`Song.LengthField`).
6. `ODataPurchase` — service-availability clauses built from `Purchase`'s include/exclude split.
7. `TagQuery.GetODataFilter(dms)` — song-level tag clauses, with tag-ring expansion
   (`dms.GetTagRings`) so a tag search also matches its synonyms/related tags.
8. A comments-only guard (`Comments/any()`) when `SortOrder` is the comments sort.

`DanceMusicCoreService` is threaded through for tag-ring expansion and dance-tag OData generation —
it's why `GetOdataFilter` takes a service reference rather than being a pure function of the filter
alone.

### 2. Sort, paging, and query mode — `SongIndex.AzureParmsFromFilter(SongFilter filter, int?

pageSize)`

```csharp
public SearchOptions AzureParmsFromFilter(SongFilter filter, int? pageSize = null)
{
    pageSize ??= 25;
    if (filter.IsRaw)
    {
        return new RawSearch(filter).GetAzureSearchParams(pageSize);
    }
    var order = filter.ODataSort;
    var odataFilter = filter.GetOdataFilter(DanceMusicService);
    var useLucene = filter.KeywordQuery.IsLucene;
    var ret = new SearchOptions
    {
        QueryType = useLucene ? SearchQueryType.Full : SearchQueryType.Simple,
        SearchMode = useLucene ? SearchMode.All : SearchMode.Any,
        Filter = odataFilter,
        IncludeTotalCount = true,
        Size = pageSize,
        Skip = ((filter.Page ?? 1) - 1) * pageSize,
    };
    ret.OrderBy.AddRange(order);
    return ret;
}
```

`filter.ODataSort` (on `SongFilter`) has its own small dispatch: a dance-vote sort with a single
selected dance sorts by that dance's tempo sub-field instead of the base `Tempo` field when the sort
id is `Tempo`; a `Dances` sort defers to `DanceQuery.ODataSort`/`RawDanceQuery.ODataSort` (per-dance
`Votes` field, or the aggregate `dance_ALL/Votes` when multiple/no dance is selected); a `Comments`
sort maps to `Modified` (there's no dedicated comment-timestamp field); everything else uses
`SongSort.OData` directly.

This is also the point where raw filters diverge completely — `RawSearch.GetAzureSearchParams` uses
the filter's `Dances` cell as a literal OData string and skips `BuildOdataFilter` entirely, since a
raw query's "filter" _is_ already Azure OData syntax by construction.

### 3. Handoff to `SongSearch`

`AzureParmsFromFilter`'s output (`SearchOptions`) plus `filter.SearchString` and `filter.CruftFilter`
are what `SongIndex.Search()` passes to `DoSearch()` → `Client.SearchAsync<SearchDocument>(...)` —
the actual Azure REST call. This is normally reached through `SongSearch.Search()`, which wraps it
with premium gating, user-query anonymization, and search logging before calling it — see
[song-search-service](song-search-service.md) for that full sequence, including the `PredicateSearch`/`FilteredSearchService` in-memory
fallback used when the query includes vote scoping that Azure can't filter on directly.

---

## Results Rendering

Once `SongSearch.Search()` returns a `SearchResults`, `SongController.FormatSongList()` converts it
to a `SongListModel` and renders the `song-index` Vue page — this is the part [song-search-results](song-search-results.md)
already documents in full (`SongHistory` anonymization, `SongFilterSparse`, `SearchRequestDiagnostics`
for the `SiteAdminRole`, pagination via `SongFooter`). One filter-specific detail worth calling out here:
`SongFilterSparse` (`m4dModels/SongFilter.cs`, top of file) is a flat DTO with the same field names
as `SongFilter` (`AutoMapper`-mapped both directions via `SongFilterProfile`) — it's what actually
serializes into the page's JSON model for the client `song-index` page to read back into a
`SongFilter.ts` instance (via `TypedJSON.parse`) and use for follow-up requests (sort-order links,
pagination, "search within these results"), without re-exposing any server-only computed properties.

---

## CustomSearchController: Canned Raw Filters

`CustomSearchController` (`m4d/Controllers/CustomSearchController.cs`) serves the Holiday,
Halloween, and Broadway "seasonal music" pages (`/customsearch?name=holiday|halloween|broadway`,
optionally `&dance={danceName}&page={n}`) — canned SEO landing pages, not user-driven search. It's
a second, independent producer of `SongFilter` and a second, independent consumer of `SongSearch`,
parallel to (but not routed through) the Advanced Search / `SongController` pipeline documented
above. For the page itself (model, dance chooser, embedded playlist), see
[content-pages](../pages/content-pages.md#custom-searches-custom-search).

### Building the filter

```csharp
Filter = Database.SearchService.GetSongFilter().CreateCustomSearchFilter(name, dance, page);
```

`SongFilter.CreateCustomSearchFilter` (`m4dModels/SongFilter.cs`) builds a **raw** filter from the
search's `CustomSearch` definition (`m4dModels/CustomSearch.cs`): `ODataFilter` = the definition's
`ODataFilterFor(dance)`, generated from its tag set (`OtherTags`/`GenreTags` clauses; these tag
names are literal, not resolved through `dms.GetTagRings`), plus `DanceTags/any(...)` for a dance.
`SortFields` is `dance_{id}/Votes desc` (`dance_ALL` with no dance), and `Flags` is `"singleDance"`
for a dance, which lets `RawDanceQuery.SingleDance` (see "Raw filters" above) recognize the
dance-scoped variant for display. The resulting `SongFilter` has `Action = "customsearch"`, which is
why `IsRaw` is true for it (`SongFilter.IsRaw` explicitly checks for the `customsearch` action, not
just `azure+raw*`). `IsCustomSearchName` and `IsCustomSearchDance` let the controller reject an
unknown name or dance with a 404 before the builder would throw.

### Search execution

The page isn't sorted by the filter's sort. It's ranked by how many users tagged each song, then by
votes, which Azure can't sort on, so the controller calls `RankedSearchService.CustomSearch` rather
than `SongSearch`. See [custom-search-ranking](custom-search-ranking.md). The filter still
round-trips to the client for paging links and display. The bot-filter check
(`SpiderManager.CheckAnySpiders`, guarded by `!Filter.IsEmptyBot`) and the
`IsSearchAvailable()`/`InvalidOperationException`/`RedirectException` handling are
**reimplemented locally** in `CustomSearchController.Index` rather than reused from
`SongController.DoAzureSearch()`; the two controllers share only the helpers
(`IsSearchAvailable`, `IsSearchServiceError`, `HandleSearchServiceError`) on `ContentController`.
Keep this in mind if `DoAzureSearch`'s error handling changes: the same fix likely needs to land
here too.

### Rendering

Results render through a **separate** model and Vue page, not `song-index`:

- `CustomSearchModel` (`m4d/ViewModels/SongListModel.cs`) extends `SongListModel` with `Name`,
  `Description` (the definition's quoted tag values, e.g. `"Holiday" or "Christmas"`), `Dance`, and
  `PlayListId`.
- `Filter` still round-trips through the same `SongFilterSparse`/`AutoMapper` mapping described
  under "Results Rendering" above (`Mapper.Map<SongFilterSparse>(Filter)`), so the client-side
  `SongFilter.ts` reconstruction and pagination links work identically to the main search pipeline.
- `PlayListId` is looked up separately (`Database.PlayLists` by `CustomSearch.PlaylistName`/`PlayListType.SpotifyFromSearch`)
  and rendered by a `SpotifyPlayer` embed on the `custom-search` Vue page
  (`m4d/ClientApp/src/pages/custom-search/App.vue`) when present — see [playlist-management](../music-services/playlist-management.md) for
  how those per-dance seasonal playlists get created and kept in sync.
- The `custom-search` page itself (title/breadcrumbs, a dance-scoped vs. all-dances blurb,
  `CustomSearchDanceChooser` for switching dances, `CustomSearchHelp` for the zero-result case) has
  its own layout distinct from `song-index`'s `SongLibraryHeader`/`SearchHeader` split, but reuses
  the same `SongTable`/`SongFooter`/`AdminFooter` components.

### Other entry points

- `SongController.HolidayMusic(occassion, dance, page)` is a permanent redirect
  (`RedirectToActionPermanent("Index", "CustomSearch", ...)`) — the route this doc's
  `song-search-results.md` companion lists as "not actually handled here." It exists for backward
  compatibility with old `/song/holidaymusic` links.
- `SiteMapInfo.cs` lists the three canned URLs (`customsearch?name=holiday|halloween|broadway`) as
  crawlable sitemap entries — these are meant to be indexed, unlike most filter-driven search URLs.
- `PlayListController`'s bulk-create flow (`BulkCreateHoliday`) calls the same
  `CreateCustomSearchFilter(occassion, ds.DanceName)` for the `Search` it stores on each per-dance
  seasonal Spotify playlist, named with `CustomSearch.PlaylistName`. The monthly refresh doesn't
  read that stored `Search` for a seasonal playlist: it recognizes the name and takes the page's
  ranking. See [custom-search-ranking](custom-search-ranking.md#consumers).

---

## Related Code

| File                                                               | Purpose                                                                                                                                                   |
| ------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `m4dModels/SongFilter.cs`                                          | `SongFilter`, `SongFilterSparse`, `SongFilterProfile`, wire-format parse/serialize, `GetOdataFilter`/`BuildOdataFilter`, `Description`/`ShortDescription` |
| `m4d/ClientApp/src/models/SongFilter.ts`                           | Client mirror: parse/serialize, `description`, `url`, `isSimple`/`isDefault`                                                                              |
| `m4dModels/DanceQuery.cs`, `DanceQueryItem.cs` / `.ts` equivalents | Dance selection sub-query and OData generation                                                                                                            |
| `m4dModels/RawDanceQuery.cs` / `RawDanceQuery.ts`                  | Best-effort dance view over a raw OData filter                                                                                                            |
| `m4dModels/TagQuery.cs` / `TagQuery.ts`                            | Tag include/exclude sub-query, OData per tag class (tag vocabulary and rings: [tag-system](../songs/tag-system.md))                                                                                                        |
| `m4dModels/UserFilter.cs` / `UserFilter.ts`                        | The user cell: its clauses, limits, description, and (server) the planner                                                                                 |
| `m4dModels/UserQuery.cs` / `UserQuery.ts`                          | One user clause: parse, escape the argument, OData on `Users`, its phrase in a description                                                               |
| `m4d/ClientApp/src/pages/advanced-search/userCell.ts`              | Advanced Search's lists and activity rows, to and from the user cell                                                                                      |
| `m4dModels/KeywordQuery.cs` / `KeywordQuery.ts`                    | Free-text/Lucene search sub-query                                                                                                                         |
| `m4dModels/SongSort.cs` / `SongSort.ts`                            | Sort field + direction sub-query                                                                                                                          |
| `m4dModels/RawSearch.cs`                                           | Raw-filter form model, `GetAzureSearchParams`                                                                                                             |
| `m4dModels/SearchServiceInfo.cs`                                   | `ISearchServiceManager.GetSongFilter` — picks `SongFilter` vs `SongFilterNext` by index schema version                                                    |
| `m4dModels/SongIndex.cs`                                           | `AzureParmsFromFilter`, `AddCruftInfo`, `DoSearch`, `Search`                                                                                              |
| `m4d/ClientApp/src/pages/advanced-search/App.vue`                  | Advanced Search form: builds a `SongFilter` from UI state, submits via hard navigation to `FilterSearch`, keeps `?filter=` live via `useUrlQuerySync`     |
| `m4d/ClientApp/src/composables/useUrlQuerySync.ts`                 | Shared live-URL-sync composable — see [tempo-list-page](../pages/tempo-list-page.md) "Shareable URLs" and this doc's "Shareable links" above                                         |
| `m4d/ClientApp/src/components/CopyLinkButton.vue`                  | Shared "Copy Link" button, used by the form (with a results-link `url` override) and `SearchHeader.vue`/`SongLibraryHeader.vue`                           |
| `m4d/Controllers/SongController.cs`                                | `AdvancedSearchForm`, `FilterSearch`, legacy `AdvancedSearch`, `HolidayMusic` redirect; see [song-search-results](song-search-results.md) for the rest of the action surface    |
| `m4d/Services/SongSearch.cs`                                       | Orchestration layer consuming the built `SearchOptions` — see [song-search-service](song-search-service.md)                                                                     |
| `m4d/Controllers/CustomSearchController.cs`                        | Holiday/Halloween/Broadway canned pages: builds the raw filter, ranks through `RankedSearchService`, renders `custom-search`                        |
| `m4d/ViewModels/SongListModel.cs`                                  | `CustomSearchModel` (`SongListModel` + `Name`/`Description`/`Dance`/`PlayListId`)                                                                         |
| `m4d/ClientApp/src/pages/custom-search/App.vue`                    | Vue page for canned seasonal search results, distinct from `song-index`                                                                                   |
| `m4d/Controllers/PlayListController.cs`                            | Bulk-create flow reuses `CreateCustomSearchFilter`; seasonal playlists refresh from the page's ranking — see [custom-search-ranking](custom-search-ranking.md)                    |

## History

- 2026-12-15: the user cell became a list of clauses with the `t` and `r` modifiers and arguments
  (PR C of the user activity search work), and Advanced Search's By User section split into lists
  and activity rows, with matching server and client descriptions (PR D). Replaced the plan
  `plans/user-activity-search.md`.
- 2026-12-16: the form keeps clauses it can't edit as read-only "Also in this search" items; vote
  rows need a dance; the client and server descriptions now match on user names, unknown dances
  and the trivial form, and `r` reads "took the tag ... off" (code review of PR D).
- 2026-12-30: a tag argument can say which dances the tag is on. It's an optional third part of the
  argument, so there was no version bump and nothing to backfill: the history already records the
  dance each tag was added to, and the index has per-dance tag fields. Set aside: `Value:Category@CHA`
  (tag values may contain `@`), new modifier letters (still need somewhere to name the dance), and
  filtering by user on the dance query's tags (a second place to filter by user, outside the
  sign-in, premium and limit rules). Replaced the plan `plans/dance-scoped-tag-clauses.md`.
- 2026-12-31: the server keeps strings from newer versions, and no longer uses `~` as a stand-in for
  an escaped hyphen, which turned a typed `~` into `-` (Phase 0 of
  [search-builder](../plans/search-builder.md)).
- 2027-01-01: fixes found while building Phase 1 of [search-builder](../plans/search-builder.md). A
  dance's vote threshold stops at the biggest `int`, because a larger number in a link caused a
  server error. The `Closest` sort, and one the site doesn't know, are now the default sort; they went
  by dance rating even with text to match. The server's descriptions of the `Edited` and `Dances`
  sorts give the right direction. The client reads dance ids in either case and numbers as the server
  does.
- 2027-01-01: shared test cases for v2 filters, and the seven differences between the server and the
  client that a comparison of made-up searches found (Phase 1b of
  [search-builder](../plans/search-builder.md#phase-1b-the-same-answers-for-v2-on-both-sides)).
