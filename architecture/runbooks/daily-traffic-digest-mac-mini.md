# Daily traffic digest on the Mac mini

**Type:** Runbook
**Status:** Current (set up 2026-12-05 on the Mac mini; the launchd agent is installed once the steps below are done)
**Last verified:** 2026-12-17
**Code:** `.claude/skills/analyze-traffic/daily_traffic_job.py`, `.claude/skills/analyze-traffic/traffic_digest.py`, `.claude/skills/analyze-traffic/traffic_mail.py`, `.claude/skills/analyze-traffic/mac-mini/install.sh`

Every morning at about 06:00 the Mac mini downloads the last day of production request logs
(and the app log's warnings and errors, for the morning triage below), summarizes the previous UTC day, compares it with the 14 days before, and emails the admins.
The email is `[m4d traffic] INCIDENT` when something is new or abnormal, and a plain
`[m4d traffic] daily` on Mondays otherwise.

The same job also runs at 10:00, 14:00, 18:00 and 22:00 as an **early warning**: it checks the
last 24 hours against the same baseline and mails `[m4d traffic] EARLY WARNING` only for a flag
it hasn't mailed in the last 24 hours. The daily digest alone reported the 2026-12-17 scraper
about 23 hours after it started; the early warning would have mailed within about 4.
A distributed-agent flag lists the exact user-agent strings behind the family, notes when they
come in near-equal shares (a scraper's rotation list), and gives the Cloudflare rule expression
for them. Design and thresholds: [site-monitoring-and-alerting § 3](../plans/site-monitoring-and-alerting.md#3-daily-traffic-digest-on-the-mac-mini-phase-2).

## What's on the machine

| Path | What |
| --- | --- |
| `local/logs/requests/`, `local/logs/http/`, `local/logs/msc4dnc/LogFiles/Application/` | Downloaded logs (gitignored; kept by `fetch_logs.py`) |
| `local/logs/usage/archive/`, `local/logs/usage/daily/` | The UsageLog export files (`fetch_logs.py usage`; new files only, kept indefinitely). The first run downloads the 320 MB archive. A failed fetch is noted in the digest, not a failed job |
| `local/logs/reports/traffic-<date>.md` | The full daily report (the analyzer's Markdown) |
| `local/logs/reports/traffic-<date>.json` | The counts the digest compares (no IPs, no query strings) |
| `local/logs/reports/digest-<date>.txt` | The email as it was built, whether or not it was sent |
| `local/logs/reports/daily-job-<date>.done` | Written when the daily digest for that UTC day was sent; later runs that day are early warnings |
| `local/logs/reports/traffic-rolling.md`, `traffic-rolling.json`, `digest-rolling.txt` | The early warning's last-24-hours report, counts and email, rewritten each run |
| `local/logs/reports/early-warning-sent.json` | Which early-warning flags were mailed when, so each is mailed at most once a day |
| `~/Library/Logs/m4d-traffic/job.log` | The job's output (launchd writes here; launchd can't write to the DATA volume) |
| `~/Library/Application Support/m4d-traffic/traffic-digest.json` | Sender and recipients (outside the repo; see setup step 3) |
| `local/traffic-venv/` | Python venv with `azure-communication-email` (created by `install.sh`) |
| macOS Keychain, `m4d-traffic-acs` | The Azure Communication Services connection string |
| `~/Library/LaunchAgents/com.music4dance.traffic-digest.plist` | The schedule (rendered from the template by `install.sh`) |

## One-time setup

Work through these in order. Steps 1 to 3 need the owner; the rest is scripted.

1. **Azure sign-in for this machine.** `az login --tenant 77fd022e-b4cb-4681-aa1d-c4f8ec6bec90 --use-device-code`
   (the music4dance tenant). This is for interactive checks; the job itself signs in as the
   service principal from step 2, in its own config directory.

2. **Service principal that can only read the logs.** A dedicated principal with
   **Storage Blob Data Reader** on storage account `m4dlogs` and nothing else, signed in with a
   certificate (no client secret). A personal login on an unattended machine would carry far
   more access than the job needs. Run these in order, from any folder:

   ```bash
   # a. Certificate, kept outside the repo and readable only by you
   mkdir -p "$HOME/Library/Application Support/m4d-traffic" && cd "$HOME/Library/Application Support/m4d-traffic"
   openssl req -x509 -newkey rsa:2048 -sha256 -days 730 -nodes \
     -keyout key.pem -out cert.pem -subj "/CN=m4d-traffic-digest"
   # login needs the key and certificate in one file
   cat key.pem cert.pem > m4d-traffic.pem
   chmod 600 key.pem m4d-traffic.pem && rm key.pem

   # b. Create the principal with the reader role on m4dlogs only. Output has "appId": keep it.
   az ad sp create-for-rbac --name m4d-traffic-digest --create-password false \
     --cert @"$HOME/Library/Application Support/m4d-traffic/cert.pem" \
     --role "Storage Blob Data Reader" \
     --scopes /subscriptions/35a37095-adba-4229-a691-e55bf38ecf36/resourceGroups/m4d-Web/providers/Microsoft.Storage/storageAccounts/m4dlogs \
     -o json

   # c. Sign the job's own config in as the principal (kept apart from your personal az login)
   AZURE_CONFIG_DIR=$HOME/.azure-m4d-traffic az login --service-principal \
     -u <appId from b> --certificate "$HOME/Library/Application Support/m4d-traffic/m4d-traffic.pem" \
     --tenant 77fd022e-b4cb-4681-aa1d-c4f8ec6bec90

   # d. Check: the principal is who you think, and it can read blobs (and nothing else)
   AZURE_CONFIG_DIR=$HOME/.azure-m4d-traffic az account show -o table
   AZURE_CONFIG_DIR=$HOME/.azure-m4d-traffic az storage blob list --account-name m4dlogs \
     --container-name app-request-logs --auth-mode login --num-results 3 -o table
   ```

   - The subscription is `35a37095-…` ("Visual Studio Enterprise"); the storage account is in
     resource group `m4d-Web`. Those IDs are the ones `az` printed for `m4dlogs`.
   - Step b needs **Owner** or **User Access Administrator** on the storage account or its
     subscription (the owner has Owner on the subscription).
   - Keep the certificate's expiry (two years, from step a) on a calendar reminder.
   - Certificate: `cert.pem` is the public part (uploaded in b). `m4d-traffic.pem` holds the
     private key, so keep it `chmod 600`, outside the repo.

   The one-time grant for a personal account is in [read-production-logs](read-production-logs.md)
   (HTTP request logs, step 1); the service principal is the same grant, scoped down.

3. **Email settings.**
   - Store the Azure Communication Services connection string in the Keychain. It isn't in the
     repo or the plist:

     ```bash
     security add-generic-password -U -s m4d-traffic-acs -a m4d -w '<connection string>'
     ```

   - Create `~/Library/Application Support/m4d-traffic/traffic-digest.json` (outside the repo, next to the certificate):

     ```json
     {"sender": "donotreply@music4dance.net", "recipients": ["<admin address>", "..."]}
     ```

     The recipients are the `ServiceHealth:AdminNotifications` list the site's health emails
     go to. The sender is a verified sender on the ACS resource.

4. **Install the schedule.** From the repo root:

   ```bash
   .claude/skills/analyze-traffic/mac-mini/install.sh --run-now
   ```

   This creates the venv, renders and loads the launchd agent, and starts one run now. Check
   `~/Library/Logs/m4d-traffic/job.log`. The first run fills in the 14-day baseline (one summary per
   day, from the request log that began 2026-11-17), so it takes longer than later runs.

## Checking that it ran

- The digest arrives by about 06:05 local time. **No email by 07:00 means the Mac mini
  is asleep or off, or the job died before it could send.** A failure that got as far as
  sending says `[m4d traffic] job failed` with the error.
- `~/Library/Logs/m4d-traffic/job.log` has the full output of the last run.
- `launchctl print gui/$(id -u)/com.music4dance.traffic-digest` shows whether the agent is loaded
  and when it last ran.
- Run it by hand for any day: `python -I .claude/skills/analyze-traffic/daily_traffic_job.py --day 2026-12-04 --no-send`
  (drop `--no-send` to send). Add `--skip-fetch` to use the logs already on disk.
- A day's summary written less than two hours after that UTC day ended (a run during the day,
  or the first install run) may cover only part of it, so the job rebuilds it on its next run
  rather than reuse it. Summaries from before 2026-12-17 have no exact user-agent list, so the
  job rebuilds those too, once.
- Run the early warning by hand: `python -I .claude/skills/analyze-traffic/daily_traffic_job.py --early --no-send`.
  A failed early-warning run is only logged in `job.log`; the next daily run mails failures.
- **After pulling the 2026-12-17 change (early warning), run `install.sh` once** so launchd picks
  up the new schedule. Until then the job still runs only at 06:00.

The Mac mini must be awake at 06:00 to send on time. launchd runs a missed job when the Mac
wakes, so a sleeping machine delays the email rather than skipping it.

## Morning triage from a remote session

The job leaves every source on disk: the request log, the platform HTTP log, and the app log
(warnings and errors, `fetch_logs.py app-log --days 2`, read with the job's service principal).
So a Claude Code session on the Mac mini can triage them without signing in to Azure:

- **Ask for it:** "triage this morning's logs" (or `/triage-logs`). The `triage-logs` skill runs
  the analyze-logs and analyze-traffic passes on what's on disk, never downloads, reports
  mitigations for both, and opens one PR for any fixes or doc updates.
- **No prompts:** `.claude/settings.local.json` on the Mac mini (gitignored) sets
  `"permissions": {"defaultMode": "auto"}`, so sessions started in the repo begin in auto mode.
  Start the detached session from the repo root (`claude`, or `claude --permission-mode auto`
  explicitly). A session that was already running keeps its mode: restart it, or press
  Shift+Tab to cycle to auto. The first time, Claude Code asks once to opt in to auto mode;
  accept it at the terminal. The committed `.claude/settings.json` also allows the skills'
  scripts, the git and `gh pr` commands a triage needs, builds, the server test projects (never
  SelfCrawler), and read-only `az` queries, and it denies force pushes, pushes to `main`
  (refspecs included), and writes to App Configuration and app settings.
- If the job didn't run (no digest that morning), the triage says so. Fetch with the commands in
  the analyze skills, or run the job by hand (above).

## Changing it

- A slow minute of 3 to 30 s p95 flags (INCIDENT) only when the day had more than 4 minutes
  over 3 s; one over 30 s always flags. A group's page jump flags only when the group also cost
  a server-minute, or its server time rose 2x its median and by 10 s. Below that each is a
  `Note:` line. Azure Search pauses twice a day put one to four 5 to 20 s minutes in almost
  every day, and scanner bursts are thousands of 404s at no cost, so until 2026-12-07 every
  digest was an INCIDENT.
- Thresholds and flags live in `traffic_digest.py` (`check()`); the plan's table is the
  starting point, and the first weeks of digests are how they get tuned. Each flag's suggested
  next step is written beside it in `check()`, so change the two together.
- To remove the schedule: `.claude/skills/analyze-traffic/mac-mini/install.sh --uninstall`.
- To change the times: edit the `StartCalendarInterval` in the template and run `install.sh` again.
  The first run at least 12 hours after a UTC day ends sends that day's digest (`DAILY_AFTER` in
  `daily_traffic_job.py`); every other run is an early warning.
- Known gap: the job uses the analyzer's default `IsSpider` lists and throttle settings from
  `m4d/appsettings.json`. If production's App Configuration overrides them, the replay in
  the report will be slightly off. Compare with step 3 of the
  [analyze-traffic skill](../../.claude/skills/analyze-traffic/SKILL.md) when it matters.
