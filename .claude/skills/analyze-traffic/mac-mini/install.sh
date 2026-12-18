#!/usr/bin/env bash
# Installs the daily traffic digest as a launchd agent on this Mac.
#
#   .claude/skills/analyze-traffic/mac-mini/install.sh            # set up venv, write and load the agent
#   .claude/skills/analyze-traffic/mac-mini/install.sh --run-now  # also run the job once, now
#   .claude/skills/analyze-traffic/mac-mini/install.sh --uninstall
#
# Idempotent. The venv (local/traffic-venv) holds azure-communication-email; the
# connection string itself is read from the Keychain at send time, never stored here.
set -euo pipefail

REPO="$(cd "$(dirname "$0")/../../../.." && pwd)"
LABEL="com.music4dance.traffic-digest"
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
VENV="$REPO/local/traffic-venv"
DOMAIN="gui/$(id -u)"

if [[ "${1:-}" == "--uninstall" ]]; then
  launchctl bootout "$DOMAIN/$LABEL" 2>/dev/null || true
  rm -f "$PLIST"
  echo "Removed $LABEL"
  exit 0
fi

mkdir -p "$REPO/local/logs/reports" "$HOME/Library/LaunchAgents" "$HOME/Library/Logs/m4d-traffic"

if [[ ! -x "$VENV/bin/python3" ]]; then
  python3 -m venv "$VENV"
fi
"$VENV/bin/pip" install -q --upgrade azure-communication-email

sed -e "s|__PYTHON__|$VENV/bin/python3|g" \
    -e "s|__REPO__|$REPO|g" \
    -e "s|__HOME__|$HOME|g" \
    "$REPO/.claude/skills/analyze-traffic/mac-mini/$LABEL.plist.template" > "$PLIST"
plutil -lint "$PLIST" >/dev/null

launchctl bootout "$DOMAIN/$LABEL" 2>/dev/null || true
launchctl bootstrap "$DOMAIN" "$PLIST"
echo "Loaded $LABEL: the daily digest at 06:00 local time, early warnings at 10:00, 14:00, 18:00 and 22:00. Log: $HOME/Library/Logs/m4d-traffic/job.log"

if [[ "${1:-}" == "--run-now" ]]; then
  launchctl kickstart -k "$DOMAIN/$LABEL"
  echo "Started one run now; watch $HOME/Library/Logs/m4d-traffic/job.log"
fi
