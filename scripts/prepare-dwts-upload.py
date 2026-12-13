"""
Prepares Dancing with the Stars (US) season data for Admin > Upload Catalog.

Two steps, so a person reviews the data before anything is uploaded:

  extract   Reads a season's Wikipedia page (fetched through the MediaWiki API, or a saved
            copy given with --html) and writes local/DWTS/dwts-<season>-review.tsv: one row per
            song danced, with the dance mapped to a music4dance dance ID and a FLAGS column
            naming anything that needs a look (no artist, an unknown dance, a medley guess).

  build     Reads the (possibly hand-edited) review file and writes the upload files:
              local/DWTS/upload/dwts-<season>-a.tsv   every song's first appearance in the season
              local/DWTS/upload/dwts-<season>-b.tsv   later appearances of the same title + artist
            Upload Catalog drops a row whose title and artist repeat an earlier row of the same
            upload (SongIndex.RemoveDuplicateSongs), so the repeats go in a second file, uploaded
            after the first one is committed. Rows whose FLAGS still hold a blocking flag stop the
            build unless --force is given; delete a row (or clear its flags) once it's dealt with.

Usage:
  python scripts/prepare-dwts-upload.py extract 34 35
  python scripts/prepare-dwts-upload.py extract 34 --html "local/DWTS/<saved page>.html"
  (review local/DWTS/dwts-34-review.tsv in Excel or an editor; save as tab-separated, UTF-8)
  python scripts/prepare-dwts-upload.py build 34 35

Upload each file at /Admin/UploadCatalog?preset=dwts-season (see
architecture/runbooks/import-dwts-season.md).

Requires: beautifulsoup4 and lxml (pip install beautifulsoup4 lxml)
"""

from __future__ import annotations

import argparse
import csv
import json
import re
import sys
import unicodedata
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from pathlib import Path

from bs4 import BeautifulSoup, Tag

REPO = Path(__file__).resolve().parent.parent
DWTS_DIR = REPO / "local" / "DWTS"
CACHE_DIR = DWTS_DIR / "cache"
UPLOAD_DIR = DWTS_DIR / "upload"

PAGE_TITLE = "Dancing with the Stars (American TV series) season {season}"
API = "https://en.wikipedia.org/w/api.php"
USER_AGENT = "music4dance-dwts-import/1.0 (https://www.music4dance.net)"

# Wikipedia's dance names (lower-cased, parenthetical removed) -> music4dance dance IDs
# (m4d/ClientApp/src/assets/content/dances.json)
DANCE_IDS = {
    "cha-cha-cha": "CHA",
    "cha cha": "CHA",
    "slow cha-cha-cha": "CHA",
    "rumba": "RMB",
    "samba": "SMB",
    "jive": "JIV",
    "paso doble": "PDL",
    "salsa": "SLS",
    "mambo": "MBO",
    "merengue": "MRG",
    "bolero": "BOL",
    "bachata": "BCH",
    "waltz": "SWZ",
    "slow waltz": "SWZ",
    "viennese waltz": "VWZ",
    "foxtrot": "SFT",
    "slow foxtrot": "SFT",
    "quickstep": "QST",
    "tango": "TGO",
    "argentine tango": "ATN",
    "neo tango": "NTN",
    "neo-tango": "NTN",
    "hustle": "HST",
    "lindy hop": "LHP",
    "jitterbug": "LHP",
    "charleston": "CST",
    "east coast swing": "ECS",
    "west coast swing": "WCS",
    "country two step": "C2S",
    "polka": "PLK",
    "jazz": "JAZ",
    "contemporary": "CNT",
    "hip-hop": "HHP",
    "hip hop": "HHP",
    "broadway": "BDW",
    "bollywood": "BWD",
    "disco": "DSC",
    "tap": "TAP",
    "ballet": "BLT",
    "freestyle": "FST",
    "team freestyle": "FST",
}

# Week titles that aren't a theme, so they don't become a "<theme>:Other" tag
NOT_THEMES = re.compile(
    r"^(premiere|finale|semi-?finals?|quarter-?finals?|week \d+)$", re.IGNORECASE)

# Flags that stop the build until a person deals with the row
BLOCKING = {"no-title", "no-artist", "unknown-dance", "medley-guess", "unquoted"}

# The columns a reviewer edits come first; the long ones (NOTE, DANCERS) go last so they don't push
# the rest off screen. build() reads by header name, so the order is free to change.
REVIEW_COLUMNS = ["SEASON", "EPISODE", "DANCE", "TITLE", "ARTIST", "FLAGS", "DANCE_NAME", "THEME",
                  "WEEK", "NOTE", "DANCERS"]


@dataclass
class Row:
    season: int
    episode: int
    week: str
    theme: str
    dancers: list[str]
    dance_name: str
    dance: str
    title: str
    artist: str
    note: str = ""
    flags: list[str] = field(default_factory=list)


# ---------------------------------------------------------------------------------------------
# Fetching


def load_page(season: int, html_path: str | None, refresh: bool) -> BeautifulSoup:
    if html_path:
        return BeautifulSoup(Path(html_path).read_text(encoding="utf-8"), "lxml")

    CACHE_DIR.mkdir(parents=True, exist_ok=True)
    cached = CACHE_DIR / f"season-{season}.html"
    if refresh or not cached.exists():
        query = urllib.parse.urlencode({
            "action": "parse", "page": PAGE_TITLE.format(season=season), "prop": "text",
            "format": "json", "formatversion": "2", "redirects": "1"})
        request = urllib.request.Request(f"{API}?{query}", headers={"User-Agent": USER_AGENT})
        with urllib.request.urlopen(request, timeout=60) as response:
            data = json.load(response)
        if "error" in data:
            raise SystemExit(f"Season {season}: Wikipedia says {data['error'].get('info')}")
        cached.write_text(data["parse"]["text"], encoding="utf-8")
    return BeautifulSoup(cached.read_text(encoding="utf-8"), "lxml")


# ---------------------------------------------------------------------------------------------
# Table parsing


def clean(text: str) -> str:
    text = text.replace(" ", " ").replace("’", "'").replace("‘", "'")
    return re.sub(r"\s+", " ", text).strip()


def cell_text(cell: Tag | None, separator: str = " ") -> str:
    if cell is None:
        return ""
    for sup in cell.select("sup.reference, sup.noprint, span.sortkey, .mw-ref"):
        sup.decompose()
    return clean(cell.get_text(separator))


def expand(table: Tag) -> list[list[Tag | None]]:
    """The table's rows as cell elements, with rowspan and colspan cells repeated (None where a
    row has no cell before a rowspan cell further on)."""
    grid: list[list[Tag | None]] = []
    pending: dict[int, tuple[Tag, int]] = {}
    for tr in table.find_all("tr"):
        row: list[Tag | None] = []
        cells = iter(tr.find_all(["th", "td"], recursive=False))
        col = 0
        while True:
            if col in pending:
                cell, left = pending.pop(col)
                row.append(cell)
                if left > 1:
                    pending[col] = (cell, left - 1)
                col += 1
                continue
            cell = next(cells, None)
            if cell is None:
                if any(c >= col for c in pending):
                    # A gap before a rowspan cell: keep each cell at its column's index
                    row.append(None)
                    col += 1
                    continue
                break
            rowspan = int(re.sub(r"\D", "", cell.get("rowspan", "1")) or 1)
            colspan = int(re.sub(r"\D", "", cell.get("colspan", "1")) or 1)
            for _ in range(colspan):
                row.append(cell)
                if rowspan > 1:
                    pending[col] = (cell, rowspan - 1)
                col += 1
        if row:
            grid.append(row)
    return grid


def heading_before(element: Tag, level: str) -> str:
    heading = element.find_previous(level)
    return clean(heading.get_text(" ")).replace("[ edit ]", "").strip() if heading else ""


def week_tables(soup: BeautifulSoup):
    """(week heading, caption, header names, body rows) for each weekly-scores table."""
    for table in soup.select("table.wikitable"):
        grid = expand(table)
        if len(grid) < 2:
            continue
        header = [cell_text(c).lower() for c in grid[0]]
        if not any(h.startswith("couple") for h in header) or "dance" not in " ".join(header):
            continue
        if not any(("music" in h or "song" in h) for h in header):
            continue
        week = heading_before(table, "h3")
        if not week.lower().startswith("week"):
            continue
        caption = clean(table.caption.get_text(" ")) if table.caption else ""
        yield week, caption, [cell_text(c) for c in grid[0]], grid[1:]


# ---------------------------------------------------------------------------------------------
# Cell interpretation

QUOTED = re.compile(r'"\s*([^"]+?)\s*"')


def parse_music(text: str, default_artist: str) -> tuple[list[tuple[str, str]], list[str], str]:
    """The (title, artist) pairs in a Music cell, flags, and any note (e.g. "from Chicago")."""
    flags: list[str] = []
    notes = [clean(m) for m in re.findall(r"\(from ([^)]*)\)", text)]
    text = re.sub(r"\(from [^)]*\)", "", text)

    matches = list(QUOTED.finditer(text))
    if not matches:
        if not text:
            return [], ["no-title"], ""
        # Unquoted: "Title — Artist" or just a title. A dash can also be part of the title
        # ("Symphony No. 5 - Allegro"), so a split is flagged for review
        parts = re.split(r"\s+[—–-]\s+", text, maxsplit=1)
        title = parts[0]
        artist = normalize_artist(parts[1]) if len(parts) > 1 else default_artist
        flags = (["unquoted"] if len(parts) > 1 else []) + ([] if artist else ["no-artist"])
        return [(title, artist)], flags, "; ".join(notes)

    songs: list[list[str]] = []
    for i, m in enumerate(matches):
        end = matches[i + 1].start() if i + 1 < len(matches) else len(text)
        tail = text[m.end():end].strip()
        # Strip the joiner that leads into the next song
        tail = re.sub(r"\s*(?:&|/|,|\band)\s*$", "", tail).strip()
        artist = ""
        feat = re.match(r"^\(\s*(feat\.?|featuring)\s+([^)]*)\)", tail)
        if feat:
            # "Title" (feat. Y) — X, or (feat. Y) alone under a "Prince music" header
            rest = tail[feat.end():].strip()
            lead = rest.lstrip("—–- ").strip() if re.match(r"^[—–-]", rest) else default_artist
            artist = f"{lead} feat. {clean(feat.group(2))}" if lead else ""
        elif re.match(r"^[—–-]", tail):
            artist = tail.lstrip("—–- ").strip()
        songs.append([clean(m.group(1)), artist])

    # A song without an artist shares the next one's ("A" & "B" — Madonna)
    for i in range(len(songs) - 2, -1, -1):
        if not songs[i][1] and songs[i + 1][1]:
            songs[i][1] = songs[i + 1][1]
            flags.append("artist-shared")
    for s in songs:
        if not s[1]:
            s[1] = default_artist
    if any(not s[1] for s in songs):
        flags.append("no-artist")
    if len(songs) > 1:
        flags.append("medley")

    return [(t, normalize_artist(a)) for t, a in songs], flags, "; ".join(notes)


def normalize_artist(artist: str) -> str:
    artist = clean(artist)
    artist = re.sub(r"\s+,", ",", artist)                 # "Kesha , feat." -> "Kesha, feat."
    artist = re.sub(r",\s*(feat\.|featuring)", r" \1", artist)
    artist = re.sub(r",\s*&", " &", artist)               # "Q-Tip, & GoonRock"
    artist = re.sub(r"\(\s*", "(", artist)
    artist = re.sub(r"\s*\)", ")", artist)
    return artist.strip(" ,")


def parse_dancers(cell: Tag | None) -> list[str]:
    """First names of everyone in a Couple cell; team captains (no "&") are left out."""
    if cell is None:
        return []
    for sup in cell.select("sup.reference"):
        sup.decompose()
    # Split on the cell's line breaks before clean() folds them into spaces
    text = re.sub(r"\([^)]*\)", "", cell.get_text("\n"))   # "( Season 4 winner )"
    lines = [clean(x) for x in text.split("\n")]
    lines = [line for line in lines if line]
    # Lines like "&" or "Pasha" alone come from links inside a couple; rejoin before splitting
    joined = re.sub(r"\s*&\s*", " & ", " \n ".join(lines)).replace(" \n & \n ", " & ")
    lines = [clean(x) for x in re.sub(r"\s*\n\s*&\s*\n\s*", " & ", joined).split("\n")]
    couples = [line for line in lines if "&" in line]
    if not couples:
        couples = [clean(text)]
    names = []
    for couple in couples:
        for name in couple.split("&"):
            name = re.sub(r"\s+[A-Z]\.$", "", name.strip())   # "Conner L." -> "Conner"
            if name and name not in names:
                names.append(name)
    return names


def map_dance(name: str) -> tuple[list[str], list[str]]:
    """Dance IDs for a Dance cell, and flags."""
    base = re.sub(r"\s*\([^)]*\)", "", name).strip().lower()
    # "Instant Jive", "Team Cha-cha-cha", "Group Salsa", "Latin Freestyle"
    base = re.sub(r"^(instant|team|group|trio|latin|ballroom)\s+", "", base)
    if base in DANCE_IDS:
        return [DANCE_IDS[base]], []
    # "Hustle & Lindy Hop Marathon", "Cha-cha-cha / Jive"
    base = re.sub(r"\b(marathon|relay|dance-off|showdown)\b", "", base).strip()
    parts = [p.strip() for p in re.split(r"\s*(?:&|/|,|\band\b)\s*", base) if p.strip()]
    ids = [DANCE_IDS[p] for p in parts if p in DANCE_IDS]
    if ids and len(ids) == len(parts):
        return ids, []
    return [], ["unknown-dance"]


def theme_of(week: str) -> str:
    theme = re.sub(r"^week\s*\d+\s*:?\s*", "", week, flags=re.IGNORECASE)
    theme = re.sub(r"\s*\([^)]*\)", "", theme).strip()
    return "" if not theme or NOT_THEMES.match(theme) else theme


def extract(season: int, soup: BeautifulSoup) -> list[Row]:
    rows: list[Row] = []
    # A week can have several tables (a team dance, a marathon); each week, or each night of a
    # two-night week, is one episode
    shows: list[str] = []
    for week, caption, header, body in week_tables(soup):
        night = re.search(r"\((night \d+)\)", caption, re.IGNORECASE)
        show = f"{week}|{night.group(1).lower() if night else ''}"
        if show not in shows:
            shows.append(show)
        episode = shows.index(show) + 1
        lower = [h.lower() for h in header]
        col = {
            "couple": next(i for i, h in enumerate(lower) if h.startswith("couple")),
            "dance": next(i for i, h in enumerate(lower) if h.startswith("dance")),
            "music": next(i for i, h in enumerate(lower) if "music" in h or "song" in h),
        }
        music_header = header[col["music"]]
        # "Prince music", "Mariah Carey music": the artist when a cell gives only the title
        default_artist = ""
        m = re.match(r"^(.*?)\s+music$", music_header, re.IGNORECASE)
        if m and "/" not in m.group(1):
            default_artist = m.group(1)
        extra = [i for i, h in enumerate(lower)
                 if i not in col.values()
                 and not h.startswith(("score", "result", "judge", "pl.", "place"))]

        week_label = re.match(r"^(week\s*\d+)", week, re.IGNORECASE)
        week_label = week_label.group(1).title() if week_label else week
        if night:
            week_label += f" ({night.group(1).title()})"
        theme = theme_of(week)

        for cells in body:
            if len(cells) <= max(col.values()):
                continue
            dance_name = cell_text(cells[col["dance"]])
            music = cell_text(cells[col["music"]])
            if not dance_name or not music or dance_name.lower() == "dance":
                continue
            dancers = parse_dancers(cells[col["couple"]])
            ids, dance_flags = map_dance(dance_name)
            songs, music_flags, note = parse_music(music, default_artist)
            extras = [f"{header[i]}: {cell_text(cells[i])}" for i in extra
                      if i < len(cells) and cell_text(cells[i]) and cell_text(cells[i]) != music]
            note = "; ".join(x for x in [note, *extras] if x)

            if len(ids) > 1 and len(ids) == len(songs):
                # "Hustle & Lindy Hop Marathon" to two songs: pair them in order, for review
                pairs = [([ids[i]], [songs[i]], ["medley-guess"]) for i in range(len(ids))]
            else:
                pairs = [(ids, songs, ["medley-guess"] if len(ids) > 1 else [])]

            for dance_ids, song_list, pair_flags in pairs:
                for title, artist in song_list:
                    rows.append(Row(
                        season=season, episode=episode, week=week_label, theme=theme,
                        dancers=dancers, dance_name=dance_name, dance=",".join(dance_ids),
                        title=title, artist=artist, note=note,
                        flags=sorted(set(dance_flags + pair_flags + [
                            f for f in music_flags if f != "no-artist" or not artist]))))
    return merge_rows(rows)


def merge_rows(rows: list[Row]) -> list[Row]:
    """One row per (episode, dance, song): a marathon or group number lists every dancer."""
    merged: dict[tuple, Row] = {}
    for r in rows:
        key = (r.episode, r.dance or r.dance_name, r.title.lower(), r.artist.lower())
        if key in merged:
            m = merged[key]
            m.dancers += [d for d in r.dancers if d not in m.dancers]
            m.flags = sorted(set(m.flags + r.flags))
        else:
            merged[key] = r
    return list(merged.values())


def write_review(season: int, rows: list[Row]) -> Path:
    DWTS_DIR.mkdir(parents=True, exist_ok=True)
    path = DWTS_DIR / f"dwts-{season}-review.tsv"
    # utf-8-sig so Excel opens accented names correctly
    with path.open("w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f, delimiter="\t", lineterminator="\n")
        w.writerow(REVIEW_COLUMNS)
        for r in rows:
            w.writerow([r.season, r.episode, r.dance, r.title, r.artist, " ".join(r.flags),
                        r.dance_name, r.theme, r.week, r.note, " & ".join(r.dancers)])
    return path


# ---------------------------------------------------------------------------------------------
# Build


def tag(value: str) -> str:
    # ":" and "|" separate tags and their categories
    return re.sub(r"[:|]", " ", value).strip() + ":Other"


# Small words Song.CreateNormalForm drops (Song.Ignore)
IGNORED_WORDS = {"A", "AT", "AND", "FROM", "IN", "OF", "OR", "THE"}


def normal_form(text: str) -> str:
    """Close to Song.CreateNormalForm, which RemoveDuplicateSongs compares on: no accents, no
    bracketed text, no small words, letters and digits only. Where it differs (it keeps a dance
    remix note in brackets) this key is the looser one, which only sends a song to the second
    file that didn't need to go there."""
    text = unicodedata.normalize("NFD", text)
    text = "".join(c for c in text if not unicodedata.combining(c))
    text = re.sub(r"\([^)]*(?:\)|$)|\[[^\]]*(?:\]|$)", " ", text)
    words = re.findall(r"[^\W_]+", text.upper())
    return "".join(w for w in words if w not in IGNORED_WORDS)


def title_artist_key(title: str, artist: str) -> str:
    """Song.TitleArtistString, approximately."""
    return f"{normal_form(title)}+{normal_form(artist)}"


def build(season: int, force: bool) -> list[Path]:
    def cell(r: dict, name: str) -> str:
        # A row added by hand, or saved from Excel, can be missing its trailing cells
        return (r.get(name) or "").strip()

    path = DWTS_DIR / f"dwts-{season}-review.tsv"
    if not path.exists():
        raise SystemExit(f"{path} not found: run extract {season} first")
    with path.open(encoding="utf-8-sig", newline="") as f:
        rows = [r for r in csv.DictReader(f, delimiter="\t") if (r.get("TITLE") or "").strip()]

    blocked = [r for r in rows if BLOCKING & set((r.get("FLAGS") or "").split())]
    if blocked and not force:
        lines = "\n".join(f"  episode {cell(r, 'EPISODE')}: {cell(r, 'TITLE')} - {cell(r, 'ARTIST')} "
                          f"[{cell(r, 'FLAGS')}]" for r in blocked)
        raise SystemExit(
            f"Season {season}: {len(blocked)} row(s) still flagged in {path.name}:\n{lines}\n"
            "Fix them and clear the flag (or delete the row), or pass --force.")

    bad = [n for n, r in enumerate(rows, start=2) if not cell(r, "EPISODE").isdigit()]
    if bad:
        raise SystemExit(f"Season {season}: EPISODE isn't a number on line(s) "
                         f"{', '.join(map(str, bad))} of {path.name}")

    first: list[list[str]] = []
    repeat: list[list[str]] = []
    appearances: dict[str, list[dict]] = {}
    for r in rows:
        tags = [f"Season {season}:Other", f"Episode {int(cell(r, 'EPISODE'))}:Other"]
        if cell(r, "THEME"):
            tags.append(tag(cell(r, "THEME")))
        out = [cell(r, "DANCE"), cell(r, "DANCERS"), cell(r, "TITLE"), cell(r, "ARTIST"),
               "|".join(tags)]
        key = title_artist_key(cell(r, "TITLE"), cell(r, "ARTIST"))
        seen = appearances.setdefault(key, [])
        (repeat if seen else first).append(out)
        seen.append(r)

    thrice = {k: v for k, v in appearances.items() if len(v) > 2}
    if thrice:
        lines = "\n".join(f"  {cell(v[0], 'TITLE')} - {cell(v[0], 'ARTIST')}: episodes "
                          f"{', '.join(cell(r, 'EPISODE') for r in v)}" for v in thrice.values())
        raise SystemExit(
            f"Season {season}: a song appears more than twice, and the build only splits a season "
            f"into two upload files:\n{lines}\nUpload Catalog keeps one row per song in a file, so "
            "the script needs a third file for this season.")

    UPLOAD_DIR.mkdir(parents=True, exist_ok=True)
    written = []
    for suffix, data in (("a", first), ("b", repeat)):
        out_path = UPLOAD_DIR / f"dwts-{season}-{suffix}.tsv"
        if not data:
            out_path.unlink(missing_ok=True)
            continue
        # Plain tab-joined lines: Upload Catalog splits on the tab and unquotes cells itself
        lines = [["DANCE", "DANCERS", "TITLE", "ARTIST", "SONGTAGS"], *data]
        with out_path.open("w", encoding="utf-8", newline="\n") as f:
            f.writelines("\t".join(c.replace("\t", " ") for c in line) + "\n" for line in lines)
        written.append(out_path)
    return written


# ---------------------------------------------------------------------------------------------


def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    ex = sub.add_parser("extract", help="Wikipedia -> local/DWTS/dwts-<season>-review.tsv")
    ex.add_argument("seasons", type=int, nargs="+")
    ex.add_argument("--html", help="A saved copy of the page (one season only)")
    ex.add_argument("--refresh", action="store_true", help="Fetch again, ignoring the cache")
    bd = sub.add_parser("build", help="review file -> local/DWTS/upload/dwts-<season>-[ab].tsv")
    bd.add_argument("seasons", type=int, nargs="+")
    bd.add_argument("--force", action="store_true", help="Build even with flagged rows")
    args = parser.parse_args()

    if args.command == "extract":
        if args.html and len(args.seasons) > 1:
            raise SystemExit("--html takes one season")
        for season in args.seasons:
            rows = extract(season, load_page(season, args.html, args.refresh))
            path = write_review(season, rows)
            flagged = [r for r in rows if r.flags]
            episodes = len({r.episode for r in rows})
            print(f"Season {season}: {len(rows)} songs in {episodes} episodes -> "
                  f"{path.relative_to(REPO)}")
            for r in flagged:
                print(f"  ep {r.episode:>2} {r.dance_name:<28} {r.title} - {r.artist or '?'}"
                      f"  [{' '.join(r.flags)}]{'  ' + r.note if r.note else ''}")
    else:
        for season in args.seasons:
            for path in build(season, args.force):
                with path.open(encoding="utf-8") as f:
                    count = sum(1 for _ in f) - 1
                print(f"Season {season}: {count} rows -> {path.relative_to(REPO)}")


if __name__ == "__main__":
    main()
