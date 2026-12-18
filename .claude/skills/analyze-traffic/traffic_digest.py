#!/usr/bin/env python3
"""Compare one day's traffic summary with the previous 14 days and write the digest.

Reads the JSON that analyze_http_logs.py --json writes (local/logs/reports/traffic-<date>.json)
and flags what needs attention. Counts and user agents only: no IPs or query strings.
Each flag comes with a suggested next step (plain text, no model call), so the email says
what to look at and where in the Mac mini's full report.

    python -I .claude/skills/analyze-traffic/traffic_digest.py --day 2026-12-04 [--send]

Without --send it prints the subject and body and writes them to
local/logs/reports/digest-<date>.txt. The daily job (daily_traffic_job.py) runs it with
--send.

    python -I .claude/skills/analyze-traffic/traffic_digest.py --rolling [--send]

The early warning: the same checks on the last 24 hours (traffic-rolling.json, which the job's
4-hourly runs write), against the same daily baseline. It mails `[m4d traffic] EARLY WARNING`
only when a flag fires that hasn't been mailed in the last 24 hours (early-warning-sent.json),
so a scraper that runs all day sends one email, not six. Recipients and the sender come from ~/Library/Application Support/m4d-traffic/traffic-digest.json (outside the repo);
see the daily section of architecture/plans/site-monitoring-and-alerting.md.
"""

import argparse
import json
import statistics
import sys
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import ua_rotation  # noqa: E402  (beside this script; -I leaves the script's folder off sys.path)

BASELINE_DAYS = 14
MIN_BASELINE = 3          # fewer prior days than this and the ratio checks are skipped
TOP_AGENTS = 20           # "new agent" is judged on the day's top 20 by server time
DISTRIBUTED_IPS = 1000    # one user agent from this many IPs: the residential-proxy signature ...
GROUP_RATIO = 2.0         # ... and above this multiple of its median IPs; also the multiple for
                          # group pages or server time above the median ...
GROUP_MIN = {"pages": 500, "server_ms": 60_000}  # ... by at least this much, so a group that
                          # usually costs seconds doesn't flag over a few more seconds
ERROR_RATIO = 3.0         # 499 or 5xx above this multiple of the median ...
ERROR_MIN = 10            # ... and at least this many, so a quiet baseline of 0 doesn't cry wolf
PEOPLE_FLOOR = 0.5        # people page views below this fraction of the median
PAGE_P95_MS = 1000
VERIFIED_GROUPS = {"platform", "search", "ai", "seo", "social"}
MINUTE_P95_MS = 3000      # a minute slower than this is reported ...
MINUTE_FLAG_MS = 30_000   # ... but only flagged above this. Azure Search pauses for a few seconds
                          # about every 12 hours (the runbook's `took Ns` row), which puts a
                          # 5-20 s minute in almost every day; the scraper waves that hurt reached
                          # 60-100 s and came with 5xx (flagged on their own) ...
SLOW_MINUTES_USUAL = 4    # ... unless the day had more minutes over 3 s than the pauses explain
                          # (1 to 4 a day, 2026-11-20 to 12-06): then something else was slow too
COST_RISE_MS = 10_000     # a group's page jump that cost under GROUP_MIN server time is a note
                          # (scanner 404s, crawler 308s), unless its server time also rose
                          # GROUP_RATIO times its median and by at least this much
# Known, self-paced callers (agent, group) left out of the new-agent and group checks.
# Names are analyze_http_logs.py's FAMILIES names; they still appear in the email's tables.
# Empty on purpose (2026-12-11): the private library matcher and 5Six7Eight are tracked like
# any other caller for now, so their runs flag. If more callers like them turn up, give them a
# group of their own with its own limits rather than exempting them here.
POLITE_AGENTS = set()
DISTRIBUTED_UA_IPS = 300  # an exact string behind a distributed family is listed from this many IPs ...
DISTRIBUTED_UA_MAX = 15   # ... and above GROUP_RATIO times its usual IPs, at most this many
EARLY_REPEAT = timedelta(hours=24)  # an early-warning flag isn't mailed again within this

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


def group_without_polite(summary, group, field):
    """A group's pages or server time for one day, less what POLITE_AGENTS contributed."""
    total = summary["groups"].get(group, {}).get(field, 0)
    polite = sum(a.get(field, 0) for a in summary["agents"]
                 if a["group"] == group and agent_key(a) in POLITE_AGENTS)
    return total - polite


def agent_ips(summary, key):
    """IPs one agent used that day; 0 when it didn't appear (the summary lists every agent)."""
    return next((a["ips"] for a in summary["agents"] if agent_key(a) == key), 0)


def exact_strings(today, prior, family):
    """The exact user-agent strings of one family that were seen from DISTRIBUTED_UA_IPS or more
    IPs today and more than GROUP_RATIO times their median, with that median as "usual"
    (None when no baseline day lists exact strings yet; summaries before 2026-12-17 don't)."""
    listed = [s for s in prior if "user_agents" in s]
    found = []
    for u in today.get("user_agents", []):
        if u["agent"] != family or u["ips"] < DISTRIBUTED_UA_IPS:
            continue
        usual = (median([next((x["ips"] for x in s["user_agents"] if x["ua"] == u["ua"]), 0)
                         for s in listed]) if listed else None)
        if usual is None or u["ips"] > GROUP_RATIO * usual:
            found.append({**u, "usual": usual})
    return found[:DISTRIBUTED_UA_MAX]


def check(today, prior, report=None):
    """Return (flags, notes, actions, keys). Each flag is one line for the top of the email,
    with a stable key (keys[i] for flags[i]) the early warning uses to avoid repeats; each
    action is the suggested next step for a flag, listed once, in the order they fired."""
    flags, notes, actions, keys = [], [], [], []
    report = report or f"local/logs/reports/traffic-{today['date']}.md"

    def flag(text, action, key):
        flags.append(text)
        keys.append(key)
        if action not in actions:
            actions.append(action)

    have_baseline = len(prior) >= MIN_BASELINE
    if not have_baseline:
        notes.append(f"Baseline has {len(prior)} prior day(s); ratio checks wait for {MIN_BASELINE}.")

    # New user agents in today's top 20 by server time.
    seen = {agent_key(a) for s in prior for a in s["agents"]}
    if prior:
        for a in today["agents"][:TOP_AGENTS]:
            if agent_key(a) not in seen and agent_key(a) not in POLITE_AGENTS:
                flag(f"New agent in the top {TOP_AGENTS}: \"{a['agent']}\" ({a['group']}), "
                     f"{a['requests']:,} requests from {a['ips']:,} IPs",
                     f"New agent \"{a['agent']}\": find it in the Top {TOP_AGENTS} table of {report}. "
                     "If it's a crawler the throttle or spider list doesn't cover, add it to "
                     "App Configuration (CrawlerThrottle or IsSpider). If it's a person's browser, no action.",
                     f"new-agent|{a['agent']}|{a['group']}")

    # One user agent from a crowd of IPs. Search, AI and SEO crawlers legitimately use many
    # IPs, so only the groups that aren't identified as crawlers are judged. Thousands of IPs
    # behind "Chrome desktop" is every day's background, so with a baseline the crowd must
    # also be GROUP_RATIO times that agent's usual size.
    for a in today["agents"]:
        if a["ips"] <= DISTRIBUTED_IPS or a["group"] in VERIFIED_GROUPS:
            continue
        usual = ""
        if have_baseline:
            med = median([agent_ips(s, agent_key(a)) for s in prior])
            if a["ips"] <= GROUP_RATIO * med:
                continue
            usual = f", {a['ips'] / med:.1f}x the 14-day median of {med:,.0f}" if med else ", new"
        strings = exact_strings(today, prior, a["agent"])
        rot = ua_rotation.rotation(strings)
        detail = (f"; {len(rot)} exact strings in near-equal shares (a rotation list)" if rot
                  else f"; {len(strings)} exact string(s) behind it" if strings else "")
        flag(f"Distributed agent: \"{a['agent']}\" ({a['group']}) from {a['ips']:,} IPs{usual} "
             f"({a['requests']:,} requests, {a['cookieless_pct']}% without cookies){detail}",
             "\n".join([
                 f"Distributed agent \"{a['agent']}\": per-IP rate limits won't catch many IPs making one "
                 "or two requests each. Check the subnet table in " + report + " to see whether the IPs "
                 "cluster; single IPs that dominate the Top 20 IPs table can be blocked directly."
                 + (" The exact user-agent strings behind it (IPs today, usual IPs a day; 0 means under 100):" if strings else
                    " No single exact string reached " f"{DISTRIBUTED_UA_IPS} IPs, so match on the paths it "
                    "hits instead (a Cloudflare rule in Log mode first)."),
                 *ua_rotation.describe(strings, "usual")]),
             f"distributed|{a['agent']}")

    # Groups whose pages or server time jumped.
    for g in today["groups"]:
        if not have_baseline:
            break
        for field, label in (("pages", "pages"), ("server_ms", "server time")):
            now = group_without_polite(today, g, field)
            med = median([group_without_polite(s, g, field) for s in prior])
            if med and now > GROUP_RATIO * med and now - med >= GROUP_MIN[field]:
                text = f"{g}: {label} {now:,} is {now / med:.1f}x the 14-day median ({med:,.0f})"
                # More pages that cost the server almost nothing (a scanner's burst of 404s, a
                # crawler's 308s) are worth a line, not an incident. A cheap group whose cost rose
                # with its pages (a flood of cached pages) still flags
                cost = group_without_polite(today, g, "server_ms")
                usual_cost = median([group_without_polite(s, g, "server_ms") for s in prior])
                cost_rose = cost > GROUP_RATIO * usual_cost and cost - usual_cost >= COST_RISE_MS
                if field == "pages" and cost < GROUP_MIN["server_ms"] and not cost_rose:
                    notes.append(f"{text}, but only {fmt_ms(cost)} of server time")
                    continue
                flag(text,
                     "A group's pages or server time jumped: see \"Page paths by group\" and the hourly table in "
                     f"{report} for which paths and hours. If it's a crawler, tighten its throttle. If it's "
                     "people, check referrers.",
                     f"group|{g}|{field}")

    # Latency.
    p95 = (today.get("page_ms") or {}).get("p95")
    if p95 is not None and p95 > PAGE_P95_MS:
        flag(f"Page p95 {p95:,} ms for the day (over {PAGE_P95_MS:,} ms)",
             f"Page p95 is high for the day: see \"Slowest page paths\" in {report}. Then run analyze-logs "
             "for the same day and look for exceptions or slow database calls.",
             "page-p95")
    worst = today.get("worst_minute")
    slow_minutes = today.get("minutes_over_3s", 0)
    if (worst and MINUTE_P95_MS < worst["p95_ms"] <= MINUTE_FLAG_MS
            and slow_minutes <= SLOW_MINUTES_USUAL):
        notes.append(f"Worst minute {worst['minute']}: page p95 {worst['p95_ms']:,} ms over "
                     f"{worst['pages']:,} pages, {slow_minutes} minute(s) over {MINUTE_P95_MS:,} ms in "
                     f"the day. Not flagged: under {MINUTE_FLAG_MS:,} ms and no more slow minutes than "
                     "the twice-daily Search pause gives. Not checked against the app log")
    elif worst and worst["p95_ms"] > MINUTE_P95_MS:
        flag(f"Worst minute {worst['minute']}: page p95 {worst['p95_ms']:,} ms over "
             f"{worst['pages']:,} pages, {slow_minutes} minute(s) over {MINUTE_P95_MS:,} ms in the day",
             f"Slow minute {worst['minute']} UTC: run analyze-logs for that minute (the app request log and "
             "the App Service log for the same time) to see whether it's exceptions, timeouts, or a burst "
             "of traffic on the same paths.",
             "slow-minute")

    # Client give-ups and server errors.
    if have_baseline:
        for key, label in (("499", "Client give-ups (499)"), ("5xx", "Server errors (5xx)")):
            now = today["status"].get(key, 0)
            med = median([s["status"].get(key, 0) for s in prior])
            if now >= ERROR_MIN and now > ERROR_RATIO * med:
                flag(f"{label}: {now:,} against a 14-day median of {med:,.0f}",
                     f"{label} is up: run analyze-logs for the day to group the errors and match them to "
                     f"their requests; the status table in {report} shows which groups got them.",
                     f"status|{key}")

        # People being blocked or throttled.
        now = today["people_page_views"]
        med = median([s["people_page_views"] for s in prior])
        if med and now < PEOPLE_FLOOR * med:
            flag(f"People page views {now:,} are under half the 14-day median ({med:,.0f}): "
                 f"check for blocking or throttling",
                 "People views dropped: check Cloudflare Security Events for blocks on the paths real visitors "
                 "use, and check whether CrawlerThrottle is catching real browsers (the replay in the report).",
                 "people-floor")

    return flags, notes, actions, keys


def fmt_ms(ms):
    return f"{ms / 3.6e6:.2f} h" if ms >= 3.6e6 else f"{ms / 6e4:,.1f} min"


def render(today, flags, notes, actions, report=None, heading=None):
    day = today["date"]
    report = report or f"local/logs/reports/traffic-{day}.md"
    lines = [heading, ""] if heading else []
    if flags:
        lines.append("Flags:")
        lines += [f"  - {f}" for f in flags]
    else:
        lines.append("No flags. Nothing new or abnormal in the day's traffic.")
    lines += [""] + [f"Note: {n}" for n in notes] + ([""] if notes else [])

    if actions:
        lines.append("Suggested next steps:")
        lines += [f"  {i}. {a}" for i, a in enumerate(actions, 1)]
        lines.append("")

    p = today.get("page_ms") or {}
    span = (f"{today['window'][0].replace('T', ' ')[:16]} to {today['window'][1].replace('T', ' ')[:16]}"
            if heading else day)
    lines += [
        f"Totals for {span} (UTC; source: {today['source']} log):",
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
    lines += ["", f"Full report on the Mac mini: {report}",
              "No IPs or query strings are in this email."]
    return "\n".join(lines)


def build(day):
    today = load_day(day)
    if today is None:
        raise SystemExit(f"No summary for {day}: run analyze_http_logs.py --json first")
    prior = baseline(day)
    flags, notes, actions, _ = check(today, prior)
    subject = "[m4d traffic] INCIDENT" if flags else "[m4d traffic] daily"
    return subject, render(today, flags, notes, actions), flags


ROLLING = REPORTS / "traffic-rolling.json"
EARLY_SENT = REPORTS / "early-warning-sent.json"


def build_rolling(now):
    """(subject, body, new_keys) for the last 24 hours. new_keys are the flags not mailed within
    EARLY_REPEAT; the email goes out only when there are some."""
    if not ROLLING.exists():
        raise SystemExit(f"No {ROLLING}: run analyze_http_logs.py --json for the last 24 hours first")
    today = json.loads(ROLLING.read_text(encoding="utf-8"))
    end_day = date.fromisoformat(today["window"][1][:10])
    report = "local/logs/reports/traffic-rolling.md"
    flags, notes, actions, keys = check(today, baseline(end_day), report)
    sent = json.loads(EARLY_SENT.read_text(encoding="utf-8")) if EARLY_SENT.exists() else {}
    new_keys = [k for k in dict.fromkeys(keys)
                if k not in sent or now - datetime.fromisoformat(sent[k]) >= EARLY_REPEAT]
    marked = [f"{f} (NEW)" if k in new_keys else f"{f} (mailed earlier)" for f, k in zip(flags, keys)]
    heading = ("Early warning: the last 24 hours of traffic, checked against the daily 14-day baseline. "
               "Only flags not mailed in the last 24 hours trigger this email; the morning digest covers "
               "the whole day.")
    return "[m4d traffic] EARLY WARNING", render(today, marked, notes, actions, report, heading), new_keys


def record_sent(keys, now):
    sent = json.loads(EARLY_SENT.read_text(encoding="utf-8")) if EARLY_SENT.exists() else {}
    sent = {k: v for k, v in sent.items() if now - datetime.fromisoformat(v) < 2 * EARLY_REPEAT}
    sent.update({k: now.isoformat() for k in keys})
    EARLY_SENT.write_text(json.dumps(sent, indent=1) + "\n", encoding="utf-8")


def main_rolling(send):
    now = datetime.now(timezone.utc)
    subject, body, new_keys = build_rolling(now)
    REPORTS.mkdir(parents=True, exist_ok=True)
    (REPORTS / "digest-rolling.txt").write_text(f"Subject: {subject}\n\n{body}\n", encoding="utf-8")
    if not send:
        print(f"Subject: {subject}\n\n{body}\n\n(would mail: {'yes' if new_keys else 'no, nothing new'})")
        return 0
    if not new_keys:
        print("Early warning: no new flags in the last 24 hours. Nothing sent.")
        return 0
    sys.path.insert(0, str(Path(__file__).parent))
    from traffic_mail import send as send_mail  # imported late: needs the azure-communication-email venv
    send_mail(subject, body)
    record_sent(new_keys, now)
    print(f"Sent: {subject} ({', '.join(new_keys)})")
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--day", help="UTC day to report, YYYY-MM-DD (default: yesterday UTC)")
    ap.add_argument("--send", action="store_true", help="send the email (else print it)")
    ap.add_argument("--plain-daily", action="store_true",
                    help="send a plain daily email even with no flags (the Monday weekly summary)")
    ap.add_argument("--rolling", action="store_true",
                    help="the early warning: check traffic-rolling.json (the last 24 hours) instead of a day")
    args = ap.parse_args()
    if args.rolling:
        return main_rolling(args.send)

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
