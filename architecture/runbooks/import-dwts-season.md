# Import a Dancing with the Stars Season

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-12
**Code:** `scripts/prepare-dwts-upload.py`, `m4d/ViewModels/UploadCatalogPreset.cs` (`dwts-season`),
`m4d/Areas/Admin/Controllers/UploadCatalogController.cs`

## When to use

- A US Dancing with the Stars season has finished (or a week has aired) and its songs should be
  added to the catalog as `DWTS` votes.
- Backfilling an earlier season that was never loaded. As of the 2026-11-23 backup, seasons 20–33
  are loaded (season 19 only partly) and seasons 1–18 aren't.

Each song danced becomes one row: a dance vote from the `DWTS` pseudo user, the dancers' first
names as tags on that dance, and the song tags `DWTS`, `United States`, `Season N`, `Episode N`
and the week's theme (for example `Halloween Night`) when it has one. The format is described in
[song-upload-format](../songs/song-upload-format.md).

## Prerequisites / access

- Python 3 with `beautifulsoup4` and `lxml` (`pip install beautifulsoup4 lxml`).
- Network access to `en.wikipedia.org`, or a copy of the season's page saved from a browser.
- An admin account on the site you're loading.

## Steps

1. **Extract** the season from Wikipedia:

   ```powershell
   python scripts/prepare-dwts-upload.py extract 35
   ```

   The script fetches "Dancing with the Stars (American TV series) season 35" through the
   MediaWiki API, caches it in `local/DWTS/cache/`, and writes
   `local/DWTS/dwts-35-review.tsv`. It prints every row it flagged. Use `--html <file>` to read a
   saved page instead, and `--refresh` to fetch it again. Extracting overwrites the review file,
   so don't run it again after you've edited the file.

   Episodes are numbered by the order the shows aired. A two-night week (a premiere split by
   gender) counts as two episodes, which matches the season's Episodes table.

2. **Review** `local/DWTS/dwts-35-review.tsv` in Excel (keep it tab-separated, UTF-8) or an
   editor. Only the `DANCE`, `DANCERS`, `TITLE`, `ARTIST`, `EPISODE` and `THEME` columns feed the
   upload. `DANCE_NAME`, `NOTE` and `FLAGS` are there to help you review. The flags are:

   | Flag               | Blocks the build | What to do                                                                    |
   | ------------------ | ---------------- | ----------------------------------------------------------------------------- |
   | `no-artist`        | yes              | Fill in the artist of the recording to match (themed weeks often give only the title) or delete the row |
   | `unknown-dance`    | yes              | Put the dance ID in `DANCE` (see `dances.json`), or delete the row             |
   | `medley-guess`     | yes              | A multi-dance number paired with several songs in order: check the pairing     |
   | `no-title`         | yes              | Fill in or delete                                                              |
   | `unquoted`         | yes              | The cell had no quoted title, so it was split at a dash: check the title and artist |
   | `medley`           | no               | One of several songs in a number, usually a freestyle                         |
   | `artist-shared`    | no               | `"A" & "B" — Artist`: the artist was copied to the earlier song               |
   | `artist-suggested` | no               | Not set by the script: add it by hand when you fill in an artist the page didn't give, so a second reviewer checks it |

   When a row is dealt with, clear its blocking flag or delete the row. A good artist is the one
   whose recording the catalog already has, or should have. A quick search of the site shows
   which.

3. **Build** the upload files:

   ```powershell
   python scripts/prepare-dwts-upload.py build 35
   ```

   This writes `local/DWTS/upload/dwts-35-a.tsv` and, if the season repeats a song,
   `dwts-35-b.tsv`. Upload Catalog drops a row whose title and artist repeat an earlier row of the
   same upload (`SongIndex.RemoveDuplicateSongs`), so the repeats go in the second file. The build
   compares titles and artists roughly as the server does (`Song.CreateNormalForm`: no case,
   accents, punctuation, bracketed text or small words), so "Earth, Wind & Fire" and "Earth, Wind,
   and Fire" count as one artist. A song danced three or more times in a season stops the build
   with an error, since two files can't hold it; that hasn't happened yet, so the script would
   need a third file.

4. **Upload** each file in turn at `/Admin/UploadCatalog?preset=dwts-season`. The preset sets the
   user (`dwts`), the `DWTS` and `United States` tags, and a tab separator, and it leaves Headers
   blank so the file's header row is used. Leave Season and Episode blank, because the file
   carries them. Choose the file, submit, check the review page (new songs, matches, and anything
   matched to the wrong song), then Commit. Upload `-b` only after `-a` is committed.

## Verification

- Search the site for `Season 35` (Other tag) and check the count against the number of rows
  uploaded. It can be lower when two rows merged into one song.
- Open a few songs from themed weeks and medleys and check the dance vote, the dancers on the
  dance, and the Episode tag.

## Rollback

Each DWTS change is an ordinary edit by the `DWTS` user, so a bad row is fixed like any other
song edit: remove the vote or tags on the song page. To undo a whole upload, find the songs by
the `Season N` tag and undo the `DWTS` edit made at the upload's time.

## Related

- [song-upload-format](../songs/song-upload-format.md): the columns and presets
- [song-merge-algorithm](../songs/song-merge-algorithm.md): how uploaded rows match existing songs
