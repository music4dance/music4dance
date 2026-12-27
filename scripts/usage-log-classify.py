"""Classify the full usage-log history from the usage-logs TSV files (results and
method in architecture/observability/usage-tracking.md, "What the history holds").

Usage: python -I scripts/usage-log-classify.py [--dir local/logs/usage] [--json out.json]
                                               [--boundary 2026-02-24] [--top 20]

Reads every <dir>/archive/*.tsv.gz and <dir>/daily/*.tsv.gz once, streaming, in Id order
(download them first with `python -I .claude/skills/analyze-logs/fetch_logs.py usage`). The
full history (about 5.4 M rows) takes a minute or two and well under 2 GB of memory.

Each row's user agent is put in a group with classify_agent from the analyze-traffic skill, so
the usage log and the request logs use the same groups. Two additions: a browser agent whose
Chrome major version is 6 or more releases behind the row's date is "old-chrome" (rendering
farms pin old builds), and rows whose agent contains one of BotUserAgents.GenericFragments are
counted, since those should never get past today's filter.

The report covers, by month: rows per group, rows with the client path's fallback UsageId, and
signed-in rows; hits per UsageId per day for each era (the server-side path before --boundary,
the client-side path from it); and, for the client era: groups, the heaviest ids and id-days,
the agents shared by many one-batch ids, and how many rows a per-id daily cap would drop.

The files hold user names, queries and referrers: keep anything written from them under local/.
"""

import argparse
import csv
import gzip
import json
import re
import sys
from collections import Counter, defaultdict
from datetime import date, datetime
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO / ".claude/skills/analyze-traffic"))
from analyze_http_logs import classify_agent  # noqa: E402

FALLBACK = "00000000-0000-0000-0000-000000000001"
# m4d/Utilities/BotUserAgents.cs GenericFragments
GENERIC = ["bot", "spider", "crawl", "slurp", "mediapartners", "headless", "phantomjs",
           "puppeteer", "selenium", "webdriver"]
CHROME = re.compile(r"(?:chrome|crios)/(\d+)")
CHROME_122 = date(2024, 2, 20)  # Chrome ships a major version every 4 weeks
OLD_CHROME_LAG = 6
BUCKETS = [(1, 1), (2, 4), (5, 5), (6, 10), (11, 25), (26, 50), (51, 100), (101, 250),
           (251, 500), (501, 1000), (1001, 10**9)]
CAPS = (100, 200, 250, 500, 1000)
GROUPS = ["browser", "old-chrome", "headless", "tool", "search", "ai", "seo", "social", "bot",
          "empty", "scanner", "monitor", "platform"]


def bucket(n):
    return next(f"{lo}-{hi}" if hi < 10**9 else f"{lo}+" for lo, hi in BUCKETS if lo <= n <= hi)


def chrome_lag(low, d):
    m = CHROME.search(low)
    if not m or "edg/" in low or "opr/" in low:
        return None
    return 122 + (d - CHROME_122).days // 28 - int(m.group(1))


_cache = {}


def classify(ua, d):
    key = (ua, d.year, d.month)
    if key in _cache:
        return _cache[key]
    family, group = classify_agent(ua)
    low = ua.lower()
    if group == "browser":
        lag = chrome_lag(low, d)
        if lag is not None and lag >= OLD_CHROME_LAG:
            group = "old-chrome"
    res = (family, group, any(f in low for f in GENERIC))
    if len(_cache) < 500_000:
        _cache[key] = res
    return res


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--dir", default=str(REPO / "local/logs/usage"))
    ap.add_argument("--json", help="also write the aggregates here (under local/)")
    ap.add_argument("--boundary", default="2026-02-24",
                    help="first day of the client-side path (ClientSideUsageLogging on)")
    ap.add_argument("--top", type=int, default=20)
    args = ap.parse_args()
    boundary = date.fromisoformat(args.boundary)
    csv.field_size_limit(10_000_000)

    files = sorted(Path(args.dir).glob("*/usage-*.tsv.gz"),
                   key=lambda p: int(p.name.split("-")[-2]))
    if not files:
        sys.exit(f"no usage-*.tsv.gz files under {args.dir}")

    month_group = defaultdict(Counter)
    month_fallback, month_signed, month_generic = Counter(), Counter(), Counter()
    day_id = Counter()
    cl_group_rows, cl_group_ids = Counter(), defaultdict(set)
    cl_ua_ids, cl_id_rows = defaultdict(set), Counter()
    cl_id_pages, cl_id_days, cl_info = defaultdict(Counter), defaultdict(set), {}
    total, prev_last, gaps = 0, None, []

    for f in files:
        first, last = (int(x) for x in f.name[:-len(".tsv.gz")].split("-")[-2:])
        if prev_last is not None and first != prev_last + 1:
            gaps.append(f"{prev_last + 1}..{first - 1}")
        prev_last = last
        with gzip.open(f, "rt", encoding="utf-8", newline="") as fh:
            for r in csv.DictReader(fh, delimiter="\t", quoting=csv.QUOTE_NONE):
                total += 1
                d = datetime.fromisoformat(r["Date"]).date()
                m = d.strftime("%Y-%m")
                ua, uid = r["UserAgent"] or "", r["UsageId"]
                family, group, generic = classify(ua, d)
                month_group[m][group] += 1
                month_fallback[m] += uid == FALLBACK
                month_signed[m] += bool(r["UserName"])
                month_generic[m] += generic
                day_id[(d, uid)] += 1
                if d >= boundary:
                    cl_group_rows[group] += 1
                    cl_group_ids[group].add(uid)
                    cl_ua_ids[ua].add(uid)
                    cl_id_rows[uid] += 1
                    cl_id_pages[uid][(r["Page"] or "")[:60]] += 1
                    cl_id_days[uid].add(d)
                    cl_info.setdefault(uid, (ua, family, group, bool(r["UserName"])))
        print(f"  {f.name}: {total:,} rows", file=sys.stderr)

    dist = {"server": Counter(), "client": Counter()}
    dist_rows = {"server": Counter(), "client": Counter()}
    client_days = []
    for (d, uid), n in day_id.items():
        era = "client" if d >= boundary else "server"
        dist[era][bucket(n)] += 1
        dist_rows[era][bucket(n)] += n
        if era == "client":
            client_days.append((n, d, uid))
    client_days.sort(reverse=True)
    client_rows = sum(cl_group_rows.values())

    out = print
    out(f"\n{len(files)} files, {total:,} rows" + (f"; MISSING Ids {', '.join(gaps)}" if gaps else ", no gaps"))
    out("\nRows by month and group (fallbk = fallback UsageId, generic = bot word in agent)")
    out("month   " + "".join(g[:8].rjust(9) for g in GROUPS) + "   fallbk  signed generic")
    for m, g in sorted(month_group.items()):
        out(m + " " + "".join(str(g.get(x, 0)).rjust(9) for x in GROUPS)
            + f"{month_fallback[m]:9}{month_signed[m]:8}{month_generic[m]:8}")

    out("\nHits per UsageId per day: id-days (rows)")
    for era in ("server", "client"):
        out(f"  {era}: " + ", ".join(f"{b}: {dist[era][b]:,} ({dist_rows[era][b]:,})"
                                    for b in (bucket(lo) for lo, _ in BUCKETS) if dist[era][b]))

    if not client_rows:
        return
    out(f"\nClient era (from {boundary}): {client_rows:,} rows, {len(cl_id_rows):,} ids")
    for g, n in cl_group_rows.most_common():
        out(f"  {g:12} {n:9,} rows {len(cl_group_ids[g]):7,} ids")

    out(f"\nHeaviest ids (rows, days, distinct pages, signed in, group | agent | top pages)")
    for uid, n in cl_id_rows.most_common(args.top):
        ua, fam, grp, signed = cl_info[uid]
        pages = ", ".join(f"{p} {k}" for p, k in cl_id_pages[uid].most_common(3))
        out(f"  {uid[:8]} {n:6} {len(cl_id_days[uid]):4} {len(cl_id_pages[uid]):5} "
            f"{'S' if signed else '-'} {grp:10} | {ua[:70]} | {pages}")

    out("\nHeaviest id-days (hits, day, id, group | agent)")
    for n, d, uid in client_days[:args.top]:
        out(f"  {n:6} {d} {uid[:8]} {cl_info[uid][2]:10} | {cl_info[uid][0][:80]}")

    out("\nAgents shared by the most one-batch ids (5 rows or fewer): one-batch ids, ids | agent")
    one_batch = Counter({ua: sum(cl_id_rows[i] <= 5 for i in ids) for ua, ids in cl_ua_ids.items()})
    for ua, k in one_batch.most_common(min(args.top, 10)):
        out(f"  {k:5} {len(cl_ua_ids[ua]):5} | {ua[:110]}")

    out("\nA per-id daily cap would drop (client era)")
    for cap in CAPS:
        over = [(n, uid) for n, _, uid in client_days if n > cap]
        dropped = sum(n - cap for n, _ in over)
        out(f"  {cap:5}/day: {len(over):4} id-days, {len({u for _, u in over}):4} ids, "
            f"{dropped:7,} rows ({dropped / client_rows:.2%})")

    if args.json:
        Path(args.json).write_text(json.dumps({
            "rows": total, "gaps": gaps, "boundary": args.boundary,
            "month_group": {k: dict(v) for k, v in sorted(month_group.items())},
            "month_fallback": dict(month_fallback), "month_signed": dict(month_signed),
            "month_generic": dict(month_generic),
            "dist": {k: dict(v) for k, v in dist.items()},
            "dist_rows": {k: dict(v) for k, v in dist_rows.items()},
        }, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
