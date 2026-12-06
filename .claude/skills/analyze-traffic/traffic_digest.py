#!/usr/bin/env python3
"""Compare one day's traffic summary with the previous 14 days and write the digest.

Reads the JSON that analyze_http_logs.py --json writes (local/logs/reports/traffic-<date>.json)
and flags what needs attention. Counts and user agents only: no IPs or query strings.

    python -I .claude/skills/analyze-traffic/traffic_digest.py --day 2026-12-04 [--send]

Without --send it prints the subject and body and writes them to
local/logs/reports/digest-<date>.txt. The daily job (daily_traffic_job.py) runs it with
--send. Recipients and the sender come from ~/Library/Application Support/m4d-traffic/traffic-digest.json (outside the repo);
see the daily section of architecture/plans/site-monitoring-and-alerting.md.
"""

import argparse
import json
import statistics
import sys
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

BASELINE_DAYS = 14
MIN_BASELINE = 3          # fewer prior days than this and the ratio checks are skipped
TOP_AGENTS = 20           # "new agent" is judged on the day's top 20 by server time
DISTRIBUTED_IPS = 1000    # one user agent from this many IPs: the residential-proxy signature
GROUP_RATIO = 2.0         # group pages or server time above this multiple of the median
ERROR_RATIO = 3.0         # 499 or 5xx above this multiple of the median ...
ERROR_MIN = 10            # ... and at least this many, so a quiet baseline of 0 doesn't cry wolf
PEOPLE_FLOOR = 0.5        # people page views below this fraction of the median
PAGE_P95_MS = 1000
VERIFIED_GROUPS = {"platform", "search", "ai", "seo", "social"}
MINUTE_P95_MS = 3000

REPORTS = Path("local/logs/reports")


def load_day(day):
    path = REPORTS / f"traffic-{day.isoformat()}.json"
    if not path.exists():
        return None
    return json.loads(path.read_text(encoding="utf-8"))


def baseline(day):
    """Summaries for the BASELINE_DAYS days before `day` that exist, oldest first."""
    found = []
    for back in range(BASELINE_DAYS, 0, -1):
        s = load_day(day - timedelta(days=back))
        if s is not None:
            found.append(s)
    return found


def median(values):
    return statistics.median(values) if values else 0


def agent_key(a):
    return (a["agent"], a["group"])


def check(today, prior):
    """Return (flags, notes). Each flag is one line for the top of the email."""
    flags, notes = [], []
    have_baseline = len(prior) >= MIN_BASELINE
    if not have_baseline:
        notes.append(f"Baseline has {len(prior)} prior day(s); ratio checks wait for {MIN_BASELINE}.")

    # New user agents in today's top 20 by server time.
    seen = {agent_key(a) for s in prior for a in s["agents"]}
    if prior:
        for a in today["agents"][:TOP_AGENTS]:
            if agent_key(a) not in seen:
                flags.append(f"New agent in the top {TOP_AGENTS}: \"{a['agent']}\" ({a['group']}), "
                             f"{a['requests']:,} requests from {a['ips']:,} IPs")

    # One user agent from a crowd of IPs. Search, AI and SEO crawlers legitimately use many
    # IPs, so only the groups that aren't identified as crawlers are judged.
    for a in today["agents"]:
        if a["ips"] > DISTRIBUTED_IPS and a["group"] not in VERIFIED_GROUPS:
            flags.append(f"Distributed agent: \"{a['agent']}\" ({a['group']}) from {a['ips']:,} IPs "
                         f"({a['requests']:,} requests, {a['cookieless_pct']}% without cookies)")

    # Groups whose pages or server time jumped.
    for g, now in today["groups"].items():
        if not have_baseline:
            break
        for field, label in (("pages", "pages"), ("server_ms", "server time")):
            med = median([s["groups"].get(g, {}).get(field, 0) for s in prior])
            if med and now[field] > GROUP_RATIO * med:
                flags.append(f"{g}: {label} {now[field]:,} is {now[field] / med:.1f}x the 14-day median "
                             f"({med:,.0f})")

    # Latency.
    p95 = (today.get("page_ms") or {}).get("p95")
    if p95 is not None and p95 > PAGE_P95_MS:
        flags.append(f"Page p95 {p95:,} ms for the day (over {PAGE_P95_MS:,} ms)")
    worst = today.get("worst_minute")
    if worst and worst["p95_ms"] > MINUTE_P95_MS:
        flags.append(f"Worst minute {worst['minute']}: page p95 {worst['p95_ms']:,} ms over "
                     f"{worst['pages']:,} pages (over {MINUTE_P95_MS:,} ms)")

    # Client give-ups and server errors.
    if have_baseline:
        for key, label in (("499", "Client give-ups (499)"), ("5xx", "Server errors (5xx)")):
            now = today["status"].get(key, 0)
            med = median([s["status"].get(key, 0) for s in prior])
            if now >= ERROR_MIN and now > ERROR_RATIO * med:
                flags.append(f"{label}: {now:,} against a 14-day median of {med:,.0f}")

        # People being blocked or throttled.
        now = today["people_page_views"]
        med = median([s["people_page_views"] for s in prior])
        if med and now < PEOPLE_FLOOR * med:
            flags.append(f"People page views {now:,} are under half the 14-day median ({med:,.0f}): "
                         f"check for blocking or throttling")

    return flags, notes


def fmt_ms(ms):
    return f"{ms / 3.6e6:.2f} h" if ms >= 3.6e6 else f"{ms / 6e4:,.1f} min"


def render(today, flags, notes, prior):
    day = today["date"]
    lines = []
    if flags:
        lines.append("Flags:")
        lines += [f"  - {f}" for f in flags]
    else:
        lines.append("No flags. Nothing new or abnormal in the day's traffic.")
    lines += [""] + [f"Note: {n}" for n in notes] + ([""] if notes else [])

    p = today.get("page_ms") or {}
    lines += [
        f"Totals for {day} (UTC; source: {today['source']} log):",
        f"  Requests {today['requests']:,}; pages {today['pages']:,}; "
        f"people page views {today['people_page_views']:,}",
        f"  Page latency p50 {p.get('p50', '-')} ms, p95 {p.get('p95', '-')} ms; "
        f"status 429 {today['status'].get('429', 0):,}, 499 {today['status'].get('499', 0):,}, "
        f"5xx {today['status'].get('5xx', 0):,}",
        "",
        "Groups (pages, server time, IPs):",
    ]
    for g, v in today["groups"].items():
        lines.append(f"  {g}: {v['pages']:,} pages, {fmt_ms(v['server_ms'])}, {v['ips']:,} IPs")
    lines += ["", f"Top {TOP_AGENTS} user agents by server time (agent, group, requests, IPs, server time):"]
    for a in today["agents"][:TOP_AGENTS]:
        lines.append(f"  {a['agent']} ({a['group']}): {a['requests']:,} requests, {a['ips']:,} IPs, "
                     f"{fmt_ms(a['server_ms'])}")
    lines += ["", f"Full report on the Mac mini: local/logs/reports/traffic-{day}.md",
              "No IPs or query strings are in this email."]
    return "\n".join(lines)


def build(day):
    today = load_day(day)
    if today is None:
        raise SystemExit(f"No summary for {day}: run analyze_http_logs.py --json first")
    prior = baseline(day)
    flags, notes = check(today, prior)
    subject = "[m4d traffic] INCIDENT" if flags else "[m4d traffic] daily"
    return subject, render(today, flags, notes, prior), flags


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--day", help="UTC day to report, YYYY-MM-DD (default: yesterday UTC)")
    ap.add_argument("--send", action="store_true", help="send the email (else print it)")
    ap.add_argument("--plain-daily", action="store_true",
                    help="send a plain daily email even with no flags (the Monday weekly summary)")
    args = ap.parse_args()

    day = (date.fromisoformat(args.day) if args.day
           else datetime.now(timezone.utc).date() - timedelta(days=1))
    subject, body, flags = build(day)
    REPORTS.mkdir(parents=True, exist_ok=True)
    (REPORTS / f"digest-{day.isoformat()}.txt").write_text(f"Subject: {subject}\n\n{body}\n", encoding="utf-8")

    if not args.send:
        print(f"Subject: {subject}\n\n{body}")
        return 0
    if not flags and not args.plain_daily:
        print(f"No flags for {day}; the plain daily email is only sent on Mondays. Nothing sent.")
        return 0

    sys.path.insert(0, str(Path(__file__).parent))
    from traffic_mail import send  # imported late: needs the azure-communication-email venv
    send(subject, body)
    print(f"Sent: {subject}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
