"""Exact user-agent strings behind a distributed scraper, and a Cloudflare rule for them.

A scraper on residential proxies spreads its requests over so many IPs that per-IP limits never
see it, and it usually rotates a short list of exact user-agent strings in near-equal shares
(2026-12-17: 10 mobile strings, ~11,000 IPs each in a day, against a few a day before). Those
exact strings are what a Cloudflare custom rule can match, so the digest and analyze-logs both
report them, with the rule expression ready to paste.

Used by traffic_digest.py (the daily and early-warning emails) and by analyze-logs'
summarize_logs.py. Counts and user agents only: nothing here sees IPs.
"""

NEAR_EQUAL = 1.25   # strings whose IP counts are all within this ratio of each other ...
ROTATION_MIN = 3    # ... and at least this many of them look like a rotation list


def rotation(strings):
    """The largest set of strings (dicts with "ips") whose IP counts are within NEAR_EQUAL of
    each other, if it has at least ROTATION_MIN members; else []. Real browsers' versions
    spread unevenly, a scraper cycling through a list doesn't."""
    best = []
    ordered = sorted(strings, key=lambda s: -s["ips"])
    for i, top in enumerate(ordered):
        group = [s for s in ordered[i:] if s["ips"] * NEAR_EQUAL >= top["ips"]]
        if len(group) > len(best):
            best = group
    return best if len(best) >= ROTATION_MIN else []


def cf_string(value):
    """A Cloudflare Rules language string literal."""
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def cloudflare_expression(user_agents):
    """A custom-rule expression matching exactly these user-agent strings."""
    body = "\n".join(f"  {cf_string(ua)}" for ua in user_agents)
    return f"(http.user_agent in {{\n{body}\n}})"


def describe(strings, baseline_label="usual"):
    """Text lines for the strings (dicts with ua, ips, requests and optional usual), then the
    rotation note and the rule expression. Empty when there are no strings."""
    if not strings:
        return []
    lines = []
    for s in strings:
        usual = s.get("usual")
        usual_text = f", {baseline_label} {usual:,.0f}" if usual is not None else ""
        lines.append(f"      {s['ips']:>7,} IPs, {s['requests']:>7,} requests{usual_text}: {s['ua']}")
    rot = rotation(strings)
    if rot:
        lo, hi = min(s["ips"] for s in rot), max(s["ips"] for s in rot)
        lines.append(f"    {len(rot)} of them have near-equal IP counts ({lo:,}-{hi:,}): a rotation list, "
                     "not real visitors' browsers.")
    chosen = rot or strings
    lines.append("    Cloudflare custom rule (Security > WAF > Custom rules, Edit expression; "
                 "action Managed Challenge, or Block if the challenges get solved):")
    lines += ["      " + line for line in cloudflare_expression([s["ua"] for s in chosen]).splitlines()]
    return lines
