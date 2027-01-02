# Search Builder: AND, OR, NOT and Groups in Advanced Search

**Type:** Plan
**Status:** Partially implemented (Phases 0 and 1; [Phase 1b](#phase-1b-the-same-answers-for-v2-on-both-sides) is next)
**Last verified:** 2027-01-01 (the format, the v2 conversion and the model, against the Phase 1 code); 2026-12-31 (other code references and usage numbers; the Azure Search behavior was tried on the test index, with the results in [Phase 0](#phase-0-groundwork))
**Code:** `m4dModels/Query/`, `m4d/ClientApp/src/models/Query/`, `m4dModels/SongFilter.cs`, `m4d/ClientApp/src/models/SongFilter.ts`, `m4d/ClientApp/src/pages/advanced-search/App.vue`, `m4d/Services/SongSearch.cs`, `m4dModels/SongIndex.cs`, `m4dModels.Sandbox/SongIndexLocal.cs`

Advanced Search has two problems. The form shows ten sections to everyone, and every section is
ANDed with the others, so a search can't say "or" across sections, "not" for most things, or
group anything.

This plan replaces the form with a **builder made of rows and groups**, and adds a **new version
(v3) of the SongFilter string** that can hold what the builder makes. The current v2 string stays
the only spelling for every search it can already express, so existing links, saved searches and
playlists don't change.

- [What's wrong today](#whats-wrong-today)
- [UX: options and recommendation](#ux-options-and-recommendation)
- [UX: the builder in detail](#ux-the-builder-in-detail)
- [Format: options and recommendation](#format-options-and-recommendation)
- [Format: v3 in detail](#format-v3-in-detail)
- [What a search means](#what-a-search-means)
- [Engine](#engine)
- [Everything that reads a filter](#everything-that-reads-a-filter)
- [Rollout](#rollout)
- [Phases](#phases)
- [Risks](#risks)
- [Decisions](#decisions)

## What's wrong today

### Searches that can't be made

| Search | Why not |
| --- | --- |
| Slow Waltz at 84–90 **or** Slow Foxtrot at 112–120 | One tempo range for the whole search |
| Tagged Pop **or** Rock | Every tag is ANDed |
| Danced as Salsa but **not** as Mambo | Dances have vote thresholds, but no "not" |
| In my favorites **or** with 5+ votes | Sections are always ANDed |
| "moon river", but **not** by one artist | Text can't be excluded except by typing Lucene syntax |
| Anything with a group | There are no groups |

Raw Search can do most of these, but it's an admin tool that takes OData.

### What people use

From the 2026-11-23 backup, counting the different searches made by signed-in users:

| Kind | Share | | Kinds in one search | Share |
| --- | --- | --- | --- | --- |
| Words | 58% | | 1 | 50% |
| Dance | 42% | | 2 | 31% |
| Chosen sort order | 36% | | 3 | 15% |
| Tempo | 21% | | 4 or 5 | 3% |
| Available on | 20% | | | |
| Tags | 16% | | | |
| By user | 7% | | | |
| Bonus content | 6% | | | |
| Length | 2% | | | |

About four in five searches use one or two kinds of condition, and 97% use three or fewer. **The
common case is small, so the builder has to make a two-row search at least as quick as it is now.**
Grouping is for the few searches that need it and has to stay out of the way of the rest.

Treat the numbers as a direction. A few heavy users make a large share of these searches, and
people can't use what the form doesn't offer, so they say nothing about demand for "or".
Anonymous searches are left out because crawlers dominate them.

## UX: options and recommendation

| | A. Tidy the form | **B. Rows and groups** | C. Typed query | D. Three buckets |
| --- | --- | --- | --- | --- |
| Idea | Fold each section to one line with its value | Add a row per condition; group rows as all, any or none | One text box: `dance:salsa (tag:pop or tag:rock)` | "Must have", "At least one", "Must not" |
| Clutter | Better | Best: only what you added | Best | Better |
| AND / OR / NOT | No change | All, anywhere | All, anywhere | One OR set only |
| Groups | No | Yes | Yes | No |
| Learning it | Nothing new | Small: reads like a sentence | Hard to discover | Easiest |
| Phone | Good | Good | Poor | Fair: three columns become a long page |
| Size | S | L | M, plus its own help and error messages | M |

**Recommendation: B.** It's the only option that solves both problems for people who don't write
queries. It also borrows the best part of A (nothing is shown until it's wanted) and of D (plain
words, not operators). C can be added later as another way into the same search, because all of
these would produce the same query tree. A much smaller version of today's form could also stay
beside B; see [Phase 5](#phase-5-choose-what-stays).

### Three choices inside B

**Groups say all, any or none; there's no AND/OR choice on each row.** The original idea was an
action per row. With an operator per row, `Salsa AND Pop OR Rock` depends on precedence rules most
people don't know. When the whole group shares one word, there's only one way to read it. The word
still appears between the rows ("and", "or"), and clicking it flips the whole group.

**Each row does have its own action: its verb.** "danced as / not danced as", "tagged / not
tagged", "in / not in my favorites". That's where NOT lives for a single row, so it reads as
English. NOT for several rows together is a "none of these" group.

**Values inside one row are alternatives.** "tagged Pop or Rock" is one row, not a group of two.
That covers most uses of "or" without any grouping.

## UX: the builder in detail

### Desktop

```
Songs that match [ all v ] of these

      +--------------------------------------------------------------------+
      | [ Any v ] of these                                               : |
      |      +-----------------------------------------------------------+ |
      |      | danced as v  (Slow Waltz x)  + or another dance          : | |
      |      |   at [ 84 ] to [ 90 ] BPM, with at least [ 1 ] vote       | |
      |      +-----------------------------------------------------------+ |
      |  or  | danced as v  (Slow Foxtrot x)  + or another dance        : | |
      |      |   at [ 112 ] to [ 120 ] BPM, with at least [ 1 ] vote     | |
      |      +-----------------------------------------------------------+ |
      |  Add to this group v                                               |
      +--------------------------------------------------------------------+
 and  | not tagged v  (Holiday x)  + or another tag                      : |
      +--------------------------------------------------------------------+

      + Dance  + Words  + Tag  + Tempo  + Length  + Available on
      + My lists  + Someone's activity  + Group

 Sort by [ Dance rating v ]   [x] Hide songs I've blocked

 Bonus content (premium)
 Searches leave these songs out. Check a box to add them.
 [ ] Not found in any publisher catalog   [ ] Not categorized by dance
 [ ] Not confirmed by a dancer

 Songs matching any of (danced as Slow Waltz at 84 to 90 BPM; danced as Slow Foxtrot
 at 112 to 120 BPM), not tagged Holiday, hiding the ones I've blocked.

 [ Search ]  [ Copy link ]  [ Undo ]  [ Reset ]
```

### Phone

```
Songs that match [ all v ] of these
+--------------------------------+
| danced as v                  : |
| (Salsa x)  (Cha Cha x)         |
| + or another dance             |
| tempo, votes, tags             |
+--------------------------------+
 and
+--------------------------------+
| not tagged v                 : |
| (Holiday x)                    |
+--------------------------------+
 + Dance  + Words  + Tag  ...

 Songs danced as Salsa or Cha Cha,
 not tagged Holiday.
 [            Search            ]
```

Groups keep their border on a phone but don't indent, and the joining word moves above the row.

### Row kinds

| Row | Actions | Values | Extras |
| --- | --- | --- | --- |
| Dance | danced as, not danced as | Dances and dance groups | Tempo range, minimum votes, style and other tags *for that dance* |
| Words | matches, doesn't match | Text | Any of the words, all of the words, or only in title / artist / album |
| Tag | tagged, not tagged | Tags | On the song itself only |
| Tempo | is, is not | Range | |
| Length | is, is not | Range | |
| Available on | available on, not available on | Services | |
| My lists | in, not in | Favorites, blocked | |
| Someone's activity | songs / not songs | "I" or a user, plus voted for, voted against, tagged, removed tag, edited | Which dances, for a vote. Which tag, and where it is: anywhere, on the song itself, or for chosen dances |

A tempo inside a Dance row is that dance's tempo, which is what makes "each dance at its own
tempo" work. It also replaces the `*` scope marker
([song-filter](../search/song-filter.md#explicit-dance-scoping--marker-for-rating-sort-tempo-sort-and-tempo-filter))
for anything built here.

The activity row has to do everything the form's
[By User section](../search/song-filter.md#assembly) does, including limiting a tag to dances
("songs I tagged Flop for Cha Cha or Rumba", #539). It also gets a control for a tag on the song
itself, which the form can only show read-only. Three of the form's rules carry over:

- Changing the action clears its dances, so dances picked for a vote never narrow a tag.
- The dances for a tag start empty, meaning anywhere on the song.
- Once a dance is chosen, the tag picker offers only the kinds of tag a dance can have. A musical
  genre tag on a dance is flagged on the row, because nothing can match it.

A Dance row has no "tagged by" option, for the reason #539 gives: a second place to filter by user
would sit outside the sign-in, premium and limit rules.

### Behavior

- **Starting point:** an empty Dance row and an empty Words row, the two most used kinds.
- **Incomplete rows are ignored**, with a short note on the row ("Choose a dance. Until then this
  row is ignored."). Search never fails because of a half-finished row.
- **The sentence is always visible** and is the same text the results page shows, so people can
  check what they built.
- **Conditions the builder can't edit are locked rows:** a sentence and a remove button, kept as
  they are when the search is submitted. This is what "Also in this search" does on the form, so
  opening a link and searching never changes the search. They are another user's favorites or
  blocked list, a genre tag on a dance, a tag for a dance the site doesn't know, and every activity
  row for someone signed out.
- **Row menu (⋮):** duplicate, put in a new group, move out of this group, move up, move down,
  remove. No drag and drop at first: the menu works with a keyboard and on a phone. Dragging can
  come later as an extra.
- **Undo** covers every change, including Reset. The history is a stack of filter strings.
- **Limits:** the page offers two levels of groups inside the main list, and 40 conditions.
  That's enough for every example collected for this plan.
- **Outside the rows:** sort order, "Hide songs I've blocked" (on by default when signed in) and the
  three [bonus content](#bonus-content-and-the-songs-every-search-leaves-out) boxes apply to the
  whole search, so they can't be inside a group.
- **Words stay simple:** the row offers any of the words, all of the words, or all of them in one
  field. The format can mix them freely ([below](#any-or-all-in-which-fields)), so a link can hold
  "any of the words, in the title". The row then lists that mix as one more choice, so nothing is
  lost. Offering every mix is a change to this one row.
- **Signed out:** "My lists" and "I" stay visible and ask the user to sign in, keeping the search
  they've built.
- **Edit search** on a results page opens the builder with that search, whichever format it's in.

### Bonus content, and the songs every search leaves out

By default the site leaves three kinds of song out of every search (`CruftFilter`, applied by
`SongIndex.AddCruftInfo`). The three bonus content boxes are that filter's switches: each one adds
one kind back, and any of them needs premium.

| Left out by default | Rule in the index | Box | Bit |
| --- | --- | --- | --- |
| Songs not found in any catalog | `Purchase/any()` | Not found in any publisher catalog | 1 |
| Songs with no dance | `DanceTags/any()` | Not categorized by dance | 2 |
| Songs whose only dance votes come from imported playlists ([unconfirmed votes](../songs/unconfirmed-dance-votes.md)) | `dance_ALL/Votes ne null` | Not confirmed by a dancer | 4 |

**None of this changes.** The boxes keep their wording and stay separate, and the bits go in the same
`level` part of the filter string. The rules are added in front of whatever the rows say, so no row,
group or "none" can bring a hidden song back. In the test index they leave 41,715 of 103,623 songs.

- Keeping the boxes separate matches how they're used: 372 signed-in searches use bonus content, and
  84 of them (23%) pick some kinds but not all. (Another 239 have the first two, which was everything
  until the third box was added.)
- The builder says what the boxes are for, which today's form doesn't: "Searches leave these songs
  out. Check a box to add them."
- "Not confirmed by a dancer" also changes Dance rows, as it does now: "danced as Salsa" then counts
  unconfirmed Salsa votes too, and "not danced as Salsa" is the exact opposite of that.

### Accessibility

- Each group is `role="group"`, labeled with its position and rule ("Group 1, any of these").
- The joining word is a button named for its effect: "Change every *or* in this group to *and*".
- After adding a row, focus goes to its first control. After removing one, it goes to the next
  row, or to the add buttons.
- The sentence is an `aria-live="polite"` region, updated after a short pause in typing.
- Color only repeats what the verb already says.

### Components

A page at `m4d/ClientApp/src/pages/search-builder/`, served by a new `/song/advancedsearchbuilder`
action. It has its own address because both forms will be live for months ([Rollout](#rollout)). The
`robots.txt` rule for `/song/advanced` already covers it.

- `App.vue`: `PageFrame`, options outside the rows, sentence, buttons, undo.
- `QueryGroup.vue`: a mode, its children and an add menu; it renders itself for nested groups.
- `QueryRow.vue`: verb, menu and note, with a slot for one editor per kind.
- Editors reuse [DanceChooser](../../m4d/ClientApp/src/components/DanceChooser.vue),
  [TagSelector](../../m4d/ClientApp/src/components/TagSelector.vue) and
  [TagCategorySelector](../../m4d/ClientApp/src/components/TagCategorySelector.vue).

The builder edits its own row state, not the query tree, because a row can be half finished. The
tree is a `computed()` over the rows.

## Format: options and recommendation

| | A. Parallel format, like Raw | **B. SongFilter v3** | C. A separate parameter | D. Stored on the server |
| --- | --- | --- | --- | --- |
| Idea | A new action whose cells mean something else | A new version prefix; one `Where` part holds the tree | `?q=…` and a new class beside SongFilter | Short id pointing at a saved query |
| Existing links | Unchanged | Unchanged | Unchanged | Unchanged |
| Code that takes a filter | Needs a third branch wherever it checks `IsRaw` | Asks the filter a question; the filter knows its format | Every action, link and saved search carries two things | Same as B, plus a lookup |
| Sharing and saving | Works | Works | Saved searches need a second column | Links depend on a database row |
| Main cost | Permanent branching | One careful change to `SongFilter` | Widest change | New storage, cleanup and abuse limits |

**Recommendation: B.** Raw is the warning about A: `IsRaw` is already checked on about 30 lines
across server and client, because Raw reuses the same cells with different meanings. A third
meaning would add to every one. In B, a v3 filter is an ordinary `SongFilter` whose conditions
come from a tree.

**One rule keeps this safe: v2 stays the canonical spelling of anything v2 can say.** The builder
writes v3 only when it has to. So:

- A search has one spelling, and saved-search identity (a hash of the query string) keeps working.
- Links and playlists that already exist are never rewritten.
- Rolling back only affects searches that weren't possible before.

### How the tree is written

| Encoding | Verdict |
| --- | --- |
| **Readable functions:** `all(dance:SLS,!tag:Holiday:Other)` | **Recommended.** Short, visible in logs and address bars, easy to test |
| JSON | Two to three times longer once it's URL-encoded |
| Base64 or compressed | Ruled out: saved-search identity ignores case, so two different searches could collide |
| OData | Ruled out: exposes the index schema in public links and lets anyone send arbitrary filters |

> "v3" here is a **filter** version. `SongFilterNext` and `ISearchServiceManager.NextVersion` are
> about the **index schema** version and aren't related.

## Format: v3 in detail

```
filter    = "v3-" action "-" sort "-" level "-" flags "-" page "-" where
where     = group                                the rest of the string, hyphens included
group     = ("all" | "any" | "none") "(" [ node *( "," node ) ] ")"
node      = group | condition
condition = [ "!" ] kind *( "." option ) ":" value *( ";" value )
```

- `.` means "not set" in the header parts, as in v2. The only flag so far is `h`, hide the songs
  I've blocked.
- `level` is the same number as in v2: the sum of the
  [bonus content](#bonus-content-and-the-songs-every-search-leaves-out) bits.
- `;` separates alternatives in a row. `\` escapes `\ , ; ( )`.
- Options change how a kind matches. They're written in a fixed order, so a condition has one
  spelling, and an unknown option is an error.
- `where` comes last, so hyphens in it need no escaping.
- `sort` can name the dance it applies to: `Dances@SLS`, `Tempo@SLS_desc`. This does the job of
  the `*` marker for sorting. Only those two sorts can. In a single-dance search they go by that
  dance anyway, so naming it is dropped.

| Kind | Value | Example |
| --- | --- | --- |
| `dance` | A `DanceQueryItem`, plus `@min..max` for its tempo | `dance:SLS+2@180..200\|+Traditional:Style` |
| `words` | Text. Any of the words, in any field, unless options say otherwise: `.all`, then `.title`, `.artist`, `.album` | `words:moon river`, `!words.all.artist:sinatra` |
| `tag` | A tag, anywhere unless `.song` limits it to the song itself | `tag:Pop:Music;Rock:Music`, `tag.song:Pop:Music` |
| `tempo`, `length` | A range, open at either end | `tempo:100..120`, `length:..240` |
| `on` | A service letter | `on:S;I` |
| `user` | A `UserQuery` without its sign | `user:me\|l`, `user:me\|d:SLS\,CHA`, `user:me\|t:Flop:Other:CHA\,RMB` |

The value of each kind is still written and parsed by its own class (`DanceQueryItem`, `Tag`,
`UserQuery`), so there's one definition of each. #539 is a good test of that: it added a scope to
tag clauses, and v3 needs no new syntax for it. The comma between dances is escaped, like any comma
in a value.

### Any or all, in which fields

"Any or all of the words" and "which fields" are separate questions, so the format keeps them apart
and every mix has a spelling, whether or not the builder offers it:

| | Title, artist or album | Title only | Title or artist |
| --- | --- | --- | --- |
| Any of the words | `words:moon river` | `words.title:moon river` | `words.title.artist:moon river` |
| All of the words | `words.all:moon river` | `words.all.title:moon river` | `words.all.title.artist:moon river` |

- With several fields, "all" means every word appears somewhere among them, as Azure Search has it.
- v2 can say two of these: any of the words in any field (the keyword box), and all of the words in
  any field or one (its advanced fields). Any other mix needs v3.
- Ways of matching added later, such as an exact phrase, would be new options. Strings already saved
  would keep their meaning.

### Examples

| Search | String |
| --- | --- |
| Salsa or Cha Cha, not tagged Holiday | `v2-Advanced-SLS,CHA----\-me\|h------\-Holiday:Other` (v2 can say it) |
| Cha Cha, leaving out songs I tagged Flop for it | `v2-Advanced-CHA----\-me\|h;\-me\|t:Flop:Other:CHA` (v2 can say it, since #539) |
| Danced as Salsa, not as Mambo | `v3-Advanced-.-.-h-.-all(dance:SLS,!dance:MBO)` |
| Each dance at its own tempo, on Spotify | `v3-Advanced-.-.-h-.-all(any(dance:SWZ@84..90,dance:SFT@112..120,dance:QST@200..208),on:S)` |
| West Coast Swing I like or that has 5+ votes, Pop or Rock | `v3-Advanced-.-.-h-.-all(any(all(dance:WCS,user:me\|l),dance:WCS+5),tag:Pop:Music;Rock:Music)` |

### Rules for the parser and writer

- **Strict and total.** Any string gives either a tree or one error type, which controllers turn
  into a 400. Bots already send SQL-injection strings as dance and sort values. Unknown kinds,
  dances, services and sorts are errors.
- **A condition is something the index can answer.** A dance has no musical genre tags there, so
  `dance:SLS|+Pop:Music` is refused.
- **Nothing is ignored.** In v2, `UserFilter` drops a clause it can't use, or one past its limits.
  That isn't safe in a tree: dropping a row from an "all" group widens the search, and dropping one
  from an "any" group narrows it. v3 refuses the string.
- **One exception to unknown dances:** a tag scoped to a dance the site doesn't know is accepted
  and matches nothing, as `UserFilter.ParseTagArgument` and its description ("for an unknown
  dance") have it. A *vote* for an unknown dance is refused, because v2 reads that as "touched the
  song".
- **Votes always name their dances.** v2's vote clause without dances means "the filter's own
  dances", which has no meaning in a tree. Converting fills them in.
- **Limits in the parser:** 4 levels of groups and 40 conditions. Azure allows far more, so ours are
  about cost and readability. Each is one constant on the server and one on the client, checked
  against each other by the shared fixtures. Raising one is safe at any time. Lowering one would stop
  saved searches over the new limit from opening, so to offer less, lower what the *builder* offers
  and leave the parser alone.
- **Normalized on submit:** drop empty groups, unwrap a group with one child, merge a group into
  a parent with the same rule. Row order is kept, because it's what the user sees.
- **One spelling for a condition, not for a meaning.** Dance ids, tags, options and ranges are
  rewritten to one form (`0..90` becomes `..90`), but two trees that mean the same thing can still be
  spelled differently if their rows are in a different order or split up differently. They'd be two
  saved searches.
- **Links percent-encode `(`, `)` and `!`.** `encodeURIComponent` leaves them alone, but a v3
  string always ends in `)`, and email and chat apps often drop a trailing `)` from a link. Do
  this in `encodedQuery`, the one place links are made.

### Prototype results

A JavaScript prototype of the parser, writer, converter and compiler was run on random input and on
every search in the 2026-11-23 backup:

- 20,000 random trees, including #539's scoped tag clauses, were written and read back unchanged.
- 200,000 yes/no results matched a separately written evaluator, with none wrong.
- 14,000 checks on songs that the hiding rules leave out found no search that shows one.
- **Every signed-in, non-raw search converts to a tree, and none needs v3.** About 1% carry an old
  user cell or a `*` marker that the prototype converts only approximately.
- Converted to v3 anyway, those searches have a median length of 50 characters and a maximum
  of 469.
- The OData written for 20,000 more random trees was checked against the evaluator in 487,000
  comparisons, using Microsoft's documented null rules. Exact filters always agreed, and filters
  for history rows never missed a match. That's a simulation, not our index.
- The tag cases in `user-filter-descriptions.json` give the same wording after "including songs",
  and the same v2 string after a round trip.

### Converting between v2 and v3

Opening a v2 search in the builder turns it into rows, and submitting turns it back into the same
v2 string if v2 can still say it (`SongQueryConverter`). Rows are combined when that lets v2 say the
search: "any of (Salsa; Cha Cha)" is `SLS,CHA`. The v2 string is then read back, and v3 is used if it
doesn't give the same search, which catches text that v2 would take for something else. Four cases
need care:

- **One dance and a tempo range.** In v2 that range means *that dance's* tempo
  ([song-filter](../search/song-filter.md#explicit-dance-scoping--marker-for-rating-sort-tempo-sort-and-tempo-filter)),
  so it becomes the Dance row's tempo, not a Tempo row. For the same reason, when a group has
  exactly one Dance row with one dance, **"+ Tempo" opens the tempo fields on that row** instead of
  adding a separate one.
- **A `*` marker.** The tempo moves to the marked dance's row and the sort becomes `Dances@SLS`. If
  the other dances had no tempo limit of their own, the result isn't identical, so the search
  keeps its v2 string until the user edits it. A marked tempo on a dance *group* can't be a row at
  all, so it stays v2.
- **Anything v3 would refuse**, such as an unknown dance, a tag with no known category, a genre on a
  dance or an unknown service letter, stays v2.
- **A style with v2's `^`** (song tags only) becomes a plain `tag` row, because v2 looks for styles on
  the dances either way. `tag.song` with a style is a different search, which only v3 can say and no
  song matches.
- **Lucene text** the builder can't show as rows stays v2, with a note offering the old form while
  it exists, and the text as typed after that.

## What a search means

| Case | Meaning | Why |
| --- | --- | --- |
| Unknown tempo or length | Matches neither "is 100 to 120" nor "is not 100 to 120" | We don't know, so don't claim it. A plain OData `not (Tempo ge …)` would include unknowns |
| "Not danced as Mambo" | No Mambo votes, **including songs nobody has rated for Mambo** | It's what people expect, and most songs are unrated for most dances |
| A dance group (Latin) | Any member dance | As today |
| Unconfirmed votes | Count in a Dance row only when "Not confirmed by a dancer" is checked | As today |
| Tempo range | Widened by 0.5 at each end | As today |
| Dance row with a tempo | That dance's tempo on the song, or the song's tempo if it has none | As indexed today |
| "Matches" at the top level | Any of the words, best matches first | As today's keyword box |
| "Matches" inside a group | Any of the words; adds to the ranking | |
| "Doesn't match" / "doesn't contain" | Leaves out songs that would have matched | |
| Someone's activity | As the [user cell](../search/song-filter.md#the-user-cell) today | |
| "Tagged … for Cha Cha or Rumba" | They hold the tag on at least one of those dances | As today (#539) |
| "Removed tag … for Cha Cha or Rumba" | They took it off at least one of those dances and hold it on none | As today. So "not removed" isn't the same as "tagged": it includes songs they never tagged |

NOT is pushed down to the rows before anything else happens (`none(a, b)` becomes
`all(not a, not b)`). That makes the unknown-value rule easy to get right: each kind of row
only has to define its own opposite. For a range, that's
`(Tempo gt 0 and Tempo lt 99.5) or Tempo gt 120.5`.

## Engine

```
filter string -> tree -> normalize -> push NOT down -> compile each row
                                                         |
                        +--------------------------------+-----------------+
                        v                                                  v
          OData + search text (exact)                 OData that can only match too much,
          -> SongIndex.Search                         plus a test in memory
                                                      -> FilteredSearchService
```

### Model

C# records in `m4dModels/Query`, mirrored by classes in `m4d/ClientApp/src/models/Query`:

| Type | Job |
| --- | --- |
| `SongQuery` | A whole v3 search: the header parts and the tree. Parse, write, describe, and the single-dance rule |
| `QueryNode`, `QueryGroup`, `QueryCondition` | The tree. `Simplify` is the tidying done on submit, and `PushNegation` moves every "not" down to the rows, for the compiler |
| `ConditionKind` and a class for each kind | Everything about one kind: its options, reading and writing a value, and its words in a description. Phase 2 adds its OData, the opposite, and the test on a song in memory |
| `QuerySort` | A sort, and the dance it names |
| `SongQueryConverter` | To and from a v2 `SongFilter`; `Spelling` gives the string to use in a link |

A condition checks its values when it's made, so a tree can't hold one that the writer would get
wrong. Adding a kind later means adding one class on each side and one editor.

In Phase 2, `SongFilter` gets a `Where` string and a lazily parsed tree. **v2 filters keep their current
compile path** in the first release, so no existing search can change behavior. Compiling v2
through the tree is a later cleanup, once the two are shown to return the same results.

### Compiling

- **Text.** `search.ismatchscoring(...)` for positive text and `not search.ismatch(...)` for
  excluded text. Both can be combined with `and`, `or` and `not` in a filter
  ([Microsoft: full-text functions in OData](https://learn.microsoft.com/azure/search/search-query-odata-full-text-search-functions)).
  A single positive "matches" row at the top level goes in the normal search text instead, so
  ranking for the most common search doesn't change.
- **User text** only reaches OData inside a quoted literal (`'` doubled) with simple-query
  characters escaped. Lucene syntax isn't accepted in v3 rows; old Lucene searches stay v2.
- **Parentheses.** `AddCruftInfo` puts its own clauses in front with `and`, so a compiled filter
  with a top-level `or` must be wrapped. This is easy to miss and would leak hidden songs, so it
  gets its own test. On the test index, "danced as Salsa, or tagged Pop" found 15,801
  songs with the parentheses and 32,089 without.

### Rows the index can't answer

"Tagged by" and "removed tag by" need a song's history. The compiler writes the best filter that is
sure to include every match, then the existing `FilteredSearchService` tests each song:

- Under **all**: the history row adds what the index does know (the user touched the song, and the
  tag is on it, or on one of the row's dances if it names any). The other rows narrow it exactly.
  Since #539, `UserFilter.TagPushDown` (private today) writes this for one clause; the compiler
  should share it, not copy it.
- Under **any**: every alternative must be bounded. "I tagged it Wedding, or it's danced as Slow
  Waltz" works. "I *didn't* tag it Wedding, or …" can't be bounded and shows the existing "Search
  too broad" page. The catalog (about 103,000 songs) is over Azure's 100,000 `$skip` limit, so
  reading everything isn't a fallback.
- **Words and tag history in the same "any" group aren't supported in the first release.** The
  in-memory test would have to copy Azure's text analysis. The builder says so on the row.

`FilteredSearchService` caches the song list by the predicate's key, so the key has to name
everything that's tested. For a tag row that's the primary tag *and* its scope with dance groups
expanded, as `UserFilter.TagKey` does now. In v3 the shape of the tree has to be in the key too, or
"A and B" and "A or B" would share a list.

### Checks that move from cells to the tree

| Check | v3 rule |
| --- | --- |
| Sign-in needed | Any row uses `me`, or any row needs song history |
| Premium needed | `Level` set, or more than one activity row anywhere in the tree (today's rules). A row limit would go here too ([below](#could-more-than-6-rows-be-premium)) |
| Anonymize and restore user names | Walk every `user` row. **Must ship together with v3**, or names could appear in links |
| Valid | The parser accepted it |
| Empty search from a bot | No rows |

## Everything that reads a filter

These are the places that would break if v3 were added only to the search action. Each should ask
`SongFilter` a question and not look at cells.

| Reader | Needs | v3 answer |
| --- | --- | --- |
| `SongController` search actions | Compile and run | Engine above |
| `SongController` tag, user, service and tempo links | Add one condition | Add a row to the top `all`; otherwise wrap the search in a new `all` |
| `TagHandler.getSongFilter`, `DanceModal`, `familyTag` | Add one condition (client) | Same helper, in TypeScript |
| `SongTable` single-dance columns, `SongEditor.voteFromLike` | "Is this a single-dance search?" | **Only if every result must be that dance:** the top `all` has one positive dance row, and it names one dance (not a group). Two such rows don't count, as two dances don't in v2. Done: `SongQuery.SingleDanceId` |
| `SortableHeader`, sort links | Change the sort | Header part only |
| `PlayListController`, `CreateSpotify`, `ExportPlaylist` | Force Spotify and a sort, run as the owner | `RequireService('S')` adds a row; sort is in the header |
| `SearchesController`, saved searches | Description, identity without the page number | `describe`; the page is a header part |
| `UserMapper`, `LogSearch` | Names, and the string to store | See above |
| `ContentController.HandleRedirect` | Round-trip through sign-in | Ready since Phase 0 |
| `CustomSearchController`, Raw Search | Stay raw | Unchanged at first; see Phase 6 |
| `MainMenu`, `SearchHeader`, `SongFooter`, `SongLibraryHeader`, `ContinueOptions`, home page, FAQ | A link to the search form | One helper picks the form ([Rollout](#rollout)) |
| `SongIndexLocal` (sandbox) | Evaluate in memory | The tree's own test |
| `SongFilterSparse` mapping | Carry `Where` to the client | One new property |

The single-dance row matters most. A like on a single-dance results page also counts as a **vote
for that dance**, so a wrong "yes" would record votes nobody cast.

### Could more than 6 rows be premium?

Yes, and it's a small change (size S), because the pieces exist. `SongSearch.Search` already stops a
search that needs premium, for bonus content and for a second activity row. A row limit is one more
check there, plus the same kind of note the form shows for a second activity.

It would need these rules:

- **Count rows, not groups or the options below them.** "Salsa or Cha Cha" in one row is one.
- **Apply it only to searches that need v3**, so nothing that works today starts asking for money.
- **A shared link behaves as bonus content does now:** someone without premium who opens a longer
  search sees the premium page.
- **Playlist refreshes don't check premium** today, and wouldn't check this.

**Recommendation: build the check with the number in configuration, and leave it off for the trial.**
Only 9 of 6,504 signed-in searches have more than 6 rows now, so a limit there would earn little and
would fall on the people giving the most useful feedback. The trial will show how long real grouped
searches get, and turning the limit on later wouldn't need a release.

## Rollout

Two stages, each switched by a feature flag, so neither needs a release to start or stop.

| | Beta: `SearchBuilderBeta` on | Both forms: `SearchBuilder` on |
| --- | --- | --- |
| Beta testers and admins | The builder, linked from today's form | The builder and today's form, linked to each other |
| Everyone else signed in, and signed-out visitors | Today's form, with a line: "A new search builder is in beta. Find out more" | Same as above |
| Opening the builder's address without access | A short page that says it's in beta, with the same link | The builder |
| Results of a v3 link | Work for everyone, so testers can share searches | Work for everyone |
| "Change" on a v3 search without access | The search as a sentence, with the same link | The builder |

- **The beta link** goes to the [beta page](https://music4dance.blog/music4dance-help/beta/) in the
  blog's help.
- **Switching forms keeps the search.** Today's form always opens in the builder. The other way works
  when v2 can say the search. If it can't, the link explains that and stays put.
- **Which form opens from the menu:** today's form during the beta. After that, whichever form the
  visitor last ran a search from, starting with today's. The choice is kept in local storage
  (`safeLocalStorage`), because Cloudflare caches signed-out pages and they can't differ by visitor.
  - It belongs to the browser, not the account, so a phone and a laptop can differ.
  - If the browser blocks storage, or its data is cleared, today's form opens.
  - Links made on the server (after signing in, and on the premium page) can't see it. They carry a
    search, so they open the builder for a v3 search and today's form for the rest.
- **Today's form is frozen** from the start of the second stage: bugs are fixed, and new kinds of
  condition go only in the builder.
- **With both flags off**, a v3 link shows the "needs a newer version" page from Phase 0. That makes
  the flags a kill switch.

**Before the beta opens:**

- **Say how to join.** People ask on the feedback page, and an admin gives them the role by hand on the
  user admin page. The beta page lists one feature (exporting a list to a file) and asks for feedback,
  but doesn't say this yet.
- **Write the builder's help page**, and update the
  [bonus content](https://music4dance.blog/music4dance-help/bonus-content/) one, which describes two
  of the three kinds.

The `beta` role used to show a stack trace when creating a Spotify playlist failed. Since 2026-12-31
only admins see it. The role's other extras (list export, the Spotify explorer) stay.

**What to learn from the second stage** (two to three months, over several releases):

| Question | Where the answer is |
| --- | --- |
| Do people who open the builder reach results as often as with today's form? | Usage log: the two forms have different addresses |
| Do they come back to it, or switch back? | Usage log |
| How many searches need groups, "or" or "not"? | `Searches`: strings that start with `v3` |
| How many rows do people use? | `Searches` |
| What confuses them? | A feedback link on the builder, and support mail |

## Phases

Each phase can ship by itself, and most users see nothing new until Phase 4.

### Phase 0: groundwork

**Done 2026-12-31.** Phase 3 must wait until this is in production, or a rollback would break the
v3 searches people have saved.

1. **Unknown filter versions are tolerated.** A `v3-…` string is kept as it is, never searched, and
   shown as "A search made with a newer version of music4dance"
   ([wire format](../search/song-filter.md#wire-format)).
2. **The Azure features work on our index** (below), so the plan goes ahead with words anywhere in
   the tree.
3. **Small fixes this work turned up:**
   - A length maximum from 400 to 599 seconds was dropped, although the form goes to 600.
   - Signing in lost part of a search that had `&`, `+` or `~` in it.
   - `~` in a search became `-` on the server.
   - The premium page always said "bonus content", even when the reason was a second activity row.

What the test index (`songs-test-3`, 103,623 songs) showed, with read-only queries:

| Question | Result |
| --- | --- |
| Does `search.ismatchscoring` find and rank the same songs as the normal search text? | Yes: "moon river" gave the same 825 songs, order and scores |
| Does it work under `or`? | Yes: with Salsa's 2,247 songs, 3,071 in all (one song is in both) |
| Does `not search.ismatch` work, and next to normal search text? | Yes: "moon" finds 597 songs, and 550 without "river" |
| Do any/all and the field work separately? | Yes: "moon river" in the title finds 399 songs for any word and 31 for all |
| Does `not (dance_MBO/Votes ge 1)` include songs nobody rated for Mambo? | Yes, as [wanted](#what-a-search-means) |
| Do songs with no tempo match a plain `not (Tempo …)`? | Yes, all 9,026 of them, so the [explicit form](#what-a-search-means) is needed. It leaves out exactly those |
| How long does a 40-condition search take? | 0.2 to 0.6 seconds. The worst made for the test, 40 Latin rows (a 10,600-character filter), took about 2 seconds |
| Is there a hard limit? | 400 conditions joined by `or` work, and 800 fail with "Recursion depth exceeded". The [40-condition limit](#rules-for-the-parser-and-writer) has plenty of room to grow |

### Phase 1: the model

**Done 2027-01-01.** The tree, parser, writer, converter, descriptions and single-dance rule, in C#
and TypeScript ([Model](#model)). Nothing on the site uses them yet: a v3 string still shows the
"newer version" page.

- **Shared fixtures:** `song-queries.json`, beside `user-filter-descriptions.json`, is run by both test
  suites. It has strings, trees, descriptions, v2 conversions, limits and strings to refuse. Every
  clause in `user-filter-descriptions.json` also becomes a one-row tree, so the two formats can't drift
  apart. Both suites also round-trip random trees and feed the parser random garbage.
- **Real searches:** of the 6,243 different strings that signed-in users have saved, as of the
  2026-11-23 backup, 5,998 convert to a tree and back to the same v2 string. Another 232 come back as
  the same search in today's spelling: a tag without its `+`, an old user clause (`+jane|`), a range
  the wrong way round. Twelve hold something v3 refuses, so they stay v2, and one needs v3.
- **Small fixes to the v2 classes:** a very large vote count in a link caused a server error; a
  lower-case dance id failed in the browser though the server takes it; the server had the
  directions of two sorts the wrong way round in descriptions (last edited, and dance rating
  descending); "Closest Match", chosen by name, sorted by dance rating; and the browser read numbers
  that the server ignores (`1e2`, or a length with a fraction).
- **Spellings that change:** a v2 link keeps its spelling unless its case in `song-queries.json` has a
  `spelled` value. Apart from tidying (empty cells, old operators), those are a `*` with the `Dances`
  sort named, which the form leaves out as the default, a `^` with nothing but styles, and a dance's
  tags that aren't in order.

### Phase 1b: the same answers for v2 on both sides

Size S. Do this before Phase 2, which changes `SongFilter` in both languages.

`SongFilter` and its cell classes (`DanceQuery`, `DanceQueryItem`, `KeywordQuery`, `TagQuery`,
`TagList`, `SongSort`, and `UserFilter` and `UserQuery` apart from their descriptions) are written
twice with no shared cases, and reviews keep finding differences between the two. The v3 model has
shared cases and doesn't have the problem. On 2027-01-01, 3,935 made-up v2 searches were run through
both sides:

| What was compared | Result |
| --- | --- |
| `SongFilter` descriptions, on 91 searches that each change one thing | 70 differ only in punctuation or capitals, and 21 in what they say |
| `SongQuery` descriptions of the same searches, and of random ones | No differences in the 3,769 that convert on both sides |
| Converting to `SongQuery` | 113 convert on the client only, every one because of a lower-case `and,` |

People see both descriptions. The heading on the results page and the Advanced Search form use the
client's; page titles and metadata, My Searches and Spotify playlists use the server's.

**1. Shared v2 cases.** Add `song-filters.json` beside `song-queries.json`, run by both suites. Each
case is a filter string with what it reads as: the cells, the string written back, whether it's a
single dance, the scope dance and the sort. Two rules:

- A case may say that the two sides differ, and why (`"differs": "the server writes . for an empty
  cell"`). Some differences are deliberate, and this is where to look them up.
- Four server test classes each have their own code to find and load a case file. Share one helper.

**2. Fix what the comparison found.**

| Input | Server | Client | Make both |
| --- | --- | --- | --- |
| Tempo or length the wrong way round (`120-100`) | Swaps them | Keeps them: "between 120 and 100" | Swap |
| Sort in another case (`TEMPO`) | Reads it as Tempo | "sorted by TEMPO from A to Z" | Read it as Tempo |
| A sort that doesn't exist (`Bogus`) | The default sort | "sorted by Bogus from A to Z" | The default sort |
| `and,CHA,RMB` | Takes `and` for a dance, so the filter isn't valid | Reads it as `AND` | Read it as `AND` |
| No action (`v2--CHA`, or an empty string) | `Index` | Writes `v2-undefined` | `Index` |
| A tempo of 0 | "greater than 0", and v3 when converted | No limit | No limit |
| Services in lower case (`is`) | Filters by them, but says "available on ." | Names them | Name them |

Differences in description wording aren't in the table, because Phase 2 removes them.

**3. Keep the comparison.** Turn the throwaway script into `scripts/compare-search-models`: make
random filters, run both sides, and list what differs. It needs no expected answers, so it finds what
nobody thought to write a case for. It takes under a minute. Run it when search code changes; it
isn't a CI check. To avoid a new project, each side can be a test that is skipped unless an
environment variable names the input file.

**4. Add a rule to `CLAUDE.md`:** a change to a class that exists in both languages comes with a
shared case.

Considered and left out: generating the TypeScript from the C#, which covers data and not behavior;
and running one implementation in both places, which needs a lot of machinery when the form has to
describe a search as it's edited.

### Phase 2: the engine

Size L; split by the table above. Compiler, history rows, sandbox, checks, user names and every
reader. v3 links work if typed by hand, once either [rollout](#rollout) flag is on.

Left for this phase by Phase 1:

- **`SongFilter` on both sides:** `Where` and the parsed tree, `IsNewerVersion` only for v4 and later,
  and a v3 string that won't parse gives a 400.
- **Describe v2 searches with `SongQuery`:** `SongFilter.Description` on both sides converts the filter
  and uses the tree's description, so there's one wording to maintain. Raw searches, and the few
  filters that don't convert (12 of the 6,243 real ones), keep a fallback. Then delete the old
  description code, except what the server's `ShortDescription` (page and playlist titles) still
  uses. This changes the [wording people see](#decisions).
- **Cap the size of what's compiled.** The parser limits groups and conditions, but not the values in
  a row ("tagged A or B or C …"), and Azure fails somewhere between 400 and 800 joined conditions. Add
  a limit on values, or refuse a compiled filter over a set size, before v3 links work.
- **`encodedQuery`** has to percent-encode `(`, `)` and `!`.
- **Fixtures:** add the OData for each string, and compare it with the test in memory.

### Phase 3: the builder, for beta testers

Size L. The page, with everything the form's By User section can do (above), and the beta stage of the
[rollout](#rollout): the two flags, the line and link for everyone else, and the help pages.

### Phase 4: both forms, for everyone

Size S to build, then two to three months of use. Turn on `SearchBuilder`, link the forms to each
other, remember which one a visitor used, and fix what the feedback turns up in each release.

### Phase 5: choose what stays

Size S to M, depending on the choice. All of these are open until the feedback is in, and none needs
a change to the format, because both forms write v2 whenever it can say the search.

| Choice | What it means | Cost |
| --- | --- | --- |
| **Builder plus a simple form** | A short form for the common searches: words, dances, tempo and sort. "More options" opens the same search in the builder | A new small page; today's form goes |
| Builder only | One form to maintain | Today's form goes |
| Both as they are | No one has to change | Two full forms to maintain. New conditions appear only in the builder |

The first fits what people search for: about four in five signed-in searches use one or two kinds of
condition. A search the simple form can't show would open in the builder.

Afterwards, fold this plan into [song-filter](../search/song-filter.md) and
[song-search-service](../search/song-search-service.md).

### Phase 6: what this makes possible

In rough order of value for effort. Each stands alone.

| Idea | What it needs |
| --- | --- |
| **Named saved searches** | `Search.Name` and `Search.Favorite` already exist, unused |
| **New rows:** date added, has comments, energy, mood, beat | One class and one editor each; the fields are in the index |
| **Result count while building** | A count-only endpoint with a delay and rate limit |
| **"No results" help:** which row to drop | Rerun without each row, only when there are no results |
| **Holiday and other custom searches on v3** | Replaces hand-built OData in `CustomSearchController`, and makes them editable |
| **v2 compiled through the tree** | Removes the second compile path |
| **Typed query box (option C)** | A friendly parser that produces the same tree |
| **Plain-language search:** "slow waltzes I haven't rated" | A model that fills in the tree; the user sees the rows and can correct them |
| **Public API search** | The tree as the documented query format |

## Testing

- **Shared fixtures** in both test suites (done for v3 in Phase 1; v2 in
  [Phase 1b](#phase-1b-the-same-answers-for-v2-on-both-sides); OData to add in Phase 2).
- **Server against client:** the comparison script from Phase 1b, when search code changes.
- **Random trees:** write and read back; compiled OData compared with the in-memory test.
- **Parity:** convert v2 searches with made-up user names to trees, and check that both compile
  paths return the same songs in the sandbox.
- **Safety:** injection strings in every kind; a top-level `or` never returns hidden songs; real
  user names never appear in a rendered v3 link.
- **Playwright:** build a search by keyboard and on a phone-sized screen, run it, edit it from the
  results, copy the link and open it signed out.

## Risks

| Risk | Answer |
| --- | --- |
| The builder is slower for simple searches | Dance and Words rows start open; the header search box is unchanged; both forms stay up while people try it |
| Two forms for months means fixing things twice | Today's form is frozen except for bugs; both share the same editors |
| Too few beta testers to learn anything | The line on today's form reaches everyone who searches; the second stage doesn't wait for a number of testers |
| The server and the client drift apart | Shared cases for v2 as well as v3, one description for both formats, and the comparison script |
| Two compile paths drift apart | Shared fixtures and the parity test; merge them in Phase 6 |
| A rollback strands saved v3 searches | Phase 0 ships first: the search stays saved, and opening it says it needs a newer version |
| Expensive queries | 40-condition limit, sign-in for history rows, existing rate limits, robots rules already cover the URLs |
| Long links | v3 is about as long as v2. The longest converted search is 469 characters, against a request-line limit of about 8 KB |
| Cloudflare or a mail filter dislikes `(`, `!` or `..` in a URL | Encode them, and test links on `m4d-test` in Phase 2 |
| Ranking changes for keyword searches | A top-level Words row uses the same search text as today |

## Decisions

Made on 2026-12-31:

| Question | Decision |
| --- | --- |
| New version or parallel format? | A new version of SongFilter (v3), used only when v2 can't express the search |
| Is grouping free or premium? | Free. The two premium rules that exist now stay (bonus content, more than one activity row) |
| What does the Words row do by default? | Any of the words, best matches first, as now. The format keeps [any or all](#any-or-all-in-which-fields) separate from the fields, so the row can offer more later |
| Should "tempo is not 100 to 120" include songs with no tempo? | No |
| How many conditions? | 40, in [one constant](#rules-for-the-parser-and-writer) that's easy to raise |
| Bonus content | Three separate boxes, as now |
| Rollout | [Two stages](#rollout): beta testers, then both forms for everyone for two to three months |
| How does someone join the beta? | They ask on the feedback page, and the role is added by hand |
| Do beta testers see exception details? | No, admins only |
| Which form does the menu open in the second stage? | The one the visitor used last, [kept in local storage](#rollout) |
| Can v2 searches take the v3 wording? (decided 2027-01-01) | Yes, as it is: "All Cha Cha songs" becomes "Songs danced as Cha Cha", and "All songs containing the text "moon river"" becomes "Songs matching "moon river"", in new Spotify playlist descriptions too |

Still open:

| Question | Options | Needed by |
| --- | --- | --- |
| Should a long search need premium? | **Build the check, leave it off** (recommended), turn it on at some number of rows, or skip it | Phase 2 to build, Phase 5 to decide |
| What happens to today's form? | [Three choices](#phase-5-choose-what-stays) | Phase 5 |
