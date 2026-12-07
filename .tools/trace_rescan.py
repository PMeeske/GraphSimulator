"""Re-scan of every trace.jsonl below a directory for credentials. Prints names and counts, never a value.
The name rule mirrors src/GraphSimulator.Core/Serialization/SecretRedaction.cs; the needles (seed password, bridge keys of
the runs, seed app secrets) and the JWT shape are independent of it.
A value that is itself a redaction mark does not count.
usage: trace_rescan.py [root]   (default: $TMPDIR); exit 1 when a trace has something to look at"""
import collections
import json
import os
import re
import sys
import urllib.parse

GS = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(GS, "tests", "e2e"))
import harness  # noqa: E402

ROOT = sys.argv[1] if len(sys.argv) > 1 else os.environ.get("TMPDIR", "/tmp")
MARKER, URL_MARKER = "(omitted: secret)", "omitted-secret"
# What stands for a removed value: the simulator's two marks and the one of the inventory recorder (its trace-preload.mjs
# writes `<redacted>`; that trace is the app's own unit tests, not a simulator trace).
REDACTED = {"", MARKER, URL_MARKER, "<redacted>"}
ANYWHERE = ("password", "passwd", "passphrase", "secret")
AT_END = ("token", "key", "assertion", "signature", "connectionstring", "credential", "authorization")
NOT_END = ("skiptoken", "deltatoken", "continuationtoken", "nexttoken", "pagetoken", "publickey")
QUERY_ONLY = {"sig", "code"}
JWT = re.compile(r"eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*")
PRUNE = {"node_modules", ".git", "app", "dev-proxy", "devproxy-home", "vault"}


def is_secret_name(name):
    key = "".join(c.lower() for c in name if c.isalnum())
    if any(word in key for word in ANYWHERE):
        return True
    singular = key.rstrip("0123456789")
    singular = singular[:-1] if singular.endswith("s") else singular
    return any(singular.endswith(word) for word in AT_END) and not any(singular.endswith(word) for word in NOT_END)


def walk(node, below, hits, jwts, name=""):
    if isinstance(node, dict):
        for key, value in node.items():
            secret = is_secret_name(key)
            if isinstance(value, str):
                if (secret or (below and key.lower() == "value")) and value not in REDACTED:
                    hits["json:" + key] += 1
                if JWT.search(value):
                    jwts["json:" + key] += 1
            elif isinstance(value, list) and secret:
                for item in value:
                    if isinstance(item, str):
                        if item not in REDACTED:
                            hits["json:" + key + "[]"] += 1
                    else:
                        walk(item, True, hits, jwts, key)
            else:
                walk(value, below or secret, hits, jwts, key)
    elif isinstance(node, list):
        for item in node:
            walk(item, below, hits, jwts, name)
    elif isinstance(node, str) and JWT.search(node):
        jwts["json:" + name + "[]"] += 1


def body(raw, path_names_a_secret, hits, jwts, field):
    if raw is None or raw == "":
        return
    if not isinstance(raw, str):
        walk(raw, path_names_a_secret, hits, jwts)
        return
    try:
        walk(json.loads(raw), path_names_a_secret, hits, jwts)
        return
    except ValueError:
        pass
    if JWT.search(raw):
        jwts[field + ":(text)"] += 1
    if not re.search(r"\s", raw) and "=" in raw:
        for key, value in urllib.parse.parse_qsl(raw, keep_blank_values=True):
            if is_secret_name(key) and value not in REDACTED:
                hits["form:" + key] += 1
        return
    for key, value in re.findall(r'"([^"\\]+)"\s*:\s*"((?:[^"\\]|\\.)*)"', raw):
        if is_secret_name(key) and value not in REDACTED:
            hits["text:" + key] += 1


needles = {"the persona password": harness.seed_password()}
seed = open(os.path.join(GS, "packs", "seed.yaml"), encoding="utf-8").read()
for i, value in enumerate(sorted(set(re.findall(r"'_secrets', array\('([^']+)'\)", seed)))):
    needles[f"seed app secret #{i + 1}"] = value
traces = []
for base, dirs, files in os.walk(ROOT):
    dirs[:] = [d for d in dirs if d not in PRUNE]
    if "trace.jsonl" in files:
        traces.append(os.path.join(base, "trace.jsonl"))
    if "bridge.env" in files:
        for line in open(os.path.join(base, "bridge.env"), encoding="utf-8", errors="replace"):
            if line.startswith("BRIDGE_API_KEY="):
                value = line.split("=", 1)[1].strip().strip('"')
                if len(value) >= 12:
                    needles.setdefault(f"bridge key of {os.path.relpath(base, ROOT).split(os.sep)[0]} #{len(needles)}", value)
print(f"needles: {len(needles)} ({sum(k.startswith('bridge') for k in needles)} bridge keys, {sum(k.startswith('seed') for k in needles)} seed app secrets); traces: {len(traces)}")

dirty = 0
for path in sorted(traces):
    hits, jwts, found, rows, cookies = collections.Counter(), collections.Counter(), collections.Counter(), 0, 0
    for line in open(path, encoding="utf-8", errors="replace"):
        if not line.strip():
            continue
        rows += 1
        for label, value in needles.items():
            if value in line:
                found[label] += 1
        try:
            row = json.loads(line)
        except ValueError:
            hits["(row is not JSON)"] += 1
            continue
        url = urllib.parse.urlsplit(row.get("url") or "")
        for key, value in urllib.parse.parse_qsl(url.query, keep_blank_values=True):
            if (key.lower() in QUERY_ONLY or is_secret_name(key)) and value not in REDACTED:
                hits["query:" + key] += 1
        for key, value in (row.get("requestHeaders") or {}).items():
            text = value if isinstance(value, str) else json.dumps(value)
            if is_secret_name(key) and text not in REDACTED:
                hits["header:" + key] += 1
            if "cookie" in key.lower() and text:
                cookies += 1
            if JWT.search(text):
                jwts["header:" + key] += 1
        below = any(is_secret_name(urllib.parse.unquote(segment)) for segment in url.path.split("/") if segment)
        body(row.get("request"), below, hits, jwts, "request")
        body(row.get("response"), below, hits, jwts, "response")
    bad = bool(hits or found or jwts)
    dirty += bad
    print(f"{'DIRTY' if bad else 'clean'} {os.path.relpath(path, ROOT)} rows={rows}"
          + (f" cookie-headers={cookies}" if cookies else "")
          + (f" secret-named={dict(hits)}" if hits else "") + (f" needles={dict(found)}" if found else "") + (f" jwt-shaped={dict(jwts)}" if jwts else ""))
print(f"{len(traces)} trace(s), {dirty} with something to look at")
sys.exit(1 if dirty else 0)
