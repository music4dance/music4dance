# Dance-scoped tag clauses in the user cell

**Type:** Plan
**Status:** Proposed
**Last verified:** 2026-12-30
**Code:** `m4dModels/UserFilter.cs`, `m4dModels/UserQuery.cs`, `m4dModels/UserActivity.cs`,
`m4d/ClientApp/src/models/UserQuery.ts`, `m4d/ClientApp/src/pages/advanced-search/`

Let a tag row in Advanced Search's User activity say which dance the tag is on: "songs I tagged
Flop **for Cha Cha**".

## Summary

- **SongFilter:** fits without a version bump. The dance goes inside the tag clause's argument.
- **Data:** nothing to backfill. The history already records which dance each tag was added to, and
  the index already has per-dance tag fields.
- **UX:** one optional dance picker on a tag row, the same control a vote row uses. Someone who
  ignores it sees today's behavior.
- **Cost:** one feature PR. Most of the work is keeping the server and client parsing and
  descriptions in step.

## Today

A `t` or `r` clause takes one tag, and where it looks depends only on the tag's category
(`UserTagActivity.Holds`):

| Category | Looks at |
| --- | --- |
| `Music` | the song |
| `Style` | any of the song's dances |
| `Tempo`, `Other` | the song or any of its dances |

So a song tagged `Flop` under Foxtrot matches "I tagged Flop", even in a search for Cha Cha. The
dances chosen at the top of the page narrow which songs are searched, not where the tag was put.

The dance details on that page already filter on a dance's tags, but by anyone's, not one user's.

## Wire format

Add an optional third part to the tag argument: the dances, comma-separated, as a vote clause
writes them.

```text
tag argument = Value:Category [ ":" scope ]
scope        = dance ids, comma-separated | "^"

+me|t:Flop:Other             anywhere on the song (unchanged)
+me|t:Flop:Other:CHA         on Cha Cha
+me|t:Flop:Other:CHA,RMB     on Cha Cha or Rumba
+me|t:Flop:Other:LTN         on any Latin dance (groups expand, as for votes)
+me|t:Flop:Other:^           on the song itself
```

- Tag values and categories can't contain `:`, so the third part is unambiguous.
- A scope needs an explicit category. `Flop:CHA` still reads as tag `Flop` in category `CHA`.
- `^` means "song only", as it does in the song tag cell.
- Dance ids contain no `-`, `;` or `\`, so no new escaping.
- Every existing filter, saved search and bookmark means what it meant before.

**Older code** reads a three-part argument as an invalid tag and ignores the clause, with the
"couldn't be used" note on Advanced Search. That widens the search. It only happens during a
deploy or after a rollback.

## UX

A tag row gains one control, under the tag:

```text
[Include songs v] [I v] [tagged v]                         x
  [ Flop x ]   [Choose a Tag v]
  On dances (optional):  [ Cha Cha x ]  [Choose Dances v]
```

- Empty means anywhere on the song, which is today's behavior. A new row starts empty, even when
  the form has dances chosen. Vote rows start with the form's dances, but a tag is more often on
  the song than on a dance, so copying them would quietly hide matches.
- With a dance chosen, the tag picker offers only the categories a dance can carry (`Style`,
  `Tempo`, `Other`). A `Music` tag already chosen makes the row report "Musical genre tags go on
  the song, not a dance", through `rowProblem`.
- "Song only" (`^`) gets no control in the first version. It's in the wire format so that adding
  one later changes no parsing. A loaded `^` clause shows read-only under "Also in this search".
- Row count, the premium rule and the sign-in rule don't change.

The description becomes "including songs I tagged Flop for Cha Cha or Rumba" ("on the song itself"
for `^`).

How much this complicates the page: one optional control on two of the five row types. The thing
to explain is that a tag can be on the song or on one of its dances, which the song page already
shows. The help page needs a sentence and probably a new screenshot.

## Server changes

| Piece | Change |
| --- | --- |
| `UserFilter.ValidTag` | Accept the third part. Return tag and scope separately |
| `UserQuery` | `ArgumentTag` and `ArgumentDances` for tag clauses; `Phrase` words the scope |
| `UserTagActivity` | `Holds(tag, scope)` and `Removed(tag, scope)`. Levels are already kept per dance |
| `UserFilter.ClauseKey` | **Include the scope**, or two different searches share a cached list |
| `UserFilter.TagPushDown` | With dances, `dance_{id}/{Category}Tags` for each, joined with `or`; with `^`, only the song's field. Narrower than today's, so cheaper |

Meaning with a scope:

- `t`: the user holds the tag on at least one of the chosen dances.
- `r`: the user removed it from at least one of them and holds it on none of them.
- A category the scope can't hold (`Music` with a dance, `Style` with `^`) matches nothing.

## Client changes

- `UserQuery.ts`: split the scope off before `Tag.fromString`, which would otherwise read the third
  part as a count. `UserFilter.validTag` mirrors the server.
- `userCell.ts`: a tag row fills `dances` from the scope and writes it back; `rowProblem` covers
  the `Music` case.
- `advanced-search/App.vue`: show `DanceSelector` on tag rows, and narrow the tag picker's context
  when a dance is chosen.
- Descriptions: add cases to `user-filter-descriptions.json`, which both test suites read.

## Testing

- Parse and round-trip, both sides, including a two-part argument that must not change.
- Predicate: the same user and tag on two dances and on the song.
- Push-down OData for each category and scope; distinct cache keys.
- One Playwright case: tag a song under a dance, find it with that dance, not with another.

## Alternatives considered

- **`Value:Category@CHA`.** Older code would keep the clause and match nothing for an include,
  which fails closed. Rejected because tag values may contain `@`, and because the colon form
  reads like the rest of the argument.
- **New modifier letters for dance tags.** Still needs somewhere to name the dance.
- **Put the user on the dance query's tags** (the `DanceQueryItem` tag list). It would read well
  next to the dance, but it's a second place to filter by user, outside the sign-in, premium and
  limit rules on the user cell.
- **A new filter cell.** Needs a version bump.

## Open questions

- Is several dances per row (matching any) wanted, or is one enough? Several costs little, since
  vote rows already do it.
- Should a new tag row start with the form's dances, like a vote row?
- Is "song only" worth a control?

## Related

- [song-filter](../search/song-filter.md#the-user-cell): the user cell
- [song-search-service](../search/song-search-service.md): the predicate and push-down
- [tag-system](../songs/tag-system.md): tags on songs and dances
