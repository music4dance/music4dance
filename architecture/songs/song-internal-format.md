# Song Internal Format

**Type:** Reference
**Status:** Current
**Last verified:** 2026-10-01 (code references checked; behavior not re-traced)
**Code:** `m4dModels/Song.cs`, `m4dModels/SongProperty.cs`, `m4dModels/SongPropertyCompression.cs`

## Overview

Every song in music4dance is persisted as an **append-only log of `SongProperty` records**. The
log is stored as a flat, tab-delimited string in the database. Playback of the log (loading all
properties in sequence) rebuilds the current state of the song. All edits, votes, tag changes, and
comments are represented as additional property records appended to the same log.

This document covers:

- The serialized wire / storage format
- The property name syntax
- Every field name and what it means
- How the log is structured into blocks (action + user + time + payload)
- User identity in the log (real users, pseudo/proxy users, batch/algorithmic users)
- The computed `Song` model that results from replaying the log
- The compressed representation of this format used in the Azure Search index (§11)
- The two on-disk snapshot files that package many of these logs together (§12)

Related documents:

- **[SongUploadFormat.md](song-upload-format.md)** — bulk CSV/TSV upload field mapping
- **[song-merge-algorithm.md](song-merge-algorithm.md)** — how duplicate songs are consolidated
- **[VOTING_WITH_DANCE_FAMILIES.md](dance-family-voting.md)** — style-family tag voting
- **[tag-system.md](tag-system.md)** — tag categories, primary/alias tag rings, the tag cache and tag UI
- **[contributor-test-environments.md](../dev-testing/contributor-test-environments.md)** — the sandbox host that
  seeds its database from §12.1

---

## 1. Serialized Format

### 1.1 Full Song String

A song in storage looks like:

```
SongId={guid}\tProp1=Val1\tProp2=Val2\t...
```

Example:

```
SongId={b3f1a2c0-...}\t.Create=\tUser=alice\tTime=01/15/2024 2:30:00 PM\tTitle=Summertime\tArtist=Ella Fitzgerald\tTempo=60.0\tDanceRating=FXT+1\tTag+=Foxtrot:Dance\tTag+=Jazz:Music
```

The `SongId=` prefix is present when the song is stored or transmitted as a standalone string.
When properties are stored as rows in the database, the song GUID is stored separately and the
`SongId=` prefix is omitted from the property blob.

### 1.2 SongProperty Encoding

Each property is serialized as `Name=Value`. Special characters within `Value` are escaped:

| Character     | Escape sequence |
| ------------- | --------------- |
| `\t` (tab)    | `\u001aT`       |
| `\r\n` (CRLF) | `\u001aR`       |
| `=`           | `\\<EQ>\\`      |

Properties are joined by `\t` (tab) in the default format. A `\r\n`-delimited variant exists for
diagnostic/export use.

Command properties (starting with `.`) that have no value serialize as `.CommandName=` (no value
after `=`) or simply `.CommandName` if no `=` was present during load.

---

## 2. Property Name Syntax

```
BaseName[:index[:qualifier]][:danceId]
```

| Segment      | Meaning                                                                                                                                                                      |
| ------------ | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `BaseName`   | Field identity (e.g. `Title`, `Tag+`, `DanceRating`)                                                                                                                         |
| `:index`     | Zero-based, 2-digit decimal index for multi-valued fields (albums, purchases). `-1` = single-value                                                                           |
| `:qualifier` | Optional per-field qualifier — currently used for purchase type (e.g. `AS`, `IS`)                                                                                            |
| `:danceId`   | On `Tag+`/`Tag-`, `Comment+`/`Comment-`, `Choreographer+`/`Choreographer-`, `StepSheetUrl+`/`StepSheetUrl-`, and `PatternName+`: are the properties that dance ID applies to |

Examples:

| Name                 | Meaning                                  |
| -------------------- | ---------------------------------------- |
| `Title`              | Song title (simple scalar)               |
| `Album:00`           | First album name                         |
| `Album:01`           | Second album name                        |
| `Purchase:00:AS`     | Amazon album purchase ID for first album |
| `Purchase:00:IS`     | iTunes purchase ID for first album       |
| `Tag+`               | Song-level tag addition                  |
| `Tag+:CHA`           | Cha Cha–scoped tag addition              |
| `Comment+:CHA`       | Cha Cha–scoped comment addition          |
| `Choreographer+:PTN` | Pattern dance choreographer name         |
| `StepSheetUrl+:PTN`  | Pattern dance step sheet URL             |
| `PatternName+:PTN`   | Pattern dance name (line/choreography)   |
| `.Create`            | Action command (no index / qualifier)    |

---

## 3. Field Reference

### 3.1 Scalar Fields

These fields hold a single value; later writes by non-pseudo users win.

| Name           | Type    | Notes                                                                                 |
| -------------- | ------- | ------------------------------------------------------------------------------------- |
| `Title`        | string  | Song title. Required — a song without a title is considered null/deleted              |
| `Artist`       | string  | Performing artist, as credited                                                        |
| `Artists`      | string  | The credit's individual artists, pipe-delimited and ordered (see below)               |
| `Tempo`        | decimal | Beats per minute, stored as `F1` (one decimal place, e.g. `120.0`). Valid range 5–500 |
| `Length`       | int     | Duration in seconds                                                                   |
| `Sample`       | string  | URL of audio sample. Value `.` means "explicitly no sample"                           |
| `Danceability` | float   | EchoNest/Spotify acoustic danceability score                                          |
| `Energy`       | float   | EchoNest/Spotify energy score                                                         |
| `Valence`      | float   | EchoNest/Spotify valence (emotional positivity) score                                 |

**Bot override rule**: When loading properties, scalar field writes by pseudo users (`|P`) are
silently ignored if the same field was already set by a real (non-pseudo) user. This means human
edits always take precedence over service-imported metadata.

#### `Artists`

`Artist` is the credit exactly as written; `Artists` is the list of individual performers derived
from it, so `Artist=Pitbull feat. Ne-Yo` gets `Artists=Pitbull|Ne-Yo`. It is one pipe-delimited
scalar rather than an add/remove field because the list is ordered (primary artist first) and is
always replaced as a unit.

An empty value (`Artists=`) clears the list. Most songs never carry the property at all; consumers
read `Song.EffectiveArtists`, which falls back to the cleaned credit.

Replay derives `Song.ArtistsSource` from who wrote it, which is what decides whether the heuristic
may recompute it:

| Source | Written by | Recomputed? |
| ------ | ---------- | ----------- |
| `User` | any real user | No |
| `Service` | a `batch-*` pseudo user | No |
| `Heuristic` | `artist-bot` | Yes |

A later write that changes the **cleaned** `Artist` credit clears a derived list, since it was
computed from the old credit. A write that leaves the cleaned credit identical does not — services
rewrite `Artist` with the same value routinely.

Full description: [individual-artists.md](individual-artists.md).

### 3.2 Add/Remove Fields and the `+`/`-` Convention

Several field families use a `+` suffix to add a value and a `-` suffix to remove it. All such
fields support an optional `:danceId` qualifier that scopes the operation to a specific dance
rating rather than the song as a whole.

Field families that follow this pattern:

| Family         | Add field        | Remove field     | Extra behaviors                                              |
| -------------- | ---------------- | ---------------- | ------------------------------------------------------------ |
| Tags           | `Tag+`           | `Tag-`           | Categorized, pipe-delimited, `DeleteTag`                     |
| Comments       | `Comment+`       | `Comment-`       | —                                                            |
| Choreographer  | `Choreographer+` | `Choreographer-` | Dance-scoped only                                            |
| Step sheet URL | `StepSheetUrl+`  | `StepSheetUrl-`  | Dance-scoped only                                            |
| Pattern name   | `PatternName+`   | —                | Dance-scoped only                                            |
| Purchase IDs   | `Purchase:NN:Q`  | `Purchase-:NN:Q` | Album-indexed, one ID per property, see §3.6 for full rules  |

Comments, Choreographer, StepSheetUrl, and PatternName are covered in detail in §3.4. Tag-specific
behaviors are described below.

#### Tag Fields

Tags are key-value pairs stored as `value:Category`.

| Name        | Meaning                                                                          |
| ----------- | -------------------------------------------------------------------------------- |
| `Tag+`      | Add one or more tags to the song (or dance, when `danceId` qualifier is present) |
| `Tag-`      | Remove one or more tags from the song (or dance)                                 |
| `DeleteTag` | Curator-level hard-delete of a tag even if it was added by a later block         |

Tag values within a single property are pipe-delimited: `Pop:Music|Latin:Music|Uptempo:Other`.

**Tag categories:**

| Category | Used on | Meaning                                                                           |
| -------- | ------- | --------------------------------------------------------------------------------- |
| `Dance`  | Song    | Which dances the song is appropriate for (e.g., `Foxtrot:Dance`)                  |
| `Music`  | Song    | Musical genre (e.g., `Jazz:Music`, `Pop:Music`)                                   |
| `Other`  | Song    | General descriptors (e.g., `Instrumental:Other`, `2010s:Other`)                   |
| `Tempo`  | Song    | Meter tags (e.g., `4/4:Tempo`, `3/4:Tempo`)                                       |
| `Style`  | Dance   | Style family for a specific dance (e.g., `International:Style`, `American:Style`) |

Dance-scoped tags (qualifier present, e.g. `Tag+:CHA`) apply only to the `CHA` `DanceRating`
object, not to the song's global tag list.

### 3.3 Dance Rating Fields

| Name          | Value format                 | Meaning                                             |
| ------------- | ---------------------------- | --------------------------------------------------- |
| `DanceRating` | `{DanceId}{+\|-}{magnitude}` | Vote for/against a dance. Example: `CHA+1`, `FXT-1` |

Each `DanceRating` property is a **delta**: positive = vote for, negative = vote against. Deltas
accumulate; the net `Weight` on the `DanceRating` computed object is their sum. A dance rating
with `Weight <= 0` is soft-deleted (removed from the active list) when the log is replayed.

Standard delta magnitudes:

| Constant               | Value | Usage                           |
| ---------------------- | ----- | ------------------------------- |
| `DanceRatingCreate`    | 1     | Initial rating on song creation |
| `DanceRatingInitial`   | 1     | First vote by a user            |
| `DanceRatingIncrement` | 1     | Upvote                          |
| `DanceRatingDecrement` | -1    | Downvote                        |

### 3.4 Comment and Dance-Scoped Metadata Fields

These fields follow the same `+`/`-` add/remove convention introduced in §3.2. Like tags, all
support a `:danceId` qualifier. Unlike tags: each field is a single plain string value (not
pipe-delimited or categorized), and there is no `Delete*` hard-delete variant.

| Name             | C# constant                | Meaning                                                            |
| ---------------- | -------------------------- | ------------------------------------------------------------------ |
| `Comment+`       | `AddCommentField`          | Add a comment to the song, or to a specific dance (with qualifier) |
| `Comment-`       | `RemoveCommentField`       | Remove the most recent comment by the current user                 |
| `Choreographer+` | `AddChoreographerField`    | Add a choreographer name to a dance                                |
| `Choreographer-` | `RemoveChoreographerField` | Remove the choreographer from a dance                              |
| `StepSheetUrl+`  | `AddStepSheetUrlField`     | Add a step sheet URL to a dance                                    |
| `StepSheetUrl-`  | `RemoveStepSheetUrlField`  | Remove the step sheet URL from a dance                             |
| `PatternName+`   | `AddPatternNameField`      | Add the pattern/choreography name to a dance                       |

**Example** (line dance song with PTN dance rating):

```
DanceRating=PTN+1
Tag+=Pattern:Dance
Comment+:PTN=Boots on the Ground
Choreographer+:PTN=Tre Little (USA) - January 2025
StepSheetUrl+:PTN=https://www.copperknob.co.uk/stepsheets/4GPM8ZG/boots-on-the-ground-with-clacker-fan
```

The upload import (`DANCECOMMENT`, `CHOREOGRAPHER`, `STEPSHEETURL` CSV headers) always uses the
`+` form. The `-` form is available for future UX that removes or replaces these values.

### 3.5 User & Session Fields

These appear at the start of every edit block and establish attribution for the properties that follow.

| Name        | Value format                    | Meaning                                                                            |
| ----------- | ------------------------------- | ---------------------------------------------------------------------------------- |
| `User`      | `{username}` or `{username}\|P` | Identifies the author of the following properties. `\|P` marks a pseudo/proxy user |
| `UserProxy` | same as `User`                  | Variant used for some proxy scenarios (treated identically to `User` during load)  |
| `Time`      | parseable DateTime string       | Timestamp of the edit block                                                        |

### 3.6 Album Fields

Albums are indexed (`:00`, `:01`, …) and each album can have multiple related properties.

| Name                     | Value                   | Meaning                                                                    |
| ------------------------ | ----------------------- | -------------------------------------------------------------------------- |
| `Album:NN`               | Album name              | Name of the NN-th album                                                    |
| `Publisher:NN`           | Publisher name          | Label/publisher for album NN                                               |
| `Track:NN`               | int                     | Track number within album NN                                               |
| `Purchase:NN:qualifier`  | single service ID       | Adds one purchase ID. Qualifier identifies the service and purchase type   |
| `Purchase-:NN:qualifier` | single service ID       | Removes one purchase ID from the accumulated set for that slot             |
| `PromoteAlbum`           | album index             | Mark an album as the preferred display album                               |
| `OrderAlbums`            | comma-delimited indices | Override the display ordering of albums                                    |

#### Purchase accumulation semantics

Each `Purchase:NN:qualifier` property holds **exactly one ID**. Multiple properties with the
same `NN` and `qualifier` in the log are **additive** — all IDs accumulate into the in-memory
`AlbumDetails.Purchase[qualifier]` slot when the log is replayed by `BuildAlbumInfo`.

Services (Spotify in particular) periodically reissue different IDs for the same recording or
album. Recording every known ID allows all of them to be used for searchability while the
primary (first) ID is used for clickable links.

```
.Edit=
User=batch-s|P
Time=01/14/2016 22:04:36
Purchase:04:SS=7zj5ZTermM0LKglr0Gj1z0
.Edit=
User=batch-s|P
Time=08/04/2023 10:59:19
Purchase:04:SS=6mVvHypAxQT1wxpduZPUp2
```

After replaying both blocks, `AlbumDetails[4].Purchase["SS"]` contains both IDs
(`7zj5ZTermM0LKglr0Gj1z0,6mVvHypAxQT1wxpduZPUp2`). The first ID remains the primary link.

To remove a specific ID from the accumulated set, append a `Purchase-` block:

```
.Edit=
User=batch-s|P
Time=...
Purchase-:04:SS=7zj5ZTermM0LKglr0Gj1z0
```

An empty-value `Purchase:NN:qualifier=` (null remove) still clears the **entire** slot — this
is used by `PurchaseDiff` when a service type is removed altogether.

Purchase qualifiers combine a service code and purchase type code. Examples:

| Qualifier | Service      | Type             |
| --------- | ------------ | ---------------- |
| `AS`      | Amazon (`A`) | Song (`S`)       |
| `AD`      | Amazon (`A`) | Album/disc (`D`) |
| `IS`      | iTunes (`I`) | Song (`S`)       |
| `IA`      | iTunes (`I`) | Album (`A`)      |
| `SS`      | Spotify (`S`)| Song (`S`)       |
| `SA`      | Spotify (`S`)| Album (`A`)      |
| `RS`      | ISRC (`R`)   | Song (`S`)       |

#### Purchase id normalization

Each id is held in its service's canonical spelling, from `MusicService.NormalizeId`: ISRCs are
uppercased with hyphens and whitespace removed (`us-rc1-76-07839` → `USRC17607839`), and a bare
Amazon ASIN gets the `D:` prefix. Spotify ids are case-sensitive base62 and iTunes ids are numeric,
so both are left exactly as received. `SongProperty`'s `Name`/`Value` setters apply it to every
`Purchase`/`Purchase-` property, and `AlbumDetails` applies it to every id it adds or removes. A
log written with another spelling therefore loads as the canonical one, matches it in
`Purchase-` and duplicate checks, and is re-saved in that spelling. The `ServiceIds` index field
(`R:{isrc}` etc.) is filtered by exact match, so this is what lets an ISRC lookup find a song
whatever case Spotify returned the code in.

Rows that predate this (the 2026-11-01 snapshot had 2,265 lowercase or hyphenated ISRCs across
2,147 songs) are rewritten by `/Admin/SearchIndex/ReloadAllSongs`. `python -I scripts/song_snapshot.py
id-formats` against a fresh `/Admin/Backups/BackupIndex` export reports any non-canonical ids remaining.

### 3.7 User Preference Fields

These are per-user properties stored within an edit block attributed to the user.

| Name        | Value             | Meaning                                                             |
| ----------- | ----------------- | ------------------------------------------------------------------- |
| `Like`      | `true` or `false` | The current user's like/dislike flag for this song                  |
| `OwnerHash` | hex int           | Hash of the user's local file path — indicates the user owns a copy |

### 3.8 Command / Action Fields

Commands start with `.` and mark the beginning of an edit block. They are not preceded by `=` in
the raw stream if they have no value, though during serialization they use `Name=Value` format
with an empty value.

| Name            | Value                     | Meaning                                                                       |
| --------------- | ------------------------- | ----------------------------------------------------------------------------- |
| `.Create`       | empty, or a source GUID   | First creation of the song (a merge stamps it with the source song's GUID)    |
| `.Edit`         | empty, or a source GUID   | A subsequent edit (a merge stamps it with the source song's GUID)             |
| `.Delete`       | `true` or empty           | Marks the song as deleted; causes title and all scalars to be cleared on load |
| `.Undo`         | empty                     | Undo the most recent edit                                                     |
| `.Merge`        | semicolon-delimited GUIDs | Records that this song was merged from the listed source song IDs             |
| `.NoMerge`      | —                         | Prevents this song from being merged with others                              |
| `.Unmerge`      | semicolon-delimited GUIDs | Records that the listed sources were split back out of this merged song       |
| `.FailedLookup` | service char code(s)      | Records that a music-service lookup failed for the given service(s)           |

A merge can't stamp blocks whose value means something else (`.Merge`, `.NoMerge`,
`.FailedLookup`), so it adds `MergeSource={GUID}` after their `User`/`Time` instead. Loading
ignores it; unmerge uses it to give the block back to its source. `Song.GetAltids()` applies
`.Merge` and `.Unmerge` in log order. See [song-merge-algorithm](song-merge-algorithm.md)
§ Unmerging.

Pseudo-commands used only during serialization (never persisted in the primary log):

| Name                            | Meaning                                           |
| ------------------------------- | ------------------------------------------------- |
| `.NoSongId`                     | Serialize properties without the `SongId=` prefix |
| `.SerializeDeleted`             | Include even deleted (null-title) songs in output |
| `.Success`, `.Fail`, `.Message` | API response envelope (not part of song log)      |

---

## 4. Edit Block Structure

Properties are organized into **edit blocks**. Each block starts with a command property (`.Create`
or `.Edit`) followed immediately by `User` and `Time` (in either order). The rest of the block is
the payload for that edit.

```
.Create=  User=alice  Time=2024-01-15 14:30:00  Title=Summertime  Artist=Ella  Tempo=60.0  DanceRating=FXT+1  Tag+=Foxtrot:Dance  Tag+=Jazz:Music
.Edit=    User=bob    Time=2024-03-01 10:00:00   DanceRating=FXT+1  Tag+=Foxtrot:Dance
.Edit=    User=alice  Time=2024-03-05 09:15:00   Tempo=58.0
```

In the raw tab-delimited form, the fields above are tab-separated (whitespace shown above for
readability only).

**Valid header orders:**

- `.Command=` → `User=` → `Time=`
- `.Command=` → `Time=` → `User=`

Both orderings are accepted during load and are validated by `CheckHeader()` in `Song.cs`.

---

## 5. User Identity and User Types

Every edit block is attributed to a user. The `User` field value is `{username}` for real users and
`{username}|P` for pseudo/proxy users.

### 5.1 User Types

| Type           | Pattern                                    | Description                                                                                                  |
| -------------- | ------------------------------------------ | ------------------------------------------------------------------------------------------------------------ |
| Real user      | `alice`                                    | Confirmed human account                                                                                      |
| Pseudo / proxy | `ArthurMurrays\|P`                         | A dance-studio or other entity acting as a proxy for real users; votes are counted but displayed differently |
| `batch`        | `batch`                                    | The human-curated catalog import user. Not considered algorithmic                                            |
| `batch\|P`     | `batch\|P`                                 | Pseudo-flagged batch import. Has additional restrictions (see §5.3)                                          |
| Service import | `batch-s`, `batch-a`, `batch-i`, `batch-x` | Automated imports from Spotify, Amazon, iTunes, Xbox Music                                                   |
| Algorithmic    | `tempo-bot`                                | Automated tempo-correction bot                                                                               |

**Display names** (used in history views):

| UserName    | Displayed As     |
| ----------- | ---------------- |
| `batch`     | Anonymous Import |
| `batch-s`   | Spotify          |
| `batch-a`   | Amazon Music     |
| `batch-i`   | iTunes           |
| `batch-x`   | Xbox Music       |
| `batch-e`   | EchoNest         |
| `tempo-bot` | Tempo Bot        |

### 5.2 `IsPseudo` Flag

A user is _pseudo_ if their decorated name ends with `|P`. In `ApplicationUser`, this is
indicated by an email address at `@music4dance.net`. Pseudo users represent human votes proxied
through an organization (e.g. a dance school submitting votes on behalf of its students).

Key behaviors of pseudo users:

- **Scalar field suppression**: writes to scalar fields (`Title`, `Artist`, `Tempo`, etc.) by
  pseudo users are ignored if the field has already been set by a real user.
- **Visible in history**: `SongChange.isPseudo` is true, but pseudo users are _included_ in the
  default history view (`userChanges`). Only the `humanOnly` filter in
  `SongHistory.filterChanges` excludes batch/algorithmic users.
- **`|P` suffix in log**: Stored as `Alice|P` in the `User` property value.

### 5.3 Batch / Algorithmic Users

Batch and algorithmic users (`batch-*`, `tempo-bot`, `artist-bot`) are **excluded** from the
default `userChanges` history view and from the `humanOnly` history filter.

`artist-bot` writes only the `Artists` property, from the credit-splitting heuristic. It is created
on demand by **Admin -> Catalog Jobs -> Artists**, and the save hook that writes as it stays dormant until the
account exists - so deploying that code changes nothing until someone runs the batch.

`batch|P` is additionally considered "invalid" if it carries a `DanceRating` property
(`ChunkedSong.HasInvalidBatch()`). Dance ratings from `batch|P` blocks are removed during catalog
cleanup (`RemoveInvalidBatches()`). The rationale: vote weights should only come from real users
or legitimate service imports.

### 5.4 Decorated Name

The string stored in the `User` property is the _decorated name_:

```
realUser     → "alice"
pseudoUser   → "alice|P"
```

When properties are loaded, the `ModifiedRecord` constructor parses the `|P` flag:

```csharp
var parts = value.Split('|');
UserName = parts[0];           // "alice"
IsPseudo = parts[1] == "P";   // true
```

---

## 6. Computed Song Object

Replaying the property log produces the `Song` object:

| Property                            | Source                                                        | Notes                                            |
| ----------------------------------- | ------------------------------------------------------------- | ------------------------------------------------ |
| `SongId`                            | GUID stored separately or as `SongId=`                        | Immutable once assigned                          |
| `Title`                             | Last `Title` write by non-pseudo user                         | Falls back to last write by any user if none     |
| `Artist`                            | Same as Title                                                 |                                                  |
| `Tempo`                             | Same as Title                                                 | Decimal, stored as `F1`                          |
| `Length`                            | Same as Title                                                 | Seconds                                          |
| `Sample`                            | Same as Title                                                 | URL                                              |
| `Danceability`, `Energy`, `Valence` | Same as Title                                                 | Float, from EchoNest/Spotify                     |
| `Created`                           | First `Time` value in the log                                 |                                                  |
| `Modified`                          | Last `Time` value in the log                                  |                                                  |
| `Edited`                            | Last `Time` from a non-pseudo user                            | Tracks when a human last changed the song        |
| `DanceRatings`                      | Accumulated `DanceRating` deltas                              | Objects with `DanceId`, `Weight`, tags           |
| `ModifiedBy`                        | One `ModifiedRecord` per unique username                      | Contains `IsPseudo`, `Owned`, `Like`             |
| `Albums`                            | Grouped by index from `Album:NN`, `Track:NN`, `Purchase:NN:Q` | Rebuilt on every load                            |
| `SongProperties`                    | Raw log (all properties)                                      | The source of truth; everything above is derived |
| `TagSummary`                        | Built from `Tag+` / `Tag-` operations                         | Indexed tag sets by category                     |

### 6.1 Dance Rating Computation

- Each `DanceRating=DID+N` or `DanceRating=DID-N` property contributes a delta to the running
  total for dance `DID`.
- If the accumulated `Weight` drops to ≤ 0, the `DanceRating` is soft-deleted (removed from
  `DanceRatings` and a negative `Dance` tag is injected: `!DanceName:Dance`).
- Dance-scoped tags (`Tag+:CHA=International:Style`) are stored on the `DanceRating` object for
  `CHA`, not on the song-level `TagSummary`.

#### Per-User ±1 Net Vote Cap

When replaying the log, a **±1 net cap** is enforced per (user, dance) pair for all non-batch
users — this includes both real users and pseudo (`|P`) users. The cap prevents any single user
from contributing more than ±1 net to a dance's `Weight`.

**Exempt from the cap** (may accumulate any magnitude):

- Usernames starting with `batch` (bulk import accounts)
- `tempo-bot` (algorithmic tempo service)
- Null user (legacy/system records with no attributed author)

**Effect on raw property values**: The raw `SongProperties` log stores deltas exactly as written
(e.g., a raw value of `CHA+2` is possible if a user downvoted then upvoted the same dance,
producing intermediate deltas of `-1, +1, +1` in the log). The cap applies only during
computation of the in-memory `DanceRatings` list, not to the stored log entries.

**Why this matters for serialization**: When two rows with the same title/artist are merged via
`MergeRow`, the merge reads from the computed `DanceRatings` (cap-applied) rather than raw
properties. Serialized output from a merged song therefore reflects capped values.

### 6.2 `ModifiedRecord` and Ownership

`ModifiedRecord` accumulates per-user metadata across all edit blocks attributed to that user:

| Field       | Set by                        | Meaning                                              |
| ----------- | ----------------------------- | ---------------------------------------------------- |
| `UserName`  | `User` property               | Canonical username                                   |
| `IsPseudo`  | `\|P` suffix on `User` value  | Whether this is a proxy/pseudo user                  |
| `Owned`     | `OwnerHash` property          | Whether (and which) local file is owned by this user |
| `Like`      | `Like` property               | The user's like/dislike flag                         |
| `IsCreator` | Position in `ModifiedBy` list | `true` for the first entry (original creator)        |

### 6.3 Deleted Songs

A `.Delete=` property (or `.Delete=true`) in any block causes the song to be treated as deleted:
all scalar fields are cleared and `IsNull` returns `true`. A deleted song still has a log and a
GUID, allowing undeletion via `.Undo`.

---

## 7. Block-Level Operations

### 7.1 ChunkedSong

The `ChunkedSong` helper splits the flat property log into named `SongChunk` objects, one per
edit block. This is used for validation and for per-user analysis:

```csharp
var chunked = new ChunkedSong(song);
// chunked.Chunks     — all blocks in order
// chunked.UserChunks — dictionary keyed by decorated username
```

Each `SongChunk` exposes the command, user, timestamp, and payload properties of one block.

### 7.2 SongPropertyBlockParser

`SongPropertyBlockParser.ParseBlocks()` is a lower-level alternative used for date-range queries
and admin modifications. It returns `SongPropertyBlock` objects that preserve the action command,
user, timestamp, and a mutable property list for that block.

---

## 8. History Model

The `SongHistory` class (client-side TypeScript) provides a view over the same property log. It
groups properties into `SongChange` objects that represent one edit block each.

### 8.1 `SongChange`

| Field           | Meaning                                                                     |
| --------------- | --------------------------------------------------------------------------- |
| `action`        | The command name (without `.`), e.g. `"Create"`, `"Edit"`                   |
| `user`          | Decorated username (e.g. `"alice"` or `"ArthurMurrays\|P"` if pseudo)       |
| `date`          | Block timestamp                                                             |
| `properties`    | Payload properties (excludes command, user, time)                           |
| `isBatch`       | `true` when `user === "batch\|P"` or `user.startsWith("batch-")`            |
| `isPseudo`      | `true` when the user value contains `\|P` (pseudo/proxy account)            |
| `isAlgorithmic` | `true` when `user` is one of the known service/bot names (`tempo-bot` etc.) |

### 8.2 History Filters

| Getter             | Includes                                                        |
| ------------------ | --------------------------------------------------------------- |
| `userChanges`      | Human and pseudo users only; excludes `batch-*` and `tempo-bot` |
| `inclusiveChanges` | All users (human, pseudo, batch, algorithmic)                   |
| `systemTagKeys`    | Tag keys whose last modification was by a non-human user        |

### 8.3 TypeScript vs. C# Property Names

TypeScript uses camelCase (`PropertyType` enum), C# uses PascalCase constants (`Song.UserField`).
They map to the same string values:

| TypeScript `PropertyType` | C# `Song.*` constant       | String value       |
| ------------------------- | -------------------------- | ------------------ |
| `userField`               | `UserField`                | `"User"`           |
| `timeField`               | `TimeField`                | `"Time"`           |
| `titleField`              | `TitleField`               | `"Title"`          |
| `artistField`             | `ArtistField`              | `"Artist"`         |
| `tempoField`              | `TempoField`               | `"Tempo"`          |
| `lengthField`             | `LengthField`              | `"Length"`         |
| `addedTags`               | `AddedTags`                | `"Tag+"`           |
| `removedTags`             | `RemovedTags`              | `"Tag-"`           |
| —                         | `PurchaseField`            | `"Purchase"`       |
| —                         | `RemovedPurchaseField`     | `"Purchase-"`      |
| `danceRatingField`        | `DanceRatingField`         | `"DanceRating"`    |
| `likeTag`                 | `LikeTag`                  | `"Like"`           |
| `userProxy`               | `UserProxy`                | `"UserProxy"`      |
| `createCommand`           | `CreateCommand`            | `".Create"`        |
| `editCommand`             | `EditCommand`              | `".Edit"`          |
| `deleteCommand`           | `DeleteCommand`            | `".Delete"`        |
| `mergeCommand`            | `MergeCommand`             | `".Merge"`         |
| `noMergeCommand`          | `NoMergeCommand`           | `".NoMerge"`       |
| `unmergeCommand`          | `UnmergeCommand`           | `".Unmerge"`       |
| —                         | `MergeSourceField`         | `"MergeSource"`    |
| `addCommentField`         | `AddCommentField`          | `"Comment+"`       |
| `removeCommentField`      | `RemoveCommentField`       | `"Comment-"` (misspelled `"Commnent-"` in TypeScript, see [§13](#13-future-improvements)) |
| —                         | `AddChoreographerField`    | `"Choreographer+"` |
| —                         | `RemoveChoreographerField` | `"Choreographer-"` |
| —                         | `AddStepSheetUrlField`     | `"StepSheetUrl+"`  |
| —                         | `RemoveStepSheetUrlField`  | `"StepSheetUrl-"`  |
| `ownerHash`               | `OwnerHash`                | `"OwnerHash"`      |

---

## 9. Annotated Examples

### 9.1 Simple Song Creation

```
SongId={guid}
.Create=
User=alice
Time=01/15/2024 2:30:00 PM
Title=Summertime
Artist=Ella Fitzgerald
Tempo=60.0
DanceRating=FXT+1
Tag+=Foxtrot:Dance
Tag+=Jazz:Music
Tag+=4/4:Tempo
```

### 9.2 Edit by a Second User

```
...continuation of §9.1...
.Edit=
User=bob
Time=03/01/2024 10:00:00 AM
DanceRating=FXT+1
Tag+=Foxtrot:Dance
```

### 9.3 Service Import + Human Edit (Pseudo User)

```
.Create=
User=alice
Time=01/15/2024 2:30:00 PM
Like=true
.Edit=
User=batch-s
Time=01/15/2024 2:30:00 PM
Title=Summertime
Artist=Ella Fitzgerald
Album:00=Ella & Louis
Track:00=3
Purchase:00:AS=B00123456
```

Here `batch-s` (Spotify) imports metadata. If `alice` later edits `Title`, the human value wins
because `batch-s` is algorithmic (pseudo by email convention) and the bot override rule applies.

### 9.4 Style-Family Vote (Dance Families Feature)

```
.Edit=
User=charlie
Time=04/10/2024 9:00:00 AM
DanceRating=CHA+1
Tag+=Cha Cha:Dance
Tag+:CHA=American:Style|International:Style
```

The `Tag+:CHA=American:Style|International:Style` property adds style-family tags scoped
specifically to the Cha Cha dance rating for this user's vote. The dance rating itself (`CHA+1`)
remains dance-level — it contributes to the total Cha Cha vote count regardless of style family.

### 9.5 Proxy (Pseudo) User Vote

```
.Edit=
User=ArthurMurrays|P
Time=07/30/2023 9:48:04 AM
DanceRating=CHA+1
Tag+=Cha Cha:Dance
Tag+:CHA=American:Style
```

The `|P` suffix marks this as a proxy vote from the Arthur Murray dance studio organization. The
vote counts toward the global dance rating. In the history UI, this appears under `userChanges`
(not filtered out) but `SongChange.isPseudo === true`.

---

## 10. Validation Invariants

The following are enforced by `Song.CheckPropertiesInternal()`:

1. Every `.Create` or `.Edit` block must be followed immediately by `User` and `Time` (in either order).
2. Dance rating deltas must have magnitude 1 or 2 (values `+1`, `-1`, `+2`, `-2`).
3. No `DanceRating` on a song-level `batch|P` block (that is a corrupt import).
4. No genre (`:Music`) tags directly on a `DanceRating` — those belong on the song level.
5. No competition group IDs (e.g. `SWG`, `FXT`) as actual dance ratings — only individual dance types.

---

## 11. Azure Search Storage Compression

The property log described in §1–§10 is the canonical format everywhere — SQL storage, admin
preview, `ChunkedSong`, the upload pipeline. The **Azure Search index** stores an additional,
conditionally-compressed encoding of the same log in its `Properties` field, because
heavily-reprocessed songs can produce logs large enough to exceed the field's size limit (the
largest real record observed is 58,590 bytes — one song reprocessed hundreds of times by the
automated import pipeline).

Compression is deliberately **not** applied to every record — only to the rare oversized one. See
§11.2 for why: an earlier version of this feature compressed unconditionally with a trained Zstd
dictionary, and measurably made total index storage *worse*, not better.

### 11.1 Wire Format

`m4dModels/SongPropertyCompression.cs` compresses with **Brotli** (`System.IO.Compression`, built
into .NET — no third-party package), then Base64-encodes the result. There's no custom framing
beyond that: no version byte, no length prefix — `BrotliStream` decompresses by reading until the
stream ends, so the original length never needs to be recorded.

**Only records over `CompressionThreshold` (10,000 chars) are compressed at all**; everything else
is written and stored as plain text, unchanged. The threshold was picked from a corpus-wide
line-length distribution (`scripts/line-length-stats.ps1` against a fresh index export) — a cutoff
comfortably below the field's hard size limit and above all but a small tail of records.

**Detecting compressed vs. plain-text values**: a plain-text value — whether it predates
compression entirely or is simply under the size threshold — is recognized by its `.Create=`,
`.Edit=`, or `.Merge=` prefix — the start of a real edit block per §4. All three prefixes must be
checked; a `.Create=`/`.Merge=`-only check misses records whose log happens to start with `.Edit=`
(roughly 0.07% of the corpus, from logs with no surviving create/merge entry). Anything not
matching one of those prefixes is treated as Base64+Brotli.

**Integration points** (`m4dModels/SongIndex.cs`): compress in `DocumentFromSong` (write path);
decompress in `CreateSong` and the streaming-export change-feed enumerator (both read paths).
`SongProperty.Serialize`/`.Load` themselves are untouched — they're shared with SQL storage, admin
preview, and `ChunkedSong`, none of which should ever see compressed text.

### 11.2 Why Gated on Size, Not Applied to Every Record

Azure Search's own index storage (Lucene-based) already block-compresses stored fields *across
many documents together* — grouping documents into blocks and compressing each block jointly, so it
naturally captures cross-record redundancy for free. This corpus has a lot of that redundancy: the
literal `User=batch-s|P` alone appears in **86.7% of all 103,627 corpus lines**, because nearly
every song has been touched by the automated Spotify-import enrichment pipeline stage at some point
in its edit history (per §5.1). Shared field names, shared tag vocabularies, and the common
Spotify-preview-URL prefix add more of the same.

Compressing every record individually — even with a dictionary trained to mimic that shared
vocabulary — defeats this: the per-record compressed output is high-entropy, so (a) it no longer
carries the cross-record redundancy Lucene's block compression would otherwise have found and
eliminated, and (b) Lucene can't meaningfully compress already-compressed bytes a second time. On
top of that, Base64 encoding taxes whatever's left by ~33%. Measured in production: turning on
unconditional per-record compression roughly **doubled** total index storage instead of shrinking
it, despite the per-record Zstd ratio looking good (2.2–2.33x) in isolation — Lucene had simply been
doing better than that already, for free, on the plain text.

The fix is to only compress the rare record actually at risk of the field's size limit. Those
records are large, one-off anomalies rather than typical corpus content, so compressing them
individually isn't competing with Lucene's cross-record compression the way compressing *every*
record was — and it's the only thing this feature ever needed to solve in the first place.

### 11.3 Full Reindex (Picking Up a Format Change on Every Row)

`DocumentFromSong` only recompresses a row when it's next written, so a rollout of a
format/threshold change doesn't retroactively touch rows that haven't been edited since. To force
every row through the write path — e.g. to validate the current format against a full-size index
before shipping — use the existing backup/restore round trip rather than
`SongController.BatchReloadSongs` (`BatchProcess` streams via `StreamAll`, which pages with `$skip`
and hits Azure Search's hard 100,000-row `$skip` limit on any index past that size):

1. **`/Admin/Backups/BackupIndex`** (`BackupsController.BackupIndex`) streams the whole index to a text file
   using `BackupIndexStreamingAsync`'s composite key-set pagination (`Modified desc, SongId desc`
   with filters, not `$skip`) — no row-count limit. Each line is decompressed back to the canonical
   plain-text property log via `SongPropertyCompression.Decompress`.
2. **`/Admin/Backups/LoadIndex`** (`BackupsController.LoadIndex`, the "Load an index" form on the Backup &
   Restore page, `/Admin/Backups`) re-uploads that file with `Song.Create` + `UploadIndex`, which calls
   `DocumentFromSong` — and therefore `SongPropertyCompression.Compress` — for every row.

Point this at `SongIndexTest` (the "Reload the Index" form's `SongIndexTest` submit button) to
validate the compressed format end-to-end without touching production.

**Comparing against the uncompressed format:** `SongPropertyCompression.Enabled` (default `true`)
gates the write path only — reads already auto-detect compressed vs. plain text via the prefix
check in `IsCompressed`, so toggling it never breaks reads either way. It's driven by the
`FeatureManagement:SongPropertyCompression` config value, set from `Program.cs` at startup (not
re-checked per request). The `m4d-vite-no-compression` launch profile
(`FeatureManagement__SongPropertyCompression=false`) runs the app with it off, so the same
backup/`LoadIndex` round trip against `SongIndexTest` can be repeated with compression disabled for
an apples-to-apples comparison.

The flag also has a `true` default in the base `m4d/appsettings.json` `FeatureManagement` section
(unlike the other flags in `m4d.Utilities.FeatureFlags`, which have no base-config entry and rely
entirely on Azure App Configuration in Production). This is what makes it enumerable by
`IFeatureManager.GetFeatureNamesAsync()` — and therefore visible in the Features list on
`/Admin/Diagnostics` — in every environment, even before/without a corresponding Feature Flag being
added in Azure App Configuration's Feature Manager. If one is added there later, it takes precedence
(Azure App Configuration is registered after the base config in `Program.cs`) and this entry becomes
purely a fallback.

---

## 12. Related On-Disk Snapshot Formats

Two files package many of the per-song logs described above into one document. Both were read and
written by a 2026-08-23 one-off migration (`local/scripts/backfill-test-isrc.js`, not committed —
`local/` is gitignored) that backfilled ISRC data into the older test fixture; the format
differences below are exactly what that script had to reconcile, and are the reason this section
exists.

### 12.1 Contributor Test Fixture (`m4dModels.Sandbox/TestData/dancestatistics.txt`)

This file is the embedded, already-public, PII-cleaned dataset behind the no-external-service
sandbox host (`m4d.Sandbox`) and the L0/L1 contributor rungs — see
[contributor-test-environments.md](../dev-testing/contributor-test-environments.md). It is committed to the repo
and deserializes as a `DanceStatsInstance` (`m4dModels/DanceStatsInstance.cs`, `[JsonConstructor]`),
via Newtonsoft.Json, camelCased:

```json
{
  "dances": [ /* DanceStats — per-dance song counts, tag summaries, top song IDs, etc. */ ],
  "groups": [ /* DanceStats — dance-family groupings (e.g. all Waltzes) */ ],
  "cachedSongs": [ /* string[] — one full serialized song log per entry, see below */ ],
  "tagGroups": [ /* TagGroup — the site-wide tag vocabulary */ ]
}
```

**`cachedSongs`** is the field this section is about: a JSON array of strings, each one a complete
song produced by `Song.ToString()` (via `SongCache.Serialize()`, `m4dModels/SongCache.cs`) — i.e.
exactly the §1.1 wire format, `SongId={guid}\t<tab-delimited properties>`. Real per-song edit
history, not synthetic data: titles, artists, tempos, tags, dance ratings, purchase IDs, and user
attribution (with usernames replaced by pseudonyms like `UserG|P`) all come from production. As of
2026-08-23 there are 399 entries.

**Two independent, differently-scoped consumers read this same array:**

| Consumer | What it does with `cachedSongs` |
| --- | --- |
| `LocalDanceStatsFileManager.GetStats()` (`m4dModels.Sandbox`) | Parses the file, then **discards** `cachedSongs` (replaces it with `[]`) before handing the JSON to `DanceStatsManager` — the per-dance top-songs cache starts empty every run |
| `SandboxServiceFactory.LoadCachedSongs()` (`m4dModels.Sandbox`) | Parses the file _independently_ and feeds every entry through `Song.Create(raw, dms)` — this is what actually seeds the sandbox's in-memory song database on startup (`m4d.Sandbox/Program.cs`, `SeedSongs`) |

So editing `cachedSongs` by hand (or by script) changes what songs exist in a freshly-started
sandbox instance, but has no effect on the dance/tag statistics shown in that same sandbox — those
come from `dances`/`groups`/`tagGroups`, computed once in production and frozen into the file.

**GUID formatting — braces.** `Song.ToString()` serializes via `SongId.ToString("B")`
(`m4dModels/Song.cs`, `Serialize(string[], string)`), which renders the GUID with braces:
`SongId={b8021347-433d-4607-99b5-33fe2184e655}`. This differs from the production index backup
(§12.2), which has no braces — see the comparison below.

### 12.2 Production Search Index Backup (`/Admin/Backups/BackupIndex`, `local/index-{yyyy}-{MM}-{dd}.txt`)

Generated by `BackupsController.BackupIndex` → `SongIndex.BackupIndexStreamingAsync` (see
[index-backup-streaming.md](../search/index-backup-streaming.md) for the streaming/pagination architecture).
**Not** committed to the repo — it's a manually-triggered export a developer downloads to `local/`
for one-off analysis or migration, like the 2026-08-23 ISRC backfill this section documents.

Despite living beside `BackupDatabase` in `BackupsController`, this is a search
index export, not a SQL database dump — `BackupDatabase` has no song section (its old `songs`
parameter was dead code and has been removed), so a `backup-{yyyy}-{MM}-{dd}.txt` from that endpoint
contains **users, dances, tags, playlists, and searches, but no song data at all**. If you're
looking for production song data (ISRC, purchase IDs, tags, ratings, full edit history), the index
backup is the only file that has it — the SQL "database" backup does not.

**Format:** plain text, one song per line (103,909 lines as of 2026-08-23 — the corpus size cited
in §11.2). Each line is `Song.Serialize(id, properties)` (`m4dModels/Song.cs`, the **static**
overload) called with the Azure Search document's raw `SongId` field string and its properties
already run through `SongPropertyCompression.Decompress` — so every line is plain, uncompressed §1
wire format regardless of whether that row happened to be stored compressed in the index (§11).
Line ordering follows the backup's `(Modified desc, SongId desc)` key-set pagination, not any
song-relevant order.

**GUID formatting — no braces.** The `SongId` field on the Azure Search document is written from
`song.SongId.ToString()` with no format specifier (`SongIndex.cs`, `DocumentFromSong`) — the
default `"D"` format, no braces. A line looks like (tabs shown as spaces for readability, as in §1.1):

```text
SongId=6a85cd4e-2981-4017-b433-cfdacd443d0a  .Create=  User=RosarioAlcantar|P  Time=08/23/2026 09:07:48  Title=Con Paso Fino  ...
```

**Querying it:** `scripts/song_snapshot.py` loads the newest `local/index-*.txt`, replays each line
into scalars and albums/purchase ids (a Python subset of `Song.Load` / `Song.BuildAlbumInfo`), and
runs a named query against the whole catalog — e.g. `python -I scripts/song_snapshot.py
duplicate-ids` lists Spotify/iTunes/Amazon/ISRC ids held by more than one song, and `id-formats`
lists ids not in their canonical spelling (§3.6). Add new catalog
questions there as further queries rather than as one-off scripts.

### 12.3 Reconciling the Two When Matching by SongId

Both files use the exact same per-song wire format (§1) and both round-trip through `Guid.TryParse`
without incident — `Song.TryParseId` (`m4dModels/Song.cs`) accepts either braced or unbraced input,
and `Song.BuildAlbumInfo` (`m4dModels/Song.cs`) keys albums/purchases by the **numeric** value of
their `:NN` index, so e.g. `Album:0` and `Album:00` denote the same slot regardless of digit
padding. Nothing breaks if the two are round-tripped through the app.

But a script comparing the two files textually — matching songs between a sandbox fixture (§12.1)
and a production export (§12.2) by `SongId`, as the ISRC backfill did — must normalize both: strip
`{}` and lowercase before comparing GUIDs, and compare `:NN` album/purchase indices as integers, not
as substrings. `local/scripts/backfill-test-isrc.js` has a working reference implementation of both
normalizations if a similar migration is needed again.

## 13. Future improvements

### One replay, tested on both sides

The log is replayed twice: by `Song.LoadProperties` on the server, for the search index, and by
`Song.loadProperties` in `Song.ts`, for what the page shows. Where they differ, a page can show votes
or tags that search doesn't agree with. Only artists (`artists-replay-cases.json`) and trimmed albums
(`album-trim-cases.json`) have cases that both test suites run.

On 2027-01-01 the server's history was replayed by both, for the 399 songs in the sandbox data (§12.1)
and 1,500 made-up logs. 307 of the 399 real songs came out the same. Another 70 differ only in
`Sample`, where the server keeps the `.` that marks a missing one, and the client treats it as none.
The rest differ in tags (the first row below). No real song differed in its votes.

| Log | Server | Client |
| --- | --- | --- |
| A dance's votes drop to 0 (22 of the 399 songs) | Removes the song's `Dance` tags for it | Keeps the tags |
| A dance's first votes are against it, then some are for it | Counts all of them | Ignores those before the first vote for it, so it shows too many |
| `.Delete=` with no value | Deleted (§6.3) | Not deleted |
| `.Delete=false` | Not deleted | Deleted |
| A comment by a pseudo user | By `bob` | By `bob\|P` |
| `DeleteTag` for a dance the song doesn't have | Ignores it | Throws |
| `Tempo=.` | 0 | None |
| `Comment-` | Removes the comment | Ignores it: the name is misspelled `Commnent-`. Nothing writes this field today |

To do, in this order:

1. Add `song-replay-cases.json` beside the other two, with a log and the song it should give, and a
   case for each row above.
2. Fix the rows. Start with the votes and `.Delete`. The leftover `Dance` tags don't show in the song
   page's list of dances, which skips a dance without a rating, but `Song.explicitDanceIds` still
   includes it, so the Add Dance list treats the dance as already on the song.
3. Share the field names, which are written out in both languages (§8.3), or test that they match.

This is separate from the [search builder plan](../plans/search-builder.md), which does the same for
search filters. The two share no code, and neither waits for the other.
