# Song Merge Algorithm

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-12 (add-time artist match by individual artists); 2026-12-02 (title-based merge candidates and auto-merge removed); 2026-11-23 (§ Matching new songs by title rewritten; the snapshot audit is in the plan; § Matching new songs by title traced 2026-11-21; § Merging and § Unmerging written with the code 2026-11-14; § Settling the fields traced 2026-11-04; § Matching new songs by service id traced 2026-11-03; the rest: code references checked, behavior not re-traced)
**Code:** `m4d/Controllers/SongController.cs` (merge actions, `Unmerge`), `m4dModels/SongIndex.cs` (`SimpleMergeSongs`, `RenumberAlbums`, `UnmergeSong`, `BuildUnmerge`, service id matching), `m4dModels/Song.cs` (`GetAltids`, `GetUnmergeableSources`), `m4d/ClientApp/src/pages/song/components/FieldEditor.vue` (merged-value links), `m4d/ClientApp/src/pages/song/components/UnmergeSection.vue`

## Overview

The music4dance merge system identifies and consolidates duplicate songs in the catalog. Since songs come from multiple sources (user imports, music services like Spotify/iTunes, web scraping), duplicates are inevitable. A merge combines the songs' histories into one song record.

The first line of defense is refusing to create a duplicate: see
[Matching new songs by service id](#matching-new-songs-by-service-id) and
[by title](#matching-new-songs-by-title-and-how-the-shared-id-review-differs). Duplicates that get
in anyway are found by the [shared-id review](shared-id-review.md) and merged there or from the
song list's Multi-Edit menu.

## Matching New Songs by Service Id

A Spotify track id, an iTunes track id and an ISRC each identify one recording, so a new song
holding any id that a catalog song already holds is that song. Every path that adds songs checks
for this before it saves, and appends to the existing song instead of creating another.

**The lookup.** `SongIndex.FindSongsByServiceIds` runs one exact-match filter,
`ServiceIds/any(id: search.in(id, 'S:…,I:…,R:…', ','))`, for all of a song's ids.
`FindSongByServiceIds(song)` returns the other song sharing the most of them. `GetSongFromService`
goes through the same filter. The filter is exact, which is why purchase ids are stored in each
service's canonical spelling ([song-internal-format](song-internal-format.md) § 3.6). Amazon ids are
not in `ServiceIds` (`AmazonService.IsIndexed` is false), so they can't be matched.

**The merge.** `SongIndex.MergeIntoSong(user, target, edit)` folds a never-saved song into the one
it duplicates. It calls `Song.AlignAlbumIndexes` first: `AdditiveMerge` pairs albums by index,
which is right for an edit of the same song but would put a separate record's album-0 ids on
whichever album the target has at index 0. Aligning moves each incoming album onto the target's
album of the same name, or onto a fresh index.

| Path | When the check runs |
| --- | --- |
| Spotify playlist imports and the admin catalog upload (`MatchSongs`) | `MergeFromPurchaseInfo` matches on all three ids, after the SongId override and before the title match. `Song.CreateFromTrack` keeps the track's ISRC so it can. |
| The same, after enrichment (`DMController.MergeCatalogPipeline`) | `SongIndex.MergeNewSongsByServiceIds` runs after `ConditionalUpdateSongAndServices`, which can add iTunes ids and ISRCs that `MatchSongs` never saw. It folds each new song into a song earlier in the batch or in the index that holds one of its ids, and re-points its `LocalMerger` (`MatchType.Exact`), so the upload results page counts it as a merge. |
| Add a song by link or search (`MusicServiceManager.CreateSong`) | After enrichment. A hit attaches the user's track to the existing song, so the add page shows "Edit Song". |
| Save a new song (`POST /api/song` → `SongIndex.CreateOrMergeSong`) | Just before the save, which catches a double submit or a song another user added in the meantime. Skipped for a `.Merge`, whose properties carry the ids of the songs it replaces. |

Enrichment of an *existing* song (`UpdateSongAndServices`, `GetISRCData`, `AttachTracksToSong`)
was the source of nearly all shared ids: in the 2026-11-03 snapshot, about 99% of the second
copies of a shared id were attached by a later `batch-i`/`batch-s` edit, not at creation. It now
leaves an id that another song holds where it is, and queues the pair for review. See
[shared-id-review](shared-id-review.md), which also covers clearing the pairs that already
share an id.

## Matching New Songs by Title, and How the Shared-Id Review Differs

When no service id matches, a new song is matched by title and artist
(`SongIndex.MergeFromTitle`). That matcher and the one the [shared-id review](shared-id-review.md)
uses (`SharedIdMatcher`) do different jobs. The add-time one decides alone, with no one looking,
whether a song someone is adding already exists. The review one sorts clusters that are already
linked by a shared Spotify, iTunes or ISRC id, so most of them are the same song, and a person
reviews whatever isn't an exact match.

**The add-time match.** `MergeFromTitle(song)`:

1. Fetches up to 50 catalog songs by a full-text search of the new song's title as given
   (`SongsFromTitle`), and, when the title has a remaster or single-version note, of the title
   without it too (the two results are merged).
2. Keeps the ones that match, each of the three checks below:
   - **Title**: the same `SharedIdMatcher.AddTitleKey`, the `CreateTitleHash` of the title
     without its remaster or single-version notes (`SharedIdMatcher.WithoutVersionNotes`). So
     "Song Name - Remastered 2011" matches "Song Name". A qualifier ("- Radio Edit", "- Live")
     doesn't match here: `WithoutQualifiers` strips any trailing dash part, so "Kinney - The
     Remainder" and "Kinney - Don't Talk Like" would both become "Kinney".
   - **Length**: not `SharedIdMatcher.LengthsApart`. A song with no length is never apart from
     another, so the check only bites when both lengths are known. It applies to every match type
     below, not just the length one.
   - **Artist**: a blank credit on either side matches. Otherwise each credit is compared under
     its preferred name (`ArtistAliases.PreferredCredit`, so "Pink" is "P!nk") and without its
     leader's backing group (`ArtistSplitter.RemoveBackingGroup`, so "Benny Goodman and His
     Orchestra" is "Benny Goodman") or its feat. credit (so "X feat. Y" is "X")
     (`SharedIdMatcher.CreditKey`). Failing that, two credits that name the same two or more
     individual artists match however they join them (`SharedIdMatcher.SameIndividualArtists`):
     "Kesha feat. The Dap-Kings Horns" is "Kesha & The Dap-Kings Horns". Each credit is split
     knowing the names the other splits into, so an ambiguous "&" splits when the other credit
     names its halves. "Kesha" alone still doesn't match "Kesha & The Dap-Kings Horns". The
     catalog's artist knowledge is fetched for the two credits (`GetArtistKnowledge`, which only
     queries the index for a credit with ambiguous separators).
3. Of those, picks one that has the new song's first album (`MatchType.Exact`), else one whose
   length is within `SharedIdMatcher.LengthTolerance` (15 seconds, `MatchType.Length`), else the
   only candidate if there is just one (`MatchType.Weak`).

How each path uses the result:

| Path | Accepts | On a match |
| --- | --- | --- |
| Add by link or search (`MusicServiceManager.CreateSong`, through `FindMatchingSong`) | `Exact` and `Length` only, after the track's ISRC | The track and its enrichment are added to the existing song, and the add page shows "Edit Song". |
| Playlist imports and the catalog upload (`MatchSongs` → `MergeCatalog`) | Any match, `Weak` included, after the SongId override and the service ids | `AdditiveMerge`: the new song's dances, tags, albums and ids are added to the existing song. A scalar field such as title or artist is only filled in if it's blank. |
| Save a new song (`CreateOrMergeSong`) | No title match, service ids only | — |

**What's different.** The add-time match compares less loosely in some ways and more loosely in
others:

| | Add time (`MergeFromTitle`) | Shared-id review (`SharedIdMatcher`) |
| --- | --- | --- |
| Why the songs are compared | Only their titles: any catalog song with a similar title | They share a Spotify, iTunes or ISRC id |
| Title | `CreateTitleHash` of the title without its version notes (`AddTitleKey`): case, accents, punctuation, small words and bracketed text are ignored (apart from a dance name or BPM in brackets). Qualifiers ("- Radio Edit", "- Live") still differ. | The same, or the same letters and digits (`SquashedTitle`). Version notes ("- Remastered 2011", "- Single Version") are removed, and so are qualifiers ("- Radio Edit", "- Live") that don't name a dance or a tempo (`TitleKey`). |
| Artist | The credit under its preferred name, without the leader's backing group, as the review does (`CreditKey`). "Pink" and "P!nk" match, and so do "X feat. Y" and "X" (`CreditKey` drops the feat. credit) and "X feat. Y" and "X & Y" (the same individual artists). A blank credit matches any. | The credit under its preferred name (`ArtistAliases`), without the leader's backing group (`RemoveBackingGroup`). Later tiers also compare without feat. clauses, by individual artists, and by the lead artist alone. A song with no artist is never merged automatically. |
| Length | Every match type: lengths more than 15 seconds apart (`LengthsApart`) rule a candidate out, and the length match takes one within 15 seconds (`LengthsAgree`). A `Weak` match needs its length to be within 15 seconds too, when both are known. | Over 15 seconds apart (`LengthTolerance`) keeps a cluster out of every Merge all task, unless every song has a tempo and they're within 2 BPM (`TemposAgree`) |
| Tempo | Not used. Tempo usually isn't known until after the match (`UpdateAudioData`). | Can outweigh length |
| Album | The new song's first album on a candidate settles it (`Exact`) | Not used to match |
| Evidence from the services | Only the ISRC lookup before the title match | Track lookups confirm artists (`FewerArtists`, Merge artist) and decide which song owns an id (Sort out ids) |
| Names after the merge | The existing song keeps its title and artist | `FeaturedCleanup.Propose`: the title without its feat. clause or version notes, a credit that names every artist, and individual artists under their preferred names |
| A doubtful match | Add by link or search: a new song. Imports: `Weak`, merged when only one candidate remains. | Left for a person to review |

So adding a song still creates a duplicate when the difference is
a qualifier ("- Radio Edit", "- Acoustic"), or a version note the title match doesn't take off,
unless a service id or ISRC links the two. Aliases, backing groups, feat. credits and version notes now match.
Lengths more than 15 seconds apart never match by title (service ids and ISRCs still link songs
whatever their lengths), so an import can no longer merge two
recordings whose lengths are far apart, even when only one candidate has the same title and
artist. The 2026-11-21 snapshot showed what the new rules change; see
[plans/add-song-matching-next](../plans/add-song-matching-next.md) for the numbers and what's
still to bring over.

## Retired: title-based merge candidates

Until 2026-12 an admin page listed duplicate candidates by title hash at four levels (title only;
title and artist; title, artist and length; title, artist, tempo and length), with an auto-merge
that merged a level's clusters unreviewed (`MergeManager`, `/Song/MergeCandidates`). The shared-id
review queue replaced it: songs that share a service id are the same recording far more reliably
than songs that share a title, which also caught covers, live versions and dance remixes. The
code is in git history before the admin reorganization's removals
([plans/admin-section-reorganization](../plans/admin-section-reorganization.md)).

## Title Normalization & Hashing

Song matching relies heavily on normalized title comparison via hashing. The normalization process:

1. **Unicode Normalization**: Decompose accented characters (FormD)
2. **Case Normalization**: Convert to uppercase
3. **Word Filtering**: Remove common words ("A", "THE", "AND", "OF", etc.)
4. **Character Filtering**: Keep only letters and digits
5. **Dance Remix Detection**: Preserve parenthetical content for dance-specific remixes

### Dance-Specific Version Detection

To prevent incorrect merges of dance-specific versions with originals, the system detects two patterns in parenthetical content:

#### 1. Numeric BPM Markers

Pattern: `\d+\s*BPM`

**Examples that are preserved:**

- "Summer Nights (128 BPM)" ≠ "Summer Nights"
- "Despacito (130BPM)" ≠ "Despacito"
- "La Bamba (120 BPM)" ≠ "La Bamba"

**Example that is ignored:**

- "Summer Nights (just BPM)" = "Summer Nights" (no number, treated as normal parenthetical)

#### 2. Dance Names (Alone)

**Dance Names Source**: Dynamically loaded from `Dances.Instance.GetAllDanceWordsUpper()`

- Includes full dance names: "SALSA", "WALTZ", "CHA CHA"
- Includes synonyms: dance-specific alternate names
- Includes word fragments: "WEST" from "West Coast Swing"
- Cached for performance during merge operations

**Examples that are preserved:**

- "Let's Dance (Salsa)" ≠ "Let's Dance"
- "Me Vuelvo un Cobarde (Bachata)" ≠ "Me Vuelvo un Cobarde"
- "Time to Say Goodbye (Waltz)" ≠ "Time to Say Goodbye"
- "Despacito (Bachata Version)" ≠ "Despacito" (dance name present, regardless of "Version")

**Examples that are ignored (no dance names):**

- "Satisfaction (I Can't Get No)" = "Satisfaction"
- "Hotel California (2013 Remaster)" = "Hotel California"

#### 3. Exclusion Words

**Exclusion Words**: Parenthetical content indicating different versions that should remain separate

**Words List** (in `Song.cs`):

- "INSTRUMENTAL", "VOCAL", "VOCALS"
- "A CAPPELLA", "ACAPPELLA", "KARAOKE"
- "ACOUSTIC", "LIVE", "UNPLUGGED"
- "RADIO EDIT", "EXTENDED", "ORCHESTRAL", "REPRISE", "REMIX"

**Examples that are preserved:**

- "Wonderful Tonight (Instrumental)" ≠ "Wonderful Tonight"
- "Hotel California (Live)" ≠ "Hotel California"
- "Bohemian Rhapsody (Acoustic)" ≠ "Bohemian Rhapsody"
- "Paradise (Extended Version)" ≠ "Paradise"
- "Despacito (Remix)" ≠ "Despacito"

**Rationale**: These words indicate significantly different musical arrangements or performance contexts that should be preserved as distinct songs.

**Future Enhancement**: This list can be expanded based on observed false merges in production data.

### Manual Merge Prevention (.NoMerge Sentinel)

**Status**: ✅ Implemented

A `.NoMerge` command in a song's history marks it as one that must not be merged without a
person deciding:

**Format**:

```
.NoMerge=    User={admin}    Time=MM/dd/yyyy hh:mm:ss tt
```

**Where it comes from and who honors it**:

- Unmerge adds it, by default, to the songs it splits out (see [Unmerging](#4-unmerging)).
- An admin can add it through `BatchAdminEdit` or direct song editing.
- The shared-id review keeps a cluster holding a `.NoMerge` song out of every Merge all task
  (`SharedIdMergePlan.NoMerge`), so a person reviews it.

**Example**:

```
.Create=    User=dwgray     Time=01/01/2020 10:00:00 AM    Title=Shape of You    Artist=Ed Sheeran
.Edit=      User=admin      Time=06/15/2023 02:00:00 PM    Tag+=Live:Other
.NoMerge=   User=admin      Time=06/15/2023 02:01:00 PM
```

The shared-id review won't merge this song automatically, even if another "Shape of You" by Ed
Sheeran shares its Spotify id.

### Artist Normalization

Artist matching uses a breakdown approach:

1. Split artist name into words
2. Remove common words ("BAND", "FEAT", "FEATURING", "ORCHESTRA", etc.)
3. Match if:
   - Single-word artist appears in multi-word artist, OR
   - Two or more words overlap between artists

**Examples:**

- "Elvis Presley" matches "Elvis"
- "Glenn Miller Orchestra" matches "Glenn Miller"
- "David Guetta feat. Sia" matches "David Guetta"

## Merge Workflow

### 1. Finding Duplicates

- When a song is added: [by service id](#matching-new-songs-by-service-id) and
  [by title](#matching-new-songs-by-title-and-how-the-shared-id-review-differs).
- Afterwards: the [shared-id review](shared-id-review.md) (`/SharedIds`) lists songs that share a
  Spotify, iTunes or ISRC id, and merges the exact matches in bulk.
- By hand: select songs in a search and use Multi-Edit > Merge.

### 2. Merging

Every merge goes through `SongIndex.SimpleMergeSongs`: the admin bulk edit ("Merge" in the song
list's Multi-Edit menu, `POST /Song/BulkEdit` with `action=Merge`) and the shared-id review
queue. Up to 2026-11 there was also a
field-by-field merge (`SongIndex.MergeSongs`, `Views/Song/Merge.cshtml`) that rebuilt the song from
the chosen title, artist, tempo, length and albums, and a client-side preview (`song-merge` page).
Both are gone; the editor step below replaces the field choices.

**Algorithm**:

1. **Load full songs** - Ensures all SongProperties are available
2. **Renumber albums** - Each song numbers its albums from 0, so `RenumberAlbums` moves every
   song's album properties (`Album`, `Track`, `Publisher`, `Purchase`, `Purchase-`,
   `PromoteAlbum`) into one shared numbering. An album whose name matches one an earlier song holds
   (`Song.NormalizeAlbumString`, case-insensitive) takes that album's index, so their purchase ids
   combine; every other index, including one for an album the song later deleted, gets a new one.
   `OrderAlbums` is dropped: it lists only one song's albums, and replaying it would hide the rest.
3. **Group by edit blocks** - Properties between `.Create`/`.Edit` and `.User=` are kept together
4. **Annotate commands** - Replaces empty `.Create=` and `.Edit=` with `.Create={songGUID}` and
   `.Edit={songGUID}`. Other blocks (`.Merge`, `.NoMerge`, `.FailedLookup`) keep their value,
   which means something else, and get a `MergeSource={songGUID}` property after their
   `User`/`Time` instead. Either way, merging an already-merged song overwrites the earlier source.
   Songs merged before 2026-11-14 have no `MergeSource`.
5. **Sort by timestamp** - Orders all edit blocks chronologically. A block with no time of its own
   (`.FailedLookup` is written inside an edit, after that edit's `User` and `Time`) sorts with
   its song's previous block. Sorted as the earliest block, it would start the log, and
   `SongPropertyCompression` only reads a stored log as plain text when it starts with `.Create`,
   `.Edit`, `.Merge` or `SongId`.
6. **Add merge metadata** - Appends `.Merge=` command with source song GUIDs
7. **Create new song** - Generates new GUID, creates song from merged properties
8. **Delete source songs** - Removes original songs from database

Replaying the woven history gives each field the value of the latest block that set it, and sums
dance ratings, tags and comments across the songs.

**Benefits**:

- **100% information preservation** - Every edit from every source song retained
- **Unmerge capability** - The stamps say which source each block came from (see [4. Unmerging](#4-unmerging))
- **Simpler logic** - No conflict resolution at merge time
- **Complete audit trail** - User attributions preserved with original song context

**Example Merge**:

**Song 1** (created 01/01/2020):

```
.Create=    User=dwgray  Time=01/01/2020 10:00:00 AM    Title=Song    Artist=Artist    Tempo=120.0    Tag+=Salsa:Dance
```

**Song 2** (created 01/02/2020, edited 01/03/2020):

```
.Create=    User=user2   Time=01/02/2020 11:00:00 AM    Title=Song    Artist=Artist    Tempo=125.0    Tag+=Bachata:Dance
.Edit=      User=user2   Time=01/03/2020 12:00:00 PM    Tempo=130.0
```

**Merged Song** (merged 01/04/2020):

```
.Create={song1-guid}    User=dwgray  Time=01/01/2020 10:00:00 AM    Title=Song    Artist=Artist    Tempo=120.0    Tag+=Salsa:Dance
.Create={song2-guid}    User=user2   Time=01/02/2020 11:00:00 AM    Title=Song    Artist=Artist    Tempo=125.0    Tag+=Bachata:Dance
.Edit={song2-guid}      User=user2   Time=01/03/2020 12:00:00 PM    Tempo=130.0
.Merge={song1-guid};{song2-guid}    User=dwgray  Time=01/04/2020 01:00:00 PM
```

### 3. Settling the fields

The bulk-edit merge commits, then redirects to the merged song's page with `?edit`, which opens
it in the editor for an admin. While an admin edits any song, the title, artist, tempo and length
each list the other values the song's history holds (`SongHistory.fieldValues`, passed to
`FieldEditor` as `alternatives`) as links; clicking one sets the field. Saving records an ordinary
`.Edit` after the `.Merge`, so the merge itself stays reversible. Batch merges (auto-merge, the
shared-id queue) skip this step and keep the latest values.

After the merge commits, the controller rebuilds the dance stats (`DanceStatsManager.ClearCache`).
A failed rebuild is logged as a warning and the redirect still happens: the sources are already
deleted, so an error page would leave the admin nothing to retry.

### 4. Unmerging

An admin can split one or more sources back out of a merged song from the song page. The song's
history makes this possible: every block before the last `.Merge` says which source it came from,
in its stamp or its `MergeSource`.

**Which songs qualify.** `Song.GetUnmergeableSources()` (client: `SongHistory.mergeSources`)
takes the ids in the song's last `.Merge`. It drops any that a later `.Unmerge` removed, and any
that own no stamped `.Create`/`.Edit` block. A merge from before the stamps (the old field-by-field
merge) has none of those blocks. The result is empty unless at least two sources are left,
because one always stays. Only the last merge layer can be split. Merging an already-merged song
restamps its blocks, so a restored intermediate song comes back whole and can't be split further.

**The operation.** `SongIndex.UnmergeSong(user, songId, extract, noMerge)` calls
`BuildUnmerge`, which saves nothing, and then saves the result:

- Each extracted source is rebuilt **under its original id** from the blocks it owns.
  `MergeSource` is removed, and the `.Create`/`.Edit` stamps are cleared back to empty. Its album
  indices are compacted to 0..n in order of first appearance (`CompactAlbums`). When the admin
  asks, a `.NoMerge` block is appended so that auto-merge won't merge it straight back. Deleting a
  song removes it from the index, so the id is free, and old links to the source work again.
- The merged song (the remainder) keeps its id, its other blocks, and every edit made after the
  merge. It gets an `.Unmerge=id1;id2` block appended. The `.Merge` block stays unchanged.
- A post-merge album property (`Album`, `Track`, `Publisher`, `Purchase`, `Purchase-`,
  `PromoteAlbum`) can be on an album index that only one extracted source's blocks set. Such a
  property moves to that source, in a copy of its block with the same user and time. On the
  remainder, it would replay as an album with no name. Properties on an index that two sources
  share stay on the remainder, and an edit left with nothing in it is dropped.
- `Song.GetAltids()` applies `.Merge` and `.Unmerge` in log order. The remainder stops listing
  the split-out ids, and a song merged back in later is listed again. This matters because
  `UploadIndex(trackDeleted: true)` deletes every alternate id. Without it, an index reload would
  delete the restored songs.
- `SharedIdLog.RejectSharedIds` records each pair of the saved songs that still shares a service
  id as **Rejected** in the shared-id queue, so the queue won't merge them back.

**UI.** `UnmergeSection.vue` sits in the admin area of the song page, next to Undo User Edits. It
appears only for a song with unmergeable sources. It shows one checkbox per source (title,
artist, creator, date and number of edits) and a "Mark unmerged songs NoMerge" checkbox, which is
on by default. It is disabled while the song is being edited, because the unmerge commits
immediately. The button needs at least one source checked and one left unchecked. After a
confirm dialog it posts to `POST /Song/Unmerge` (`siteAdmin`, anti-forgery checked). That action
rebuilds the dance stats; a failed rebuild is only logged, as
for a merge. It then shows the `Info` page with links to the remainder and each restored song,
and any ids they still share.

## Database Integration

### SongIndex Operations

**`SimpleMergeSongs()`**: Core merge implementation

- Creates the merged song and deletes the sources
- Updates search index
- Records merge provenance in `.Merge` command

**`SaveSong()`**: Persists merged song

- Updates database
- Updates Azure Search index
- Invalidates dance stats cache

### Search Index Implications

After merge:

- Source songs removed from search
- Merged song added with combined content
- Search relevance increased (more user history)
- Tags from all sources searchable

## Performance Considerations

### Caching

**Dance Names Cache**: `Dances.GetAllDanceWordsUpper()`

- Computed once per Dances instance load
- Contains all names, synonyms, and word fragments
- Critical for dance remix detection performance

## Edge Cases & Special Handling

### Failed Merges

If merge fails:

1. Transaction rolled back
2. Original songs preserved
3. Error logged

### Tempo Conflicts

Songs with significantly different tempos (>10 BPM) may indicate:

- Different recordings (live vs studio)
- Different versions (extended mix)
- **Dance remixes** (now detected via BPM markers)

The shared-id review treats tempos within 2 BPM as the same recording whatever the lengths
(`TemposAgree`), and leaves other differences for a person to review.

### Artist Variations

Common variations handled automatically:

- "Elvis Presley" = "Elvis"
- "Glenn Miller Orchestra" = "Glenn Miller & His Orchestra"
- "David Guetta feat. Sia" = "David Guetta"

**Not Handled**: Completely different artists (e.g., "Various Artists" vs specific artist)

### Dance-Specific Version Prevention

**Before Dance-Specific Detection:**

- "Despacito" merged with "Despacito (Salsa)" ❌
- "Me Vuelvo un Cobarde" merged with "Me Vuelvo un Cobarde (Bachata)" ❌
- Lost dance-specific information
- Confused users searching for specific dance styles

**After Dance-Specific Detection:**

- "Despacito" kept separate from "Despacito (Salsa)" ✅
- "Despacito (Salsa)" kept separate from "Despacito (Bachata)" ✅
- Each BPM version (128 BPM, 130 BPM, etc.) remains distinct
- Dance styles properly attributed

## Testing & Validation

### Test Coverage

**Unit Tests**: `m4dModels.Tests/SongTests.cs`

- `DanceRemixDetection`: Verifies dance names (with or without keywords) prevent merging
- `BPMDetectionRequiresNumericPrefix`: Ensures "128 BPM" detected, "just BPM" ignored
- `AccentedDanceNamesDetected`: Confirms "Bachata", "Sálsa", etc. properly detected
- `NonDanceParenthesesStillIgnored`: Confirms "(Remaster)" still ignored

**Add-time match tests**: `m4dModels.Tests/AddSongTitleMatchTests.cs` (through `MatchSongs`, with the sandbox index answering the title search)

**Integration Tests**: Merge workflow tests

- `MergeTests`: block weaving and GUID annotation, album renumbering (separate albums kept,
  same-named albums combined, deleted albums kept apart, `OrderAlbums` dropped), and a block with
  no time keeping its place
- `UnmergeTests`: a source restored exactly, two of three split out with `.NoMerge`, post-merge
  album properties moved (and an emptied edit dropped), shared ids recorded as Rejected, nested
  merges (outer layer, and the inner `.Merge` given back through `MergeSource`), invalid choices,
  unstamped merges, and `GetAltids` ordering
- User history preservation

**Client Tests**: `SongHistory.fieldValues`, the `FieldEditor` alternatives (shown only while
editing, current value left out, numeric values compared as numbers, a click sets the field),
`SongHistory.mergeSources`, and `UnmergeSection` (hidden without sources, what it posts, the
button's enabled states, submit only after confirming)

**Controller**: `SongControllerUnmergeTests` (`siteAdmin`, anti-forgery-checked POST)

**End-to-end**: `e2e/tests/merge.spec.ts` merges two songs from a search, picks the earlier song's
artist and tempo in the editor, saves, and checks the stored song keeps both albums. A second
test merges two songs, unmerges one from the song page, and checks each song has its own album
again

## Future Improvements

### Potential Enhancements

1. **Machine Learning**: Train model on historical merge decisions
2. **Confidence Scoring**: Assign merge confidence percentages
3. **User Feedback**: Allow users to flag bad merges
4. **Acoustic Fingerprinting**: Use audio analysis for matching

### Known Limitations

1. **Live vs Studio**: May merge different recordings of same song
2. **Cover Versions**: Different artists performing same song might merge incorrectly
3. **Language Variations**: "Bésame Mucho" vs "Besame Mucho" normalized identically
4. **Special Characters**: Some unicode characters may normalize unexpectedly

## History

- 2026-12-02: the title-based merge candidates (four levels), auto-merge and the candidate cache
  removed with the admin reorganization; the shared-id review replaces them.
- 2026-11-14: Unmerge (song page, `POST /Song/Unmerge`, `.Unmerge`); `MergeSource` on blocks a
  merge can't stamp; a block with no time keeps its place in the merge sort.

## Related Documentation

- **Testing Patterns**: `architecture/dev-testing/testing-patterns.md`
- **Dance Library**: `DanceLib/Dances.cs`
- **Song Model**: `m4dModels/Song.cs` (especially `MungeString` method)
- **Merge Controller**: `m4d/Controllers/SongController.cs` (`BulkEdit` → `Merge`, `Unmerge`)
- **Song editor**: [song-details-viewing-editing](song-details-viewing-editing.md) (`?edit`, merged-value links, the Unmerge section)
- **Shared-id review**: [shared-id-review](shared-id-review.md) (pairs an unmerge marks not the same)
- **Block Parser**: `m4dModels/SongPropertyBlockParser.cs` — shared infrastructure used by both `SimpleMergeSongs` (chronological sorting) and `ChunkedSong` (batch cleanup); keeps the block-layout contract (`[Action, User, Time, content…]`) in one place
