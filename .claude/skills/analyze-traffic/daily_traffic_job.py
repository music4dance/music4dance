#!/usr/bin/env python3
"""The daily traffic digest, run by launchd on the Mac mini (about 06:00 local time).

    python -I .claude/skills/analyze-traffic/daily_traffic_job.py [--day YYYY-MM-DD] [--no-send]

Steps (see architecture/plans/site-monitoring-and-alerting.md, section 3):

1. git pull --ff-only, when the checkout is clean and on main (skipped otherwise, and the
   digest says so), so the bot classification and throttle settings stay current.
2. fetch_logs.py requests and http, for the last 26 hours (incremental), and app-log (the App
   Service warnings and errors, from blob) for 2 days, so a morning triage (the triage-logs
   skill) has every source on disk without signing in to Azure.
3. analyze_http_logs.py --json for the previous UTC day, and for any of the 14 days before
   it that has no summary yet (so the baseline fills in after a gap or on first run).
4. traffic_digest.py for that day: a plain daily email on Mondays, and an INCIDENT email
   whenever a flag fires.

If any step fails, the job emails `[m4d traffic] job failed` with the error, so a broken
job can't go quiet. A missing digest by 07:00 means the Mac mini or the job is down.
"""

import argparse
import subprocess
import sys
import traceback
from datetime import datetime, timedelta, timezone
from pathlib import Path

SKILL = Path(__file__).resolve().parent
REPO = SKILL.parents[2]              # .claude/skills/analyze-traffic -> repo root
REPORTS = REPO / "local/logs/reports"
PY = sys.executable
BASELINE_HOURS = 16 * 24
COMPLETE_AFTER = timedelta(hours=2)  # how long after a UTC day ends its request log is complete


def run(*cmd, cwd=REPO, capture=False):
    print("+", " ".join(str(c) for c in cmd), flush=True)
    result = subprocess.run([str(c) for c in cmd], cwd=cwd, capture_output=capture, text=True)
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "").strip()[-2000:] if capture else ""
        raise RuntimeError(f"{' '.join(str(c) for c in cmd[:3])} exited {result.returncode}\n{detail}")
    return result.stdout if capture else ""


def update_checkout():
    """Pull main when it's safe to; return a note for the digest either way."""
    branch = run("git", "rev-parse", "--abbrev-ref", "HEAD", capture=True).strip()
    dirty = run("git", "status", "--porcelain", capture=True).strip()
    if branch != "main" or dirty:
        return f"git pull skipped (branch {branch}, {'uncommitted changes' if dirty else 'clean'})"
    try:
        run("git", "pull", "--ff-only", "--quiet")
    except RuntimeError as failed:  # the checkout still works; say so rather than stop the digest
        return f"git pull failed, using the checkout as it is: {str(failed).splitlines()[0]}"
    return "git pull: main up to date"


def fetch():
    # Requests cover the 14-day baseline too (blob keeps 30 days; only missing or grown files are
    # downloaded, so the normal run costs little). The platform log only needs the new day.
    run(PY, "-I", SKILL / "../analyze-logs/fetch_logs.py", "requests", "--hours", str(BASELINE_HOURS))
    run(PY, "-I", SKILL / "../analyze-logs/fetch_logs.py", "http", "--hours", "26")


def fetch_app_log():
    """The app log (warnings and errors) for the morning triage. The digest doesn't use it, so a
    failure here is a line in the job log, not a failed job."""
    try:
        run(PY, "-I", SKILL / "../analyze-logs/fetch_logs.py", "app-log", "--days", "2", capture=True)
    except RuntimeError as failed:
        print(f"App log fetch failed:\n{failed}", flush=True)  # the full error, for the job log
        return f"App log fetch failed (the triage will lack warnings and errors): {str(failed).splitlines()[0]}"
    return None


def needs_summary(day):
    """True when the day has no summary, or has one written before its logs could be complete.

    The app request log reaches blob storage up to about an hour late, so a summary written
    before COMPLETE_AFTER past the day's end may cover only part of it (a manual run during
    the day, or the first install run). Rebuild those rather than compare a partial day.
    """
    summary = REPORTS / f"traffic-{day}.json"
    if not summary.exists():
        return True
    written = datetime.fromtimestamp(summary.stat().st_mtime, timezone.utc)
    day_end = datetime(day.year, day.month, day.day, tzinfo=timezone.utc) + timedelta(days=1)
    return written < day_end + COMPLETE_AFTER


def summarize(day):
    """Write traffic-<day>.md and traffic-<day>.json for one UTC day from the app request log."""
    REPORTS.mkdir(parents=True, exist_ok=True)
    nxt = day + timedelta(days=1)
    md = REPORTS / f"traffic-{day}.md"
    result = subprocess.run(
        [PY, "-I", SKILL / "analyze_http_logs.py", "local/logs/requests",
         "--since", f"{day}T00:00", "--until", f"{nxt}T00:00",
         "--json", REPORTS / f"traffic-{day}.json"],
        cwd=REPO, capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"analyze_http_logs.py failed for {day}: {(result.stderr or result.stdout)[-1500:]}")
    md.write_text(result.stdout, encoding="utf-8")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--day", help="UTC day to report (default: yesterday UTC)")
    ap.add_argument("--no-send", action="store_true", help="build the digest but don't send it")
    ap.add_argument("--skip-fetch", action="store_true", help="use the logs already on disk")
    args = ap.parse_args()

    now = datetime.now(timezone.utc)
    day = datetime.fromisoformat(args.day).date() if args.day else now.date() - timedelta(days=1)
    notes = []

    notes.append(update_checkout())
    if not args.skip_fetch:
        fetch()
        note = fetch_app_log()
        if note:
            notes.append(note)

    # Baseline days first. A baseline day with no records is skipped (the request log only
    # began 2026-11-17, and the digest says how many days it compared against).
    for back in range(14, 0, -1):
        d = day - timedelta(days=back)
        if needs_summary(d):
            print(f"Summarizing baseline day {d}", flush=True)
            try:
                summarize(d)
            except RuntimeError as skipped:
                print(f"Skipping {d}: {skipped}", flush=True)
    if needs_summary(day):
        print(f"Summarizing {day}", flush=True)
        summarize(day)   # raises if the request log has no records for the day

    send_args = [PY, "-I", SKILL / "traffic_digest.py", "--day", str(day)]
    if not args.no_send:
        send_args.append("--send")
        if now.weekday() == 0:          # Monday: the plain daily email doubles as the weekly summary
            send_args.append("--plain-daily")
    print("\n".join(notes), flush=True)
    run(*send_args)


def fail(error):
    """Tell the admins the job failed, through the same mail path; print if that fails too."""
    print(error, file=sys.stderr)
    try:
        sys.path.insert(0, str(SKILL))
        from traffic_mail import send
        send("[m4d traffic] job failed", "The daily traffic job failed. Error:\n\n" + error[-4000:] +
             "\n\nThe logs and reports are on the Mac mini under local/logs/.")
    except Exception as mail_error:  # the mail path itself is the thing that may be broken
        print(f"Could not send the failure email either: {mail_error}", file=sys.stderr)


if __name__ == "__main__":
    try:
        main()
    except SystemExit:
        raise
    except Exception:
        fail(traceback.format_exc())
        sys.exit(1)
