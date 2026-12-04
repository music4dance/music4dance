# Genre Tag Quality: Artist-Level and Seasonal Bleed

**Type:** Plan
**Status:** Partially implemented: mixes soft deleted, Spotify genre fetching removed, seasonal tag cleanup run on production (2026-11-29); Apple-side work (C) and the broader Spotify decision (B3–B5) open
**Last verified:** 2026-11-29 (analysis of the 2026-11-23 index export; code references checked)
**Code:** `m4dModels/SeasonalTagCleanup.cs`, `m4d/Areas/Admin/Controllers/CatalogJobsController.cs` (`SeasonalCleanup`), `m4dModels/ITunesService.cs` (`ParseAppleMusicSong`),
`m4d/Utilities/MusicServiceManager.cs` (`UpdateMusicServiceFromTrack`), `m4d/Controllers/PlayListController.cs`
(`UpdateBatch`, `UpdateSongsFromSpotify`), `m4dModels/SongFilter.cs` (custom search `holiday`)

Genre (`:Music`) tags are often broader than the song. The suspicion was that Spotify, which
attaches genres to artists rather than to songs, spreads one artist's genres, including "Christmas"
from a single holiday album, over everything that artist recorded. This plan checks that against
the data, finds a second and larger source of seasonal mis-tagging, and lays out options.

## Decided and done (2026-11-29)

- **Seasonal playlists people built stay as they are**, imported all year. The owner confirmed
  their seasonal tags are intentional, and a human choosing the songs is better evidence than a
  title-and-album word check. So no season windows (A1) and no corroboration rule (A3) for them,
  and the cleanup doesn't touch their tags.
- **Spotify-generated mixes are backed out (A2).** The three rows are soft deleted with SQL, so
  the daily import skips them (no code change; a new mix could still be added). See [spotify-playlist-automation](../music-services/spotify-playlist-automation.md).
- **Spotify genres are confirmed deprecated (B1).** Fetching them is removed. See
  [music-service-api-calls](../music-services/music-service-api-calls.md#spotify-genres-no-longer-fetched).
- **Cleanup (B2, and A4 for the mixes only)** is the seasonal tag cleanup batch, described in
  [bulk-operations](../users-admin/bulk-operations.md#seasonal-tag-cleanup). Run it Report-first.
- Still to do by hand (A5): correct the misspelled `Chirstmas:Other` on the 13 Arthur Murray
  Carmichael Disney and holiday playlists, keeping their tags. The owner chose to keep Holiday and
  Disney on them. A SQL `REPLACE` on `PlayLists.Data1` fixes future imports, and a
  `BatchAdminModify` `ReplaceValue` on `Tag+` (`Chirstmas:Other` to `Christmas:Other`) fixes the
  240 songs already tagged.

The rest of this plan is the analysis and the options still open.

How tags, tag rings and the index fields work is in [tag-system](../songs/tag-system.md). How the
property log records who added a tag is in [song-internal-format](../songs/song-internal-format.md).

## Summary

- **Confirmed, but smaller than expected for holidays.** Spotify's artist genres do spread over
  every song by that artist. About 205 songs carry a Spotify "Christmas" genre with nothing in the
  title or album to support it: Sinatra, Bublé, Ella Fitzgerald, Tony Bennett, Nat King Cole,
  Brian Setzer, Mariah Carey and others. Apple disagrees on 194 of them. These are core Foxtrot
  and swing artists, so the errors show up where people look.
- **The broad-genre problem is real and wide.** Spotify gave 2 or more genres to 75% of the songs
  it tagged, and 10 or more to 2,561 songs. It contributed 3,006 distinct genre labels; Apple
  contributed 308. On songs that have both, Spotify adds a genre family that Apple doesn't support
  70% of the time, and the two share no family at all 15% of the time.
- **Spotify stopped supplying genres in June 2026.** Spotify genre tags arrived at 300–1,000 a
  month through May 2026, then 0–15 a month. That is consistent with Spotify marking artist
  `genres` deprecated and removing it for Development Mode apps in its February–March 2026 Web
  API changes. Not yet confirmed against the live API with our app. Since June, Apple (`batch-i`)
  has been the only active genre source. So the Spotify problem is **legacy data**, not an
  ongoing leak.
- **The bigger seasonal leak is playlist tags, not genres.** About 216 `SongsFromSpotify`
  playlists carry `Holiday:Other`, `Halloween:Other` or `Christmas:Other`. Every song they import
  gets those tags, and the daily `UpdatePlaylists` job reads them year round. Three Spotify-generated
  Halloween mixes (Salsa, Bachata and a general one) alone tagged about 830 songs with no Halloween
  signal, many of them added in November–January.
- **Apple has its own, smaller version.** Apple's genre is per album, so a song matched to a
  compilation inherits the compilation's genre, for example Diana Ross "You Keep Me Hangin' On"
  tagged "Holiday".

## Method

The 2026-11-23 index export (`local/index-2026-11-23.txt`, 102,995 songs) was parsed in full.
Every `Tag+`, `Tag-` and `DeleteTag` was replayed per user. Each surviving song-level `:Music` tag
was attributed to the user that added it: `batch-s` Spotify, `batch-i` iTunes/Apple, `batch-a`
Amazon, `batch-x` Xbox, and everyone else. Playlist tags were attributed through the playlist
owner and the `Playlist=` property. The playlist configuration came from the playlist table of
`local/backup-2026-11-23.txt`. The analysis scripts are kept, uncommitted, in `local/genre-analysis/`.

A "holiday signal" means the title or an album name matches a list of holiday words (Christmas,
Santa, snow, Navidad, and so on); "Halloween signal" is the same with a spooky word list. These
lists are rough. They miss real holiday songs ("O Holy Night", "Mrs. Claus") and real Halloween
ones ("Pink Elephants On Parade"). So "no signal" counts are an **upper bound** on wrong tags,
except where the examples show the songs plainly aren't seasonal (the Spotify artist list and the
Spotify mixes).

Genre "families" (pop, rock, jazz, latin, holiday, …) map each label to a coarse group by
keyword, so Spotify's fine-grained labels can be compared with Apple's coarse ones. It's a
heuristic. "Dance Pop" counts as both pop and electronic, for example, which inflates Spotify's
extra families. Treat those numbers as indicative.

## Findings

### Where genre tags come from

| Source | Songs with a current genre tag from it | Distinct labels | Songs with exactly 1 | Active in 2026 |
| --- | --- | --- | --- | --- |
| iTunes / Apple Music (`batch-i`) | 75,192 | 308 | 81% | Yes, 125–500 songs a month |
| Spotify (`batch-s`) | 42,863 | 3,006 | 25% | Until May 2026; 0–15 a month since June |
| Amazon (`batch-a`) | 39,147 | 119 | 79% | No (last in 2020) |
| Xbox (`batch-x`) | 17,032 | 17 | 78% | No (last in 2017) |
| `batch` and people | about 4,500 | — | — | Rarely |

- 89,821 songs (87%) have at least one genre tag, and 13,174 have none. Of the songs with none,
  only 30 have an iTunes id and 5,357 have an ISRC.
- 2,595 songs get their genre **only** from Spotify. 2,570 of them have an ISRC and 68 an iTunes id.
- Almost every song with an iTunes id already has an Apple genre: 75,259 songs with an id, 75,192
  with an Apple genre.

So the starting assumption that Spotify is the main source isn't quite right. Apple is the largest
source and, since June, the only one still running. Spotify is the *broadest* source: the most
labels per song, and the only one that mixes several artists' genres together.

### How Spotify builds genres

`SpotifyService.BuildGenres` (removed 2026-11-29) unioned the album's genres, which Spotify left
empty for years, with the genres of **every credited artist**. A track by A featuring B gets both artists' full genre
lists. Nothing on the track itself narrows it down. Spotify genres per song:

| Spotify genres on the song | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | 10+ |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Songs | 10,670 | 8,141 | 5,773 | 4,715 | 3,581 | 2,723 | 2,172 | 1,490 | 1,037 | 2,561 |

Per artist (1,071 artists with at least 8 Spotify-tagged songs), the artist's most common Spotify
set covers a median 46% of their songs. It isn't 100% because featured artists add their own
genres, and Spotify's genre list for an artist changed across the years songs were fetched. On
the same artists' songs Apple gives a median of 4 distinct genres. Examples:

| Artist | Songs | Spotify genres on every song | Apple genres across their songs |
| --- | --- | --- | --- |
| B.B. King | 170 | Blues, Blues Rock, Classic Rock, Electric Blues, Jazz Blues, Soul Blues, Traditional Blues | Blues 116, Holiday 6, Jazz 3, Soundtrack 3 |
| Benny Goodman | 57 | Adult Standards, Big Band, Jazz, Jazz Clarinet, Swing, Vintage Jazz, Vocal Jazz | Jazz 27, Pop 10, Big Band 6, Soundtrack 6 |
| Elvis Presley | 126 | Rock And Roll, Rockabilly | Rock 82, Pop 46, Oldies 22, Soundtrack 13, Country 7, Holiday 6 |
| Ray Charles | 74 | Soul, Soul Blues, Vocal Jazz | R&B/Soul 59, Blues 23, Rock 13, Pop 11, Jazz 9 |

On songs that carry both a Spotify and an Apple genre (35,050 comparable), Spotify adds:

| Genre families Spotify adds beyond Apple's | 0 | 1 | 2 | 3 | 4+ |
| --- | --- | --- | --- | --- | --- |
| Songs | 10,555 | 12,729 | 7,345 | 3,186 | 1,235 |

The families Spotify most often adds are pop (8,059), rock (6,464), electronic (5,671), latin
(3,248), R&B (3,105), hip hop (3,062) and jazz (2,725). On 5,378 songs (15%) Spotify and Apple
share no family at all.

### Holiday genres

3,996 songs carry a holiday-type genre ("Holiday", "Christmas", "Christmas Pop", …). Sources:
Apple 3,569, Amazon 1,013, Spotify 336. Most are right, and 3,401 have a holiday word in the
title or album.

**Spotify, artist bleed.** 205 of the 336 Spotify holiday tags have no holiday signal, and Apple's
genre for the same song disagrees on 194. By artist: Frank Sinatra 19, Michael Bublé 17, Ella
Fitzgerald 14, Tony Bennett 13, Kelly Clarkson 8, The Brian Setzer Orchestra 7, The Puppini Sisters
7, José Feliciano 7, Nat King Cole 6, Dean Martin 5, Mariah Carey 5. Typical songs: "New York, New
York", "Mack the Knife", "Jump Jive An' Wail", "Witchcraft", "One Sweet Day", "Something Stupid",
"Unforgettable". This is exactly the suspected pattern. It's limited to artists Spotify had
labeled "Christmas", since Spotify only rarely gave an artist a holiday genre.

**Apple, album bleed.** 390 Apple or Amazon holiday tags have no holiday signal. Many are real
holiday songs the word list misses ("O Holy Night", "Mrs. Claus", "Fairytale of New York"). The
rest come from compilations or seasonal albums: Diana Ross "You Keep Me Hangin' On", Kenny Rogers
"Through The Years" from *Mothers Day With Love*, DJ Jazzy Jeff "A Nightmare on My Street" from a
Halloween compilation tagged Holiday. Apple's per-song genre usually inherits the album's, and a
song matched to several iTunes albums collects each album's genre: 19% of Apple-tagged songs have
2 or more Apple genres.

**User-visible effect.** The Holiday Music custom search (`customsearch?name=holiday`,
`SongFilter`) matches `OtherTags` Holiday **or** `GenreTags` Christmas/Holiday, minus anything
tagged Halloween. It returns 6,109 songs. 715 match only through a genre tag, and 278 of those
have no holiday signal. The Spotify artist bleed lands here.

### Seasonal playlist tags

`SongsFromSpotify` playlists carry a tag list that `UpdateSongsFromSpotify` adds to every song it
imports from them. 216 such playlists carry a seasonal tag. Halloween playlists are configured with
both `Holiday:Other` and `Halloween:Other`.

| | Songs tagged | Only from a playlist | Of those, no title/album signal |
| --- | --- | --- | --- |
| `Holiday:Other` | 7,859 | 3,438 | 1,984 (2,465 Holiday songs are also Halloween) |
| `Halloween:Other` | 2,576 | 1,775 | 1,131 |

The trouble is concentrated in **Spotify-generated mixes**. This is inferred from the
`37i9dQZF1E…` id pattern and from how their contents drift.

| Playlist | Tags | Songs imported | No signal | Recent examples |
| --- | --- | --- | --- | --- |
| `37i9dQZF1EIcY8WwUzNDIY` | Holiday, Halloween | 579 | 385 | Doechii "Alter Ego"; a Samba from Ballroom Orchestra |
| `37i9dQZF1EIeRKJAe2Op7g` (Salsa) | Holiday, Halloween | 363 | 302 | Barrio Fino Orquesta, many tracks, Nov 2025 |
| `37i9dQZF1EIfX2pItkYYxh` (Bachata) | Holiday, Halloween | 176 | 148 | Akai Rojas "Buscaré", 2026-11-23; Juan Luis Guerra, January 2026 |

Spotify editorial Christmas lists (`37i9dQZF1DX…`) are mostly clean, around 10–20% no signal and
many of those real. They still change: Norah Jones "April's Gone" came in from *New Holiday Music*
in October 2026. Playlists people built themselves are nearly all clean.

Timing matters. Of the songs tagged Halloween by a playlist, those added November through January
are 82 with a signal against 390 without. Songs added in October are about even. The
`UpdatePlaylists` Logic App refreshes every `SongsFromSpotify` playlist daily, all year, so the
seasonal mixes keep adding whatever Spotify puts in them after the season.

Smaller configuration problems found along the way:

- A set of Disney playlists carries `Chirstmas:Other` (misspelled) plus `Holiday:Other`, so songs
  such as "Let It Go" and "The Bare Necessities" are tagged Holiday.
- Because Halloween lists add `Holiday:Other`, the holiday search has to exclude Halloween. That
  also drops a real Christmas song that happens to be on a Halloween list.

## Options

Tags are stored per user, so every Spotify or Apple genre can be told apart from human votes and
removed or changed without touching them. Removal should be done as `Tag-` edits by the same
pseudo user (`batch-s`, `batch-i`, or the playlist owner), so the history shows it and it can be
undone. `BatchAdminModify` / `SongModifier` ([bulk-operations](../users-admin/bulk-operations.md))
can't express "remove X unless Y corroborates it". Options B and C need a new admin batch with a
dry-run report, or an export, review and re-import.

### A. Stop seasonal playlist bleed (the larger leak; cheap)

- **A1. Season windows for seasonal `SongsFromSpotify` playlists.** Skip, in `UpdateBatch`, a
  playlist whose tags include Halloween outside roughly mid-September through October 31, and
  one with Holiday or Christmas outside roughly November 1 through January 6. A playlist could
  also carry its own window. Small change; stops new bleed at once.
- **A2. Treat Spotify-generated mixes differently.** Either stop following them (they're
  personalized or algorithmic and drift) or import their songs without the seasonal tags. A
  dance tag (Salsa or Bachata from the Salsa and Bachata mixes) is still useful.
- **A3. Corroborate before tagging.** Add the seasonal tag only when the song has a seasonal
  title or album word or an Apple holiday genre, or is on a human-curated seasonal list. Stricter
  and more code than A1 and A2. Probably not needed if they're done.
- **A4. Clean up what's there.** Remove the seasonal tags added by the three mixes, and by other
  playlists' out-of-season imports, from songs with no corroboration. About 1,000–2,000 songs.
  Review the list first, because the word lists are rough.
- **A5. Fix the configuration.** Correct `Chirstmas:Other`. Decide whether the Disney lists
  should carry Holiday at all. Decide whether Halloween lists should also add `Holiday:Other`;
  if not, the holiday search's Halloween exclusion can go.

### B. Spotify genres (legacy data; no new ones are arriving)

- **B1. Confirm the API status and stop the dead calls.** Call `GET /v1/artists/{id}` with the
  app token. If `genres` is gone or always empty, `BuildGenres` still costs one album and one
  artist request per new track. Turn it off (`includeGenres: false` by default), update
  [music-service-api-calls](../music-services/music-service-api-calls.md), and stop the admin
  "update genre" action (`UpdateSpotifyGenre`) from making the calls.
- **B2. Remove uncorroborated Spotify holiday genres.** For each `batch-s` Christmas or Holiday
  genre, keep it if the song has a holiday title or album word, an Apple or Amazon holiday
  genre, or a human or curated `Holiday:Other`; otherwise `Tag-` it as `batch-s`. About 200
  songs; fixes the Sinatra and Bublé cases on the Holiday Music page. **Recommended.**
- **B3. Remove Spotify genres that Apple contradicts.** Where a song has an Apple genre, keep
  only the Spotify genres whose family Apple supports. Removes the most cross-genre bleed (up to
  about 24,000 songs have at least one unsupported family), but it rests on a heuristic family
  map and on Apple, which has album bleed of its own. Run it as a report first and decide from
  what it shows.
- **B4. Fold Spotify micro-genres into a curated vocabulary.** Map the 3,006 Spotify labels (most
  used a handful of times: "Christmas Product", "Post Teen Pop", …) onto a smaller set with the
  existing tag rings (`TagGroup` aliases). This cleans up facets and search, and is reversible.
  Doesn't fix bleed on its own; pairs with B3.
- **B5. Drop Spotify genres entirely and rebuild from Apple.** Simplest model ("genre comes from
  Apple"), and Spotify genres can't be refreshed any more anyway. It loses useful fine labels on
  about 40,000 songs (Swing, Big Band, Salsa, Bolero), and 2,595 songs would be left with no
  genre until C3 fills them. Not recommended as a first step.

### C. Apple Music as the primary genre source

Already true in practice. The Apple Music API stage 1 lookup
([apple-music-api-migration](apple-music-api-migration.md)) reads `genreNames` on the song resource.

- **C1. Avoid compilation genres.** When a song has several iTunes albums, prefer the genre from
  the non-compilation album (Apple's album `isCompilation`), or from the track that matches the
  song's ISRC, over a "Holiday" or "Halloween" compilation's genre. Fixes the Diana Ross and
  Kenny Rogers cases, a few hundred songs.
- **C2. Use more of `genreNames`.** `ParseAppleMusicSong` keeps only the first non-"Music" entry.
  Check what else Apple returns (for example a parent "Jazz" beside "Vocal Jazz"). If it's a
  clean hierarchy, keep it; that recovers some of Spotify's useful detail without the bleed.
- **C3. Fill gaps by ISRC.** Use Apple's ISRC lookup (`songs?filter[isrc]=`) to give an iTunes
  id, and with it an Apple genre, to the 2,570 Spotify-only songs and the 5,357 genre-less songs
  that have an ISRC. This overlaps the Apple plan's reverse ISRC enrichment; do it there.
- **C4. Re-read every iTunes song through the Apple Music API.** About 75,000 lookups. Only worth
  it if C1 or C2 turns out to change many songs.

### D. Other external sources (considered; not recommended now)

- **MusicBrainz** genres and tags (by ISRC, per recording or release group). Free at 1 request a
  second (about a day for the catalog). Coverage is thin for the ballroom-orchestra long tail. The
  genre and tag data is under a non-commercial license, so commercial use needs a MetaBrainz
  agreement.
- **Last.fm** `track.getTopTags`. Track-level folksonomy, good at "christmas", "halloween",
  "swing". Its API terms restrict commercial use; check them first.
- **Discogs** genre and style. Release-level (album bleed again). The data dumps are CC0, but
  matching releases to our songs without ISRCs is hard.
- **Deezer.** Per-album genres; its terms already ruled out our use (see the Apple plan).

### E. Derived or assisted classification

- **E1. Model-assisted review.** For flagged candidates (B2, A4, or B3's report), ask a small
  Claude model whether a song is a holiday or Halloween song, or which of its genres fit, from
  title, artist and album. Use the answers to pre-sort the admin review list, not to apply
  changes on their own. Low cost at a few thousand songs; useful where the word lists are weakest.
- **E2. Let people vote a genre down.** A user's `Tag-` today removes only their own tag. Allowing
  a vote against a service-added genre would let regulars fix what they see. Larger UI and
  tag-model change; separate plan if wanted.
- **E3. Audio classification from previews.** Models exist, but it's infrastructure-heavy for what
  it gains. Not pursued.

### F. Search-side mitigation

- **F1. Narrow the holiday search.** Stop matching `GenreTags` Christmas or Holiday on their own
  and use only `OtherTags` Holiday, once Apple-sourced holiday genres are mirrored into
  `Holiday:Other`. That moves the decision to a tag we control. After B2 and A4 the difference is
  small, so this is optional.

## Recommendation and ordering

1. ~~A2, B1, B2 and A4 for the mixes~~: done (above). Run the cleanup: Report on a local copy,
   then Apply on production.
2. A5: fix `Chirstmas:Other` on the Disney playlists and their songs (above).
3. **C1, then C3** (C3 in the Apple Music plan): Apple as the clean primary source.
4. **B3 as a report** to size the cross-genre problem precisely, then decide between B3, B4 or
   neither.
5. External sources (D) only if gaps remain after 3, and after a license check.

## Open questions

(Decided: Halloween playlists add Holiday on purpose, so the holiday search keeps its Halloween
exclusion.)

- Are Spotify's fine-grained labels (Big Band, Vintage Jazz, Bolero) valued enough to keep (B4),
  or would a smaller Apple-based vocabulary be better (B5)?

## Sources

- Spotify Web API, Get Artist: `genres` marked deprecated:
  <https://developer.spotify.com/documentation/web-api/reference/get-an-artist>
- Developer reports of the February 2026 Development Mode change removing `genres` from artists:
  <https://github.com/marcelmarais/spotify-mcp-server/issues/73>,
  <https://github.com/jwilsson/spotify-web-api-php/issues/287>
- Apple Music API, Get a Catalog Song (`genreNames`):
  <https://developer.apple.com/documentation/applemusicapi/get-a-catalog-song>

## Related

- [custom-search-ranking](../search/custom-search-ranking.md): ordering the seasonal pages by how many users
  tagged each song, which pushes the remaining mis-tagged songs to the bottom
- [tag-system](../songs/tag-system.md): tag categories, tag rings, `GenreTags`
- [apple-music-api-migration](apple-music-api-migration.md): Apple Music lookup, ISRC enrichment
- [spotify-playlist-automation](../music-services/spotify-playlist-automation.md): `UpdateBatch`
  and the `UpdatePlaylists` Logic App
- [bulk-operations](../users-admin/bulk-operations.md): `SongModifier` and admin batches
