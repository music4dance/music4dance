"""Send the traffic digest through the existing Azure Communication Services resource.

The connection string lives in the macOS Keychain (service `m4d-traffic-acs`, account
`m4d`), never in the repo or the launchd plist. Sender and recipients come from
~/Library/Application Support/m4d-traffic/traffic-digest.json, for example:

    {"sender": "donotreply@music4dance.net", "recipients": ["admin@example.com"]}

Store the connection string once:

    security add-generic-password -U -s m4d-traffic-acs -a m4d -w '<connection string>'

Needs the azure-communication-email package in the job's venv (see the plan's setup notes).
"""

import json
import subprocess
from pathlib import Path

CONFIG = Path.home() / "Library/Application Support/m4d-traffic/traffic-digest.json"
KEYCHAIN_SERVICE = "m4d-traffic-acs"
KEYCHAIN_ACCOUNT = "m4d"


def load_config():
    if not CONFIG.exists():
        raise SystemExit(f"Missing {CONFIG}: add the sender and recipients (see traffic_mail.py)")
    cfg = json.loads(CONFIG.read_text(encoding="utf-8"))
    if not cfg.get("sender") or not cfg.get("recipients"):
        raise SystemExit(f"{CONFIG} needs \"sender\" and a non-empty \"recipients\" list")
    return cfg


def connection_string():
    result = subprocess.run(
        ["security", "find-generic-password", "-s", KEYCHAIN_SERVICE, "-a", KEYCHAIN_ACCOUNT, "-w"],
        capture_output=True, text=True)
    if result.returncode != 0:
        raise SystemExit(f"No keychain item {KEYCHAIN_SERVICE} for {KEYCHAIN_ACCOUNT}; "
                         "store the ACS connection string (see traffic_mail.py)")
    return result.stdout.strip()


def send(subject, body):
    from azure.communication.email import EmailClient  # imported here: only needed to send

    cfg = load_config()
    client = EmailClient.from_connection_string(connection_string())
    message = {
        "senderAddress": cfg["sender"],
        "recipients": {"to": [{"address": addr} for addr in cfg["recipients"]]},
        "content": {"subject": subject, "plainText": body},
    }
    poller = client.begin_send(message)
    result = poller.result()
    if result.get("status") not in (None, "Succeeded"):
        raise SystemExit(f"ACS did not send the digest: {result.get('status')}")
