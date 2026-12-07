#!/usr/bin/env python3
"""Automated check of the Teams web client (ui/teams-web) and its gateway (.tools/teams_web.py).

Starts `graphsim serve` and the gateway on free ports, then drives the same HTTP flows the SPA performs, through the
gateway only:
  * static: index.html + every ES module reachable from js/main.js (byte-identical to disk, JS MIME type, CSP),
    SPA callback route, path traversal, no raw-HTML sinks in the SPA source;
  * gateway hardening: foreign Host, cross-origin Origin / Sec-Fetch-Site, non-allowlisted hosts;
  * sign-in: the directory is closed without a token, the page's own persona list, OAuth authorization code + PKCE as Megan with the SPA's exact
    parameters (redirect_uri = the gateway's /auth/callback; Location rewritten to stay on the gateway), token
    redemption, wrong-verifier rejection, refresh-token grant;
  * Teams flows with the delegated token: chats (+members/preview fallbacks), chat messages, send with an @mention
    built by the SPA's own compose.js (via node when available), read back (by id and with the SPA's incremental
    $filter poll), cross-user delivery to Adele, group chat, joined teams, channels, channel post + reply, reply
    grouping, presence read/set;
  * a headless Chromium smoke through chromedriver (when present): renders sign-in, signs in as Megan by clicking,
    sends an @mention from the compose box, sanitizes hostile HTML delivered by polling, posts a channel reply, signs
    out, signs in as Adele and sees the unread chat and her highlighted mention. Screenshots go to --shots.

Simulator behaviours that differ from Microsoft Graph are printed as `gap` lines (informational, not failures).
Prints ok/FAIL lines and ALL OK; stops everything it started.

With --devproxy the simulator runs inside a real Dev Proxy (GraphSimulatorPlugin, isolated HOME and root CA) and the
gateway forwards through it (--proxy/--ca, TLS pinned to that CA) instead of to `graphsim serve`.

usage: teams_web_check.py [--devproxy] [--cli-dll PATH] [--no-browser] [--headed] [--shots DIR]
"""
import argparse
import base64
import datetime
import hashlib
import http.client
import json
import os
import re
import secrets
import shutil
import signal
import socket
import subprocess
import sys
import time
import urllib.parse

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UI = os.path.join(ROOT, "ui", "teams-web")
GATEWAY = os.path.join(ROOT, ".tools", "teams_web.py")
DOTNET_ROOT = os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
DEFAULT_CLI = os.path.join(ROOT, "src", "GraphSimulator.Cli", "bin", "Debug", "net11.0", "graphsim.dll")
PROXY_BIN = os.path.join(ROOT, ".tools", "devproxy-v4.1.0-beta.2", "devproxy-beta")
WORK = os.path.join(os.environ.get("TMPDIR", "/tmp"), "teams-web-check")
TENANT = "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b"
CLIENT = "3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c"
MEGAN = "6e7b768e-07e2-4810-8459-485f84f8f204"
ADELE = "87d349ed-44d7-43e1-9a83-5f2406dee5bd"
ALEX = "4782e723-f4f4-4af3-a76e-25e3bab0d896"
TEAM = "b320ee12-b1cd-4cca-b648-a437be61c5cd"

failures = []
gaps = []
HEADED = False  # --headed: the browser smoke runs in a visible window on $DISPLAY (for a screen recording)


def check(name, condition, detail=""):
    print(f"{'ok  ' if condition else 'FAIL'} {name}" + (f"  [{str(detail)[:400]}]" if detail and not condition else ""), flush=True)
    if not condition:
        failures.append(name)
    return bool(condition)


def gap(text):
    gaps.append(text)
    print(f"gap  {text}", flush=True)


def note(text):
    print(f"note {text}", flush=True)


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def b64url(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def jwt_claims(token):
    try:
        part = token.split(".")[1]
        return json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))
    except (IndexError, ValueError, AttributeError):
        return {}


def stop(proc, sig=signal.SIGTERM):
    if proc and proc.poll() is None:
        try:
            os.killpg(proc.pid, sig)
            proc.wait(timeout=15)
        except (ProcessLookupError, subprocess.TimeoutExpired):
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            proc.wait()


# ------------------------------------------------------------------------------------------ HTTP through the gateway
class Gateway:
    def __init__(self, port):
        self.port = port
        self.origin = f"http://127.0.0.1:{port}"

    def request(self, method, path, body=None, headers=None, token=None, form=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=60)
        hdrs = {"Accept": "application/json"}
        hdrs.update(headers or {})
        data = None
        if token:
            hdrs["Authorization"] = f"Bearer {token}"
        if form is not None:
            data = urllib.parse.urlencode(form).encode()
            hdrs["Content-Type"] = "application/x-www-form-urlencoded"
        elif body is not None:
            data = json.dumps(body).encode()
            hdrs["Content-Type"] = "application/json"
        try:
            # Browsers percent-encode spaces in URLs ("$orderby=createdDateTime desc"); do the same.
            conn.request(method, path.replace(" ", "%20"), body=data, headers=hdrs)
            response = conn.getresponse()
            raw = response.read()
            headers_out = {k.lower(): v for k, v in response.getheaders()}
        finally:
            conn.close()
        parsed = None
        if raw and "json" in headers_out.get("content-type", ""):
            try:
                parsed = json.loads(raw)
            except ValueError:
                parsed = None
        return response.status, headers_out, raw, parsed


class GraphClient:
    """The SPA's graph.js over the gateway: /graph.microsoft.com/v1.0/..., nextLink mapping, getAll."""

    def __init__(self, gw, token=None):
        self.gw = gw
        self.token = token

    @staticmethod
    def local(url):
        if url.startswith("https://"):
            u = urllib.parse.urlsplit(url)
            return f"/{u.netloc}{u.path}" + (f"?{u.query}" if u.query else "")
        return url if url.startswith("/graph.microsoft.com/") else f"/graph.microsoft.com/v1.0{url}"

    def call(self, method, url, body=None, headers=None):
        status, _, _, parsed = self.gw.request(method, self.local(url), body=body, token=self.token, headers=headers)
        return status, parsed

    def get_all(self, url, max_pages=5):
        items, nxt, status = [], url, 0
        for _ in range(max_pages):
            status, data = self.call("GET", nxt)
            if status != 200:
                return status, items
            items += (data or {}).get("value", [])
            nxt = (data or {}).get("@odata.nextLink")
            if not nxt:
                break
        return status, items


def seg(value):
    return urllib.parse.quote(str(value), safe="")


def iso_minus_one_second(iso):
    """The SPA's poll watermark: newest lastModifiedDateTime minus 1 s (second-precision timestamps)."""
    if not iso:
        return "2000-01-01T00:00:00.000Z"
    moment = datetime.datetime.fromisoformat(iso.replace("Z", "+00:00")) - datetime.timedelta(seconds=1)
    return moment.astimezone(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z")


# ------------------------------------------------------------------------------------------ SPA helpers
def spa_scopes():
    text = open(os.path.join(UI, "js", "config.js"), encoding="utf-8").read()
    block = re.search(r"const graphScopes = \[(.*?)\];", text, re.S).group(1)
    names = re.findall(r"'([A-Za-z.]+)'", block)
    return [f"https://graph.microsoft.com/{n}" for n in names] + ["openid", "profile", "offline_access"], names


def python_build_message(text, picked, subject=None):
    """Fallback mirror of compose.js buildMessage (used only when node is unavailable)."""
    escapes = {"&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"}
    people = sorted({p["id"]: p for p in picked}.values(), key=lambda p: -len(p["displayName"]))
    html, mentions, i = "", [], 0
    while i < len(text):
        person = next((p for p in people if text[i] == "@" and text.startswith("@" + p["displayName"], i)), None)
        if person:
            html += f'<at id="{len(mentions)}">' + "".join(escapes.get(c, c) for c in person["displayName"]) + "</at>"
            mentions.append({"id": len(mentions), "mentionText": person["displayName"], "mentioned": {"user": {
                "id": person["id"], "displayName": person["displayName"], "userIdentityType": "aadUser"}}})
            i += len(person["displayName"]) + 1
            continue
        html += "<br>" if text[i] == "\n" else escapes.get(text[i], text[i])
        i += 1
    payload = {"body": {"contentType": "html", "content": html}}
    if mentions:
        payload["mentions"] = mentions
    if subject:
        payload["subject"] = subject
    return payload


def build_message(text, picked, subject=None):
    """Runs the SPA's own compose.js buildMessage under node, so the check posts exactly what the UI posts."""
    node = shutil.which("node")
    if node:
        module = "file://" + os.path.join(UI, "js", "compose.js")
        script = ("import { buildMessage } from %s;\n"
                  "const [text, picked, subject] = JSON.parse(process.argv[1]);\n"
                  "console.log(JSON.stringify(buildMessage(text, picked, { subject }).payload));") % json.dumps(module)
        out = subprocess.run([node, "--input-type=module", "-e", script, json.dumps([text, picked, subject])],
                             capture_output=True, text=True, timeout=60)
        if out.returncode == 0:
            return json.loads(out.stdout), "compose.js (node)"
        note(f"node could not run compose.js ({out.stderr.strip()[:200]}); using the Python mirror")
    return python_build_message(text, picked, subject), "Python mirror of compose.js"


def sign_in(gw, upn, scopes, verifier=None):
    """Authorization code + PKCE exactly like auth.js: authorize (no redirect follow) -> callback -> token."""
    verifier = verifier or b64url(secrets.token_bytes(48))
    state, nonce = b64url(secrets.token_bytes(16)), b64url(secrets.token_bytes(16))
    params = {
        "client_id": CLIENT, "response_type": "code", "response_mode": "query",
        "redirect_uri": f"{gw.origin}/auth/callback", "scope": " ".join(scopes),
        "code_challenge": b64url(hashlib.sha256(verifier.encode()).digest()), "code_challenge_method": "S256",
        "state": state, "nonce": nonce, "login_hint": upn,
    }
    status, headers, _, _ = gw.request("GET", f"/login.microsoftonline.com/{TENANT}/oauth2/v2.0/authorize?{urllib.parse.urlencode(params)}",
                                       headers={"Sec-Fetch-Site": "same-origin"})
    location = headers.get("location", "")
    query = urllib.parse.parse_qs(urllib.parse.urlsplit(location).query)
    return {"status": status, "location": location, "state_ok": query.get("state", [""])[0] == state,
            "code": query.get("code", [""])[0], "verifier": verifier, "nonce": nonce,
            "redirect_uri": params["redirect_uri"]}


def redeem(gw, flow, scopes, verifier=None):
    status, _, _, body = gw.request("POST", f"/login.microsoftonline.com/{TENANT}/oauth2/v2.0/token", form={
        "client_id": CLIENT, "grant_type": "authorization_code", "code": flow["code"],
        "redirect_uri": flow["redirect_uri"], "code_verifier": verifier or flow["verifier"], "scope": " ".join(scopes)})
    return status, body or {}


# ------------------------------------------------------------------------------------------ processes
def start_cli(dll, port, log_path):
    env = dict(os.environ, DOTNET_ROOT=DOTNET_ROOT, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
    log = open(log_path, "w")
    proc = subprocess.Popen([f"{DOTNET_ROOT}/dotnet", dll, "serve", "--port", str(port), "--manifest", os.path.join(ROOT, "packs", "simulator.yaml")],
                            cwd=ROOT, env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
    deadline = time.time() + 120
    while time.time() < deadline:
        if proc.poll() is not None:
            return proc, False
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                return proc, True
        except OSError:
            time.sleep(0.3)
    return proc, False


def start_devproxy(log_path):
    """Dev Proxy + GraphSimulatorPlugin with an isolated HOME (own root CA, no trust-store or system-proxy changes),
    configured from the repo's devproxyrc.json like .tools/devproxy_e2e.py. Returns (proc, port, root CA pem)."""
    home = os.path.join(WORK, "devproxy-home")
    shutil.rmtree(home, ignore_errors=True)
    os.makedirs(home)
    rc = json.load(open(os.path.join(ROOT, "devproxyrc.json"), encoding="utf-8"))
    for plugin in rc["plugins"]:
        if plugin["name"] == "GraphSimulatorPlugin":
            plugin["pluginPath"] = os.path.join(ROOT, plugin["pluginPath"])
    rc["graphSimulator"]["manifest"] = os.path.join(ROOT, rc["graphSimulator"]["manifest"])
    if "llmRewrites" in rc:
        rc["llmRewrites"]["rewritesFile"] = os.path.join(ROOT, rc["llmRewrites"]["rewritesFile"])
    rc["asSystemProxy"] = False
    config = os.path.join(WORK, "devproxyrc.json")
    with open(config, "w", encoding="utf-8") as handle:
        json.dump(rc, handle, indent=2)
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(HOME=home, XDG_CONFIG_HOME=f"{home}/.config", XDG_DATA_HOME=f"{home}/.local/share", CI="1")
    port, api_port = free_port(), free_port()
    proc = subprocess.Popen([PROXY_BIN, "--config-file", config, "--port", str(port), "--api-port", str(api_port), "--no-first-run",
                             "--log-level", "information"], cwd=WORK, env=env, stdin=subprocess.DEVNULL,
                            stdout=open(log_path, "w"), stderr=subprocess.STDOUT, start_new_session=True)
    deadline = time.time() + 180
    while time.time() < deadline and proc.poll() is None:
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                break
        except OSError:
            time.sleep(0.5)
    else:
        return proc, None, None
    pem = os.path.join(WORK, "devproxy-root.pem")
    subprocess.run([PROXY_BIN, "cert", "export", "--file", pem], cwd=WORK, env=env, capture_output=True, text=True, timeout=60)
    return proc, port, (pem if os.path.isfile(pem) else None)


def start_gateway(upstream_args, log_path):
    log = open(log_path, "w")
    proc = subprocess.Popen([sys.executable, GATEWAY, "--port", "0", *upstream_args],
                            cwd=ROOT, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=log, text=True, start_new_session=True)
    line = proc.stdout.readline()
    match = re.search(r"http://127\.0\.0\.1:(\d+)/", line or "")
    return proc, (int(match.group(1)) if match else None), line.strip()


# ------------------------------------------------------------------------------------------ WebDriver (stdlib)
class WebDriver:
    ELEMENT = "element-6066-11e4-a52e-4f735466cecf"

    def __init__(self, driver_bin, shots, headless=True, extra_args=()):
        self.shots = shots
        self.port = free_port()
        self.proc = subprocess.Popen([driver_bin, f"--port={self.port}"], stdin=subprocess.DEVNULL,
                                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
        self.session = None
        deadline = time.time() + 30
        while time.time() < deadline:
            try:
                if self.call("GET", "/status").get("value", {}).get("ready"):
                    break
            except OSError:
                pass
            time.sleep(0.3)
        args = ["--headless=new", "--window-size=1400,900"] if headless else []
        caps = {"capabilities": {"alwaysMatch": {"browserName": "chrome", "goog:loggingPrefs": {"browser": "ALL"},
                "goog:chromeOptions": {"args": [*args, "--no-first-run", "--no-default-browser-check", "--disable-gpu",
                                                "--disable-extensions", *extra_args],
                                       # a visible window (screen recording) without the "controlled by automated test software" bar
                                       **({} if headless else {"excludeSwitches": ["enable-automation"]})}}}}
        try:
            value = self.call("POST", "/session", caps, timeout=120).get("value", {})
            self.session = value.get("sessionId")
            if not self.session:
                raise RuntimeError(f"could not start a browser session: {str(value)[:300]}")
        except (OSError, ValueError, RuntimeError):
            stop(self.proc)  # the driver process is ours even when no browser came up
            raise
        self.version = value.get("capabilities", {}).get("browserVersion", "?")

    def call(self, method, path, body=None, timeout=60):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
        try:
            conn.request(method, path, body=json.dumps(body) if body is not None else None, headers={"Content-Type": "application/json"})
            return json.loads(conn.getresponse().read() or b"{}")
        finally:
            conn.close()

    def s(self, method, path, body=None):
        return self.call(method, f"/session/{self.session}{path}", body).get("value")

    def go(self, url):
        self.s("POST", "/url", {"url": url})

    def js(self, script, *args):
        return self.s("POST", "/execute/sync", {"script": script, "args": list(args)})

    def find(self, css):
        value = self.s("POST", "/element", {"using": "css selector", "value": css})
        return value.get(self.ELEMENT) if isinstance(value, dict) else None

    def click(self, css):
        element = self.find(css)
        if not element:
            raise RuntimeError(f"element not found: {css}")
        self.s("POST", f"/element/{element}/click", {})

    def type(self, css, text):
        element = self.find(css)
        if not element:
            raise RuntimeError(f"element not found: {css}")
        self.s("POST", f"/element/{element}/value", {"text": text})

    def wait(self, script, timeout=15, *args):
        deadline = time.time() + timeout
        value = None
        while time.time() < deadline:
            value = self.js(script, *args)
            if value:
                return value
            time.sleep(0.25)
        return value

    def screenshot(self, name):
        data = self.s("GET", "/screenshot")
        path = os.path.join(self.shots, f"{name}.png")
        with open(path, "wb") as handle:
            handle.write(base64.b64decode(data))
        return path

    def logs(self):
        value = self.call("POST", f"/session/{self.session}/se/log", {"type": "browser"}).get("value")
        return value if isinstance(value, list) else []

    def quit(self):
        try:
            if self.session:
                self.call("DELETE", f"/session/{self.session}", timeout=30)
        except OSError:
            pass
        stop(self.proc)


def find_chromedriver():
    for candidate in (os.environ.get("CHROMEDRIVER"), shutil.which("chromedriver"), "/snap/bin/chromium.chromedriver"):
        if candidate and os.path.exists(candidate):
            return candidate
    return None


# ------------------------------------------------------------------------------------------ check stages
def check_static(gw):
    status, headers, raw, _ = gw.request("GET", "/", headers={"Accept": "text/html"})
    check("GET / -> 200 text/html (index.html)", status == 200 and headers.get("content-type", "").startswith("text/html"), status)
    check("index.html loads js/main.js as an ES module", b'<script type="module" src="/js/main.js"></script>' in raw)
    csp = headers.get("content-security-policy", "")
    check("static responses carry a strict CSP (script-src 'self', no unsafe-inline)",
          "script-src 'self'" in csp and "unsafe-inline" not in csp and "frame-ancestors 'none'" in csp, csp)
    check("static responses send nosniff + no-referrer",
          headers.get("x-content-type-options") == "nosniff" and headers.get("referrer-policy") == "no-referrer")

    seen, queue, ok = set(), ["js/main.js"], True
    while queue:
        rel = queue.pop()
        if rel in seen:
            continue
        seen.add(rel)
        status, headers, raw, _ = gw.request("GET", "/" + rel, headers={"Accept": "*/*"})
        disk = open(os.path.join(UI, rel), "rb").read() if os.path.isfile(os.path.join(UI, rel)) else None
        if status != 200 or not headers.get("content-type", "").startswith("text/javascript") or raw != disk:
            ok = False
            check(f"module /{rel} served", False, f"{status} {headers.get('content-type')}")
        for dep in re.findall(rb"""(?:from|import)\s+['"](\./[^'"]+)['"]""", raw):
            queue.append(os.path.normpath(os.path.join(os.path.dirname(rel), dep.decode())))
    on_disk = {f"js/{f}" for f in os.listdir(os.path.join(UI, "js")) if f.endswith(".js")}
    check(f"all {len(seen)} ES modules load through the gateway (text/javascript, byte-identical to disk)", ok and seen == on_disk,
          f"reachable={sorted(seen)} disk={sorted(on_disk)}")
    for path, kind in (("/app.css", "text/css"), ("/favicon.svg", "image/svg+xml")):
        status, headers, _, _ = gw.request("GET", path)
        check(f"GET {path} -> 200 {kind}", status == 200 and headers.get("content-type", "").startswith(kind), status)
    status, _, raw, _ = gw.request("GET", "/auth/callback?code=x&state=y")
    check("GET /auth/callback serves the SPA (index.html)", status == 200 and b"/js/main.js" in raw, status)
    bad = [p for p in ("/../packs/seed.yaml", "/%2e%2e/packs/seed.yaml", "/js/%2e%2e/%2e%2e/.tools/teams_web.py", "/.%2e/README.md", "/js/..%2f..%2fREADME.md")
           if gw.request("GET", p)[0] != 404]
    check("path traversal outside ui/teams-web -> 404", not bad, bad)

    sinks = []
    for name in sorted(os.listdir(os.path.join(UI, "js"))):
        text = open(os.path.join(UI, "js", name), encoding="utf-8").read()
        for pattern in (r"\.(inner|outer)HTML\s*=", r"insertAdjacentHTML\s*\(", r"document\.write", r"\beval\s*\(", r"new\s+Function\s*\(", r"createContextualFragment"):
            if re.search(pattern, text):
                sinks.append(f"{name}: {pattern}")
    check("SPA source has no raw-HTML/eval sinks (innerHTML=, insertAdjacentHTML, document.write, eval)", not sinks, sinks)


def check_gateway_security(gw):
    status = gw.request("GET", "/graph.microsoft.com/v1.0/me", headers={"Host": "evil.example:80"})[0]
    check("foreign Host header (DNS rebinding) -> 403", status == 403, status)
    status = gw.request("GET", "/graph.microsoft.com/v1.0/me", headers={"Origin": "http://evil.example"})[0]
    check("cross-origin Origin on a proxied route -> 403", status == 403, status)
    status = gw.request("POST", "/graph.microsoft.com/v1.0/me/sendMail", body={}, headers={"Sec-Fetch-Site": "cross-site"})[0]
    check("Sec-Fetch-Site: cross-site on a proxied route -> 403", status == 403, status)
    status = gw.request("GET", "/example.com/anything")[0]
    check("non-allowlisted host segment is not forwarded (404)", status == 404, status)
    status, _, _, body = gw.request("GET", "/_gateway/info")
    check("GET /_gateway/info describes the upstream", status == 200 and (body or {}).get("upstream", "").startswith(("target ", "Dev Proxy ")), body)


def check_auth(gw, scopes, scope_names):
    status, _, _, body = gw.request("GET", "/graph.microsoft.com/v1.0/users?$select=id,displayName,userPrincipalName&$top=999")
    check("before sign-in the directory is closed: GET /users without a token -> 401 InvalidAuthenticationToken",
          status == 401 and (body or {}).get("error", {}).get("code") == "InvalidAuthenticationToken", f"{status} {str(body)[:200]}")
    status, _, raw, _ = gw.request("GET", "/js/config.js")
    listed = raw.decode("utf-8", "replace")
    check("persona list: the sign-in page's own list (js/config.js) names Megan, Adele and Lee",
          status == 200 and all(upn in listed for upn in ("megan@contoso.com", "adele@contoso.com", "leeg@contoso.com")), status)

    flow = sign_in(gw, "megan@contoso.com", scopes)
    check("authorize (login_hint=megan) -> 302", flow["status"] == 302, flow["status"])
    check("redirect Location rewritten to the gateway callback (relative /auth/callback?code=...)",
          flow["location"].startswith("/auth/callback?") and flow["code"], flow["location"][:120])
    check("authorize echoes state", flow["state_ok"])
    status, _, raw, _ = gw.request("GET", flow["location"])
    check("following the redirect lands on the SPA (index.html)", status == 200 and b"/js/main.js" in raw, status)
    status, tokens = redeem(gw, flow, scopes)
    claims = jwt_claims(tokens.get("access_token", ""))
    check("token endpoint redeems code + code_verifier -> 200 access/refresh/id tokens",
          status == 200 and tokens.get("access_token") and tokens.get("refresh_token"), f"{status} {str(tokens)[:200]}")
    check("access token is Megan's (oid) for Microsoft Graph (aud)", claims.get("oid") == MEGAN and "graph.microsoft.com" in str(claims.get("aud")), claims)
    granted = set(str(claims.get("scp", "")).split())
    check(f"token scp covers the {len(scope_names)} Teams scopes the SPA requests", set(scope_names) <= granted, sorted(set(scope_names) - granted))
    id_claims = jwt_claims(tokens.get("id_token", ""))
    if "nonce" in id_claims:
        check("id_token nonce matches the request", id_claims["nonce"] == flow["nonce"], id_claims.get("nonce"))
    else:
        gap("id_token carries no nonce claim although the authorize request sent nonce (Entra echoes it)")

    bad = sign_in(gw, "megan@contoso.com", scopes)
    status, body = redeem(gw, bad, scopes, verifier=b64url(secrets.token_bytes(48)))
    check("wrong PKCE code_verifier -> 400 invalid_grant", status == 400 and body.get("error") == "invalid_grant", f"{status} {body}")

    # Reply-address validation (Entra AADSTS50011): an unregistered redirect_uri gets an error, never a code.
    params = {"client_id": CLIENT, "response_type": "code", "redirect_uri": "https://attacker.example/cb",
              "scope": " ".join(scopes), "login_hint": "megan@contoso.com", "state": "x"}
    status, headers, _, body = gw.request("GET", f"/login.microsoftonline.com/{TENANT}/oauth2/v2.0/authorize?{urllib.parse.urlencode(params)}",
                                          headers={"Sec-Fetch-Site": "same-origin"})
    check("authorize with an unregistered redirect_uri -> 400 AADSTS50011, no redirect, no code",
          status == 400 and not headers.get("location") and 50011 in ((body or {}).get("error_codes") or []), f"{status} {headers.get('location')}")
    flow = sign_in(gw, "megan@contoso.com", scopes)
    status, body = redeem(gw, dict(flow, redirect_uri=f"{gw.origin}/elsewhere"), scopes)
    check("code redeemed with a different redirect_uri -> 400 invalid_grant (AADSTS500112)",
          status == 400 and 500112 in ((body or {}).get("error_codes") or []), f"{status} {body}")
    status, _, _, refreshed = gw.request("POST", f"/login.microsoftonline.com/{TENANT}/oauth2/v2.0/token", form={
        "client_id": CLIENT, "grant_type": "refresh_token", "refresh_token": tokens.get("refresh_token", ""), "scope": " ".join(scopes)})
    check("refresh_token grant (auth.js refresh) -> 200 new access token", status == 200 and (refreshed or {}).get("access_token"), f"{status} {str(refreshed)[:200]}")

    adele_flow = sign_in(gw, "adele@contoso.com", scopes)
    status, adele_tokens = redeem(gw, adele_flow, scopes)
    check("second persona: auth code + PKCE as Adele -> 200", status == 200 and jwt_claims(adele_tokens.get("access_token", "")).get("oid") == ADELE, status)
    return tokens.get("access_token"), adele_tokens.get("access_token")


def fold_channel(items):
    roots = [m for m in items if not m.get("replyToId")]
    flat = {}
    for m in items:
        if m.get("replyToId"):
            flat.setdefault(m["replyToId"], []).append(m)
    return {r["id"]: (r.get("replies") or []) + flat.get(r["id"], []) for r in roots}


def check_chat_flows(gw, megan_token, adele_token, marker):
    g = GraphClient(gw, megan_token)
    status, me = g.call("GET", "/me?$select=id,displayName,mail,userPrincipalName,jobTitle")
    check("GET /me -> Megan Bowen", status == 200 and (me or {}).get("id") == MEGAN, f"{status} {me}")
    status, users = g.get_all("/users?$select=id,displayName,mail,userPrincipalName,jobTitle,department&$top=999")
    check("GET /users (people picker) -> 5 seeded users", status == 200 and len(users) >= 5, f"{status} {len(users)}")

    status, chats = g.get_all("/me/chats?$expand=members,lastMessagePreview&$top=50", 4)
    check("GET /me/chats -> 200 with chats", status == 200 and chats, status)
    check("GET /me/chats?$expand=members,lastMessagePreview inlines both on every chat",
          chats and all(isinstance(c.get("members"), list) and "lastMessagePreview" in c for c in chats),
          [sorted(c.keys()) for c in chats[:1]])
    one_on_one = None
    for chat in chats:
        members = chat.get("members")
        if members is None:
            members = g.get_all(f"/chats/{seg(chat['id'])}/members")[1]
        if chat.get("chatType") == "oneOnOne" and {m.get("userId") for m in members} == {MEGAN, ADELE}:
            one_on_one = chat
    check("chat list contains the 1:1 chat Megan <-> Adele (members resolved)", one_on_one is not None)
    if not one_on_one:
        return None
    chat_id = one_on_one["id"]

    status, messages = g.get_all(f"/chats/{seg(chat_id)}/messages?$top=50&$orderby=createdDateTime desc", 4)
    check("GET chat messages (SPA initial load) -> seeded conversation",
          status == 200 and any("store list" in (m.get("body") or {}).get("content", "") for m in messages), f"{status} {len(messages)}")
    watermark = max((m.get("lastModifiedDateTime") or m.get("createdDateTime") or "") for m in messages)

    payload, source = build_message(f"Hi @Adele Vance, can you check the store list? <b>{marker}</b> & thanks", [{"id": ADELE, "displayName": "Adele Vance"}])
    check(f"@mention payload from {source}: <at id=\"0\">Adele Vance</at> + mentions[0] -> Adele, text HTML-escaped",
          payload["body"]["contentType"] == "html"
          and payload["body"]["content"].startswith('Hi <at id="0">Adele Vance</at>, can you check')
          and f"&lt;b&gt;{marker}&lt;/b&gt; &amp; thanks" in payload["body"]["content"]
          and payload.get("mentions") == [{"id": 0, "mentionText": "Adele Vance", "mentioned": {"user": {"id": ADELE, "displayName": "Adele Vance", "userIdentityType": "aadUser"}}}],
          payload)
    status, sent = g.call("POST", f"/chats/{seg(chat_id)}/messages", payload)
    check("POST /chats/{id}/messages (with mention) -> 201", status == 201 and (sent or {}).get("id"), f"{status} {str(sent)[:300]}")
    sent = sent or {}
    check("created message: from = Megan, body + mentions stored as sent",
          (sent.get("from") or {}).get("user", {}).get("id") == MEGAN and sent.get("body") == payload["body"]
          and (sent.get("mentions") or [{}])[0].get("mentioned", {}).get("user", {}).get("id") == ADELE, str(sent)[:300])
    check("created chat message carries chatId and a millisecond createdDateTime",
          (sent or {}).get("chatId") == chat_id and re.search(r"\.\d{3}Z$", (sent or {}).get("createdDateTime", "")), str(sent)[:200])
    status, again = g.call("GET", f"/chats/{seg(chat_id)}/messages/{seg(sent.get('id', 'x'))}")
    check("read back GET /chats/{id}/messages/{id} -> same body", status == 200 and (again or {}).get("body") == payload["body"], status)

    since = iso_minus_one_second(watermark)
    flt = urllib.parse.quote(f"lastModifiedDateTime gt {since}")
    status, changed = g.get_all(f"/chats/{seg(chat_id)}/messages?$top=50&$orderby=lastModifiedDateTime desc&$filter={flt}", 4)
    check("incremental poll ($filter=lastModifiedDateTime gt watermark, as ChatMessagesFeed) returns the new message",
          status == 200 and any(m.get("id") == sent.get("id") for m in changed), f"{status} {len(changed)}")

    a = GraphClient(gw, adele_token)
    status, adele_changed = a.get_all(f"/chats/{seg(chat_id)}/messages?$top=50&$orderby=lastModifiedDateTime desc&$filter={flt}", 4)
    delivered = next((m for m in adele_changed if m.get("id") == sent.get("id")), None)
    check("Adele's poll sees Megan's message with the mention addressed to her (agents react to this)",
          status == 200 and delivered and delivered["mentions"][0]["mentioned"]["user"]["id"] == ADELE, f"{status} {len(adele_changed)}")
    status, adele_chats = a.get_all("/me/chats?$top=50")
    updated = next((c for c in adele_chats if c.get("id") == chat_id), {})
    check("chat.lastUpdatedDateTime advanced by the send (drives the chat list feed)",
          (updated.get("lastUpdatedDateTime") or "") >= (sent.get("createdDateTime") or "~"), f"{updated.get('lastUpdatedDateTime')} vs {sent.get('createdDateTime')}")

    status2, burst_chat = g.call("POST", "/chats", {"chatType": "group", "topic": f"Launch crew {marker}", "members": [
        {"@odata.type": "#microsoft.graph.aadUserConversationMember", "roles": ["owner"], "user@odata.bind": f"https://graph.microsoft.com/v1.0/users('{uid}')"}
        for uid in (MEGAN, ADELE, ALEX)]})
    check("POST /chats group (Megan, Adele, Alex; topic) -> 201", status2 == 201 and (burst_chat or {}).get("chatType") == "group"
          and (burst_chat or {}).get("topic", "").endswith(marker), f"{status2} {str(burst_chat)[:200]}")
    group_id = (burst_chat or {}).get("id", "x")
    status, members = g.get_all(f"/chats/{seg(group_id)}/members")
    check("group chat members -> 3", status == 200 and {m.get("userId") for m in members} == {MEGAN, ADELE, ALEX}, f"{status} {members}")
    check("GET /chats/{id}/members: items are #microsoft.graph.aadUserConversationMember",
          members and all(m.get("@odata.type") == "#microsoft.graph.aadUserConversationMember" for m in members), members[:1])
    for i in range(3):
        g.call("POST", f"/chats/{seg(group_id)}/messages", {"body": {"contentType": "html", "content": f"burst {i} {marker}"}})
    status, top1 = g.call("GET", f"/chats/{seg(group_id)}/messages?$top=1&$orderby=createdDateTime desc")
    content = (((top1 or {}).get("value") or [{}])[0].get("body") or {}).get("content", "")
    check("GET /chats/{id}/messages?$top=1&$orderby=createdDateTime desc returns the newest of a burst (ms timestamps)",
          content == f"burst 2 {marker}", content)
    status, adele_chats = a.get_all("/me/chats?$top=50")
    check("Adele's /me/chats includes the new group chat", any(c.get("id") == group_id for c in adele_chats), status)
    status, existing = g.call("POST", "/chats", {"chatType": "oneOnOne", "members": [
        {"@odata.type": "#microsoft.graph.aadUserConversationMember", "roles": ["owner"], "user@odata.bind": f"https://graph.microsoft.com/v1.0/users('{uid}')"}
        for uid in (MEGAN, ADELE)]})
    check("POST /chats oneOnOne for an existing pair returns that chat (new-chat dialog)", status in (200, 201) and (existing or {}).get("id") == chat_id, f"{status} {str(existing)[:200]}")

    # Membership enforcement probes (informational): Adele opens a 1:1 with Lynne; Megan is not a member.
    lynne_chat = a.call("POST", "/chats", {"chatType": "oneOnOne", "members": [
        {"@odata.type": "#microsoft.graph.aadUserConversationMember", "roles": ["owner"], "user@odata.bind": f"https://graph.microsoft.com/v1.0/users('{uid}')"}
        for uid in (ADELE, "626cbf8c-5dde-46b0-8385-9e40d64736fe")]})[1] or {}
    if lynne_chat.get("id"):
        statuses = [g.call(method, f"/chats/{seg(lynne_chat['id'])}{path}", body)[0] for method, path, body in (
            ("GET", "", None), ("GET", "/messages", None), ("GET", "/members", None),
            ("POST", "/messages", {"body": {"content": "not my chat"}}))]
        check("non-member: GET chat / messages / members and POST message -> 403", statuses == [403, 403, 403, 403], statuses)
        status, all_chats = g.get_all("/chats?$top=50")
        check("GET /chats (delegated) lists only the caller's chats",
              status == 200 and all_chats and not any(c.get("id") == lynne_chat["id"] for c in all_chats), status)
    status, _ = g.call("POST", f"/chats/{seg(chat_id)}/markChatReadForUser", {"user": {"id": MEGAN, "tenantId": TENANT}})
    _, viewed = g.call("GET", f"/chats/{seg(chat_id)}?$select=id,viewpoint")
    check("markChatReadForUser -> 204 and chat.viewpoint.lastMessageReadDateTime is set",
          status == 204 and ((viewed or {}).get("viewpoint") or {}).get("lastMessageReadDateTime"), f"{status} {viewed}")
    status, _ = g.call("POST", f"/chats/{seg(chat_id)}/markChatReadForUser", {"user": {"id": ADELE, "tenantId": TENANT}})
    check("markChatReadForUser for another user (delegated) -> 403", status == 403, status)
    return chat_id


def check_channel_flows(gw, megan_token, marker):
    g = GraphClient(gw, megan_token)
    status, teams = g.get_all("/me/joinedTeams", 3)
    team = next((t for t in teams if t.get("id") == TEAM), None)
    check("GET /me/joinedTeams -> Sales and Marketing", status == 200 and team and team.get("displayName") == "Sales and Marketing", f"{status} {[t.get('displayName') for t in teams]}")
    check("GET /me/joinedTeams: team objects have no create-time 'members' echo", team and "members" not in team, sorted((team or {}).keys()))
    status, channels = g.get_all(f"/teams/{TEAM}/channels", 3)
    names = {c.get("displayName"): c for c in channels}
    check("GET /teams/{id}/channels -> General + Q4 Planning", status == 200 and {"General", "Q4 Planning"} <= set(names), f"{status} {sorted(names)}")
    channel = names.get("Q4 Planning")
    if not channel:
        return None
    base = f"/teams/{TEAM}/channels/{seg(channel['id'])}/messages"
    status, items = g.get_all(f"{base}?$top=50&$expand=replies", 4)
    check("GET channel messages ($expand=replies) -> seeded posts", status == 200 and any("Q4 campaign budget" in (m.get("body") or {}).get("content", "") for m in items), status)
    status, members = g.get_all(f"/teams/{TEAM}/members", 5)
    check("GET /teams/{id}/members (mention candidates) -> Megan, Adele, Alex", status == 200 and {MEGAN, ADELE, ALEX} <= {m.get("userId") for m in members}, status)

    payload, source = build_message(f"Status check {marker}: @Adele Vance please confirm the store list.", [{"id": ADELE, "displayName": "Adele Vance"}], subject=f"Launch {marker}")
    status, post = g.call("POST", base, payload)
    check(f"POST channel message (subject + mention, {source}) -> 201", status == 201 and (post or {}).get("subject") == f"Launch {marker}"
          and (post or {}).get("mentions", [{}])[0].get("mentioned", {}).get("user", {}).get("id") == ADELE, f"{status} {str(post)[:300]}")
    post_id = (post or {}).get("id", "x")
    reply_payload, _ = build_message(f"Reply {marker} from Megan", [])
    status, reply = g.call("POST", f"{base}/{seg(post_id)}/replies", reply_payload)
    check("POST .../messages/{id}/replies -> 201 with replyToId", status == 201 and (reply or {}).get("replyToId") == post_id, f"{status} {str(reply)[:300]}")
    status, replies = g.get_all(f"{base}/{seg(post_id)}/replies?$top=50", 4)
    check("GET .../replies -> contains the reply", status == 200 and any(r.get("id") == (reply or {}).get("id") for r in replies), status)
    status, items = g.get_all(f"{base}?$top=50&$expand=replies", 4)
    folded = fold_channel(items)
    check("channel view model (api.js channelPosts): reply grouped under its post, not a root post",
          post_id in folded and any(r.get("id") == (reply or {}).get("id") for r in folded[post_id]) and (reply or {}).get("id") not in folded, sorted(folded)[:5])
    check("channel messages list root posts only; $expand=replies inlines the replies",
          not any(m.get("replyToId") for m in items) and any(isinstance(m.get("replies"), list) for m in items), len(items))
    status, delta = g.call("GET", f"{base}/delta")
    check("GET .../channels/{id}/messages/delta -> 200 with @odata.deltaLink or @odata.nextLink",
          status == 200 and ((delta or {}).get("@odata.deltaLink") or (delta or {}).get("@odata.nextLink")), status)
    scopes, _ = spa_scopes()
    status, diego = redeem(gw, sign_in(gw, "diego@contoso.com", scopes), scopes)
    if status == 200:
        d = GraphClient(gw, diego.get("access_token"))
        statuses = [d.call("GET", f"/teams/{TEAM}/channels")[0], d.call("GET", f"{base}?$top=5")[0],
                    d.call("POST", base, {"body": {"content": "let me in"}})[0]]
        check("Diego (not a team member): GET channels / GET + POST channel messages -> 403", statuses == [403, 403, 403], statuses)
    return {"channel_id": channel["id"], "post_id": post_id, "reply_id": (reply or {}).get("id")}


def check_presence(gw, megan_token):
    g = GraphClient(gw, megan_token)
    status, result = g.call("POST", "/communications/getPresencesByUserId", {"ids": [MEGAN, ADELE]})
    check("POST /communications/getPresencesByUserId -> 2 presences", status == 200 and len((result or {}).get("value", [])) == 2, f"{status} {result}")
    status, _ = g.call("POST", "/me/presence/setUserPreferredPresence", {"availability": "Busy", "activity": "Busy", "expirationDuration": "PT8H"})
    check("POST /me/presence/setUserPreferredPresence -> 200", status == 200, status)
    status, presence = g.call("GET", f"/users/{MEGAN}/presence")
    check("GET /users/{id}/presence reflects Busy", status == 200 and (presence or {}).get("availability") == "Busy", f"{status} {presence}")
    status, _ = g.call("POST", "/me/presence/clearUserPreferredPresence")
    _, presence = g.call("GET", f"/users/{MEGAN}/presence")
    check("POST /me/presence/clearUserPreferredPresence -> 200, presence back to Available",
          status == 200 and (presence or {}).get("availability") == "Available", f"{status} {presence}")


def browser_smoke(gw, driver_bin, shots, adele_token, ids, marker):
    os.makedirs(shots, exist_ok=True)
    for name in os.listdir(shots):
        if re.fullmatch(r"\d\d-[a-z0-9-]+\.png", name):
            os.remove(os.path.join(shots, name))  # screenshots of a previous run
    try:
        wd = WebDriver(driver_bin, shots, headless=not HEADED,
                       extra_args=["--window-position=0,112", "--window-size=1440,788"] if HEADED else ())
    except (RuntimeError, OSError) as error:
        note(f"browser smoke skipped: {error}")
        return
    note(f"headless Chromium {wd.version} via {driver_bin}")
    try:
        wd.go(f"{gw.origin}/")
        count = wd.wait("return document.querySelectorAll('[data-testid=persona]').length", 15)
        check("browser: sign-in page renders the persona list", (count or 0) >= 5, count)
        note(f"screenshot {wd.screenshot('01-signin')}")
        wd.click('[data-testid=persona][data-upn="megan@contoso.com"]')
        state = wd.wait("return document.body.dataset.state === 'app' && document.querySelector('[data-testid=me-name]')?.textContent", 20)
        check("browser: clicking Megan runs authorize -> /auth/callback -> token -> app shell", state == "Megan Bowen", state)
        check("browser: authorization code removed from the address bar", "code=" not in (wd.js("return location.href") or ""))
        chat_sel = f'[data-testid=chat-item][data-chat-id="{ids["chat_id"]}"]'
        check("browser: chat list shows the 1:1 chat with Adele", wd.wait(f"return !!document.querySelector('{chat_sel}')", 20))
        wd.click(chat_sel)
        loaded = wd.wait("return document.querySelectorAll('[data-testid=message]').length", 15)
        check("browser: conversation renders messages", (loaded or 0) >= 2, loaded)

        a = GraphClient(gw, adele_token)
        hostile = (f'<p>xss-{marker} <img src=x onerror="window.__xss=1"><script>window.__xss=2</script>'
                   '<a href="javascript:window.__xss=3">js link</a> <a href="https://example.com/doc">safe link</a>'
                   '<iframe src="https://example.com"></iframe><b onclick="window.__xss=4">bold</b>'
                   '<style>body{display:none}</style><svg onload="window.__xss=5"></svg></p>')
        status, _ = a.call("POST", f"/chats/{seg(ids['chat_id'])}/messages", {"body": {"contentType": "html", "content": hostile}})
        arrived = wd.wait(f"return [...document.querySelectorAll('[data-testid=message-content]')].some(e => e.textContent.includes('xss-{marker}'))", 15)
        check("browser: polling delivers Adele's new message within 15 s", status == 201 and arrived, status)
        result = wd.js(f"""const el = [...document.querySelectorAll('[data-testid=message-content]')].find(e => e.textContent.includes('xss-{marker}'));
            return {{xss: window.__xss ?? null, bad: el.querySelectorAll('img,script,iframe,svg,style,[onclick],[onerror]').length,
                    links: [...el.querySelectorAll('a')].map(x => [x.getAttribute('href'), x.rel]), strong: el.querySelectorAll('strong').length,
                    shown: getComputedStyle(document.body).display}}""") or {}
        check("browser: hostile HTML sanitized (no img/script/iframe/svg/style/handlers, no script ran, javascript: link dropped)",
              result.get("xss") is None and result.get("bad") == 0 and result.get("shown") != "none"
              and result.get("links") == [["https://example.com/doc", "noopener noreferrer nofollow"]] and result.get("strong") == 1, result)
        note(f"screenshot {wd.screenshot('02-sanitized')}")

        wd.type("[data-testid=chat-composer-input]", "Browser says hi @Ade")
        options = wd.wait("return [...document.querySelectorAll('[data-testid=chat-composer-mentions] li')].map(e => e.dataset.userId)", 5)
        check("browser: typing @Ade opens the mention picker with Adele", options and ADELE in options, options)
        wd.type("[data-testid=chat-composer-input]", "\ue007")  # Enter picks the highlighted person
        wd.type("[data-testid=chat-composer-input]", f"smoke {marker}\ue007")  # Enter sends
        mine = wd.wait(f"return [...document.querySelectorAll('.msg.mine [data-testid=message-content]')].some(e => e.textContent.includes('smoke {marker}'))", 10)
        check("browser: sent message appears in the conversation", mine)
        _, msgs = a.get_all(f"/chats/{seg(ids['chat_id'])}/messages?$top=50&$orderby=createdDateTime desc", 4)
        stored = next((m for m in msgs if f"smoke {marker}" in (m.get("body") or {}).get("content", "")
                       and ((m.get("from") or {}).get("user") or {}).get("id") == MEGAN), {})
        check("browser: stored message has <at id=\"0\">Adele Vance</at> and mentions[0] -> Adele",
              '<at id="0">Adele Vance</at>' in (stored.get("body") or {}).get("content", "")
              and (stored.get("mentions") or [{}])[0].get("mentioned", {}).get("user", {}).get("id") == ADELE, str(stored)[:300])
        # Live simulator: Adele's persona agent (packs/teams-bots.yaml adele-teams) answers 1:1 messages as herself.
        live = wd.wait(f"return [...document.querySelectorAll('.msg:not(.mine) [data-testid=message-content]')].some(e => e.textContent.includes('got it') && e.textContent.includes('smoke {marker}'))", 30)
        check("browser: Adele's persona agent replies live in the chat (polled into Megan's view)", live)
        note(f"screenshot {wd.screenshot('03-chat-mention')}")

        wd.click("[data-testid=me-button]")
        wd.click("[data-testid=status-Busy]")
        busy = wd.wait("return document.querySelector('.me-button .presence')?.classList.contains('busy')", 5)
        _, presence = a.call("GET", f"/users/{MEGAN}/presence")
        check("browser: status menu sets presence (Busy visible to Adele)", busy and (presence or {}).get("availability") == "Busy", presence)
        wd.click("[data-testid=me-button]")
        wd.click("[data-testid=status-Available]")

        wd.click("[data-testid=rail-teams]")
        channel_sel = '[data-testid=channel-item][data-channel-name="Q4 Planning"]'
        check("browser: Teams view lists the team's channels", wd.wait(f"return !!document.querySelector('{channel_sel}')", 15))
        wd.click(channel_sel)
        post_sel = f'[data-testid=post][data-message-id="{ids["post_id"]}"]'
        grouped = wd.wait(f"return document.querySelectorAll('{post_sel} [data-testid=reply]').length", 15)
        check("browser: channel posts render with replies grouped under their post", (grouped or 0) >= 1, grouped)
        wd.click(f"{post_sel} [data-testid=reply-button]")
        wd.type(f"{post_sel} [data-testid=reply-composer-input]", f"ui-reply {marker}\ue007")
        shown = wd.wait(f"return [...document.querySelectorAll('{post_sel} [data-testid=reply]')].some(e => e.textContent.includes('ui-reply {marker}'))", 15)
        _, replies = a.get_all(f"/teams/{TEAM}/channels/{seg(ids['channel_id'])}/messages/{seg(ids['post_id'])}/replies?$top=50")
        check("browser: reply posted from the UI shows under the post and exists in Graph",
              shown and any(f"ui-reply {marker}" in (r.get("body") or {}).get("content", "") for r in replies), shown)
        note(f"screenshot {wd.screenshot('04-channel')}")

        wd.click("[data-testid=me-button]")
        wd.click("[data-testid=sign-out]")
        out = wd.wait("return document.body.dataset.state === 'signin' && sessionStorage.getItem('teamsweb.session') === null", 10)
        check("browser: sign-out clears the session and returns to the persona picker", out)
        wd.wait("return document.querySelectorAll('[data-testid=persona]').length", 10)
        wd.click('[data-testid=persona][data-upn="adele@contoso.com"]')
        who = wd.wait("return document.body.dataset.state === 'app' && document.querySelector('[data-testid=me-name]')?.textContent", 20)
        check("browser: sign in as Adele (second persona)", who == "Adele Vance", who)
        wd.click("[data-testid=rail-chat]")
        # The group chat with Megan's unmentioned burst is unread for Adele; the 1:1 is not (her agent already answered).
        group_id = wd.wait(f"return [...document.querySelectorAll('[data-testid=chat-item]')].find(e => e.textContent.includes('Launch crew {marker}'))?.dataset.chatId", 15)
        group_sel = f'[data-testid=chat-item][data-chat-id="{group_id}"]'
        unread = wd.wait(f"return !!document.querySelector('{group_sel} [data-testid=unread-dot]')", 15)
        unread_badge = wd.js("return Number(document.querySelector('[data-testid=unread-badge]').textContent || 0)")
        check("browser: Adele sees the Launch crew group chat as unread (dot + rail badge)", group_id and unread and (unread_badge or 0) >= 1, unread_badge)
        answered = wd.js(f"return !document.querySelector('{chat_sel} [data-testid=unread-dot]') && document.querySelector('{chat_sel}').textContent.includes('You: Thanks Megan')")
        check("browser: the 1:1 with Megan is read for Adele and previews her agent's reply ('You: Thanks Megan ...')", answered)
        note(f"screenshot {wd.screenshot('05-adele-unread')}")
        wd.click(chat_sel)
        mention = wd.wait(f"return [...document.querySelectorAll('.msg.mentions-me .mention.mention-me')].some(e => e.textContent === 'Adele Vance')", 15)
        check("browser: Adele's view highlights the @mention addressed to her", mention)
        note(f"screenshot {wd.screenshot('06-adele-mention')}")
        badge_before = unread_badge
        wd.click(group_sel)
        cleared = wd.wait(f"return !document.querySelector('{group_sel} [data-testid=unread-dot]')", 10)
        check("browser: opening the chat clears its unread hint and decrements the rail badge",
              cleared and int(wd.js("return Number(document.querySelector('[data-testid=unread-badge]')?.textContent || 0)") or 0) == int(badge_before or 0) - 1,
              f"before={badge_before}")

        expected = ("markChatReadForUser", "setUserPreferredPresence", "Content Security Policy")
        unexpected = [entry.get("message", "") for entry in wd.logs()
                      if entry.get("level") == "SEVERE" and not any(e in entry.get("message", "") for e in expected)]
        csp = [entry for entry in wd.logs() if "Content Security Policy" in entry.get("message", "")]
        check("browser: no unexpected console errors (known simulator 404s excluded)", not unexpected, unexpected[:3])
        if csp:
            note(f"browser console: {len(csp)} CSP report(s) from parsing the hostile HTML in the inert DOMParser document (blocked, expected)")
    except Exception as error:  # noqa: BLE001 - report any driver failure as a check failure
        check("browser: smoke completed without driver errors", False, f"{type(error).__name__}: {error}")
        try:
            note(f"screenshot {wd.screenshot('99-failure')}")
        except Exception:  # noqa: BLE001
            pass
    finally:
        wd.quit()


def run_stages(args, scopes, scope_names, marker, started):
    if args.devproxy:
        log_path = os.path.join(WORK, "devproxy.log")
        proxy, proxy_port, pem = start_devproxy(log_path)
        started.append(proxy)
        log_tail = open(log_path, encoding="utf-8", errors="replace").read()[-800:]
        if not check(f"Dev Proxy (GraphSimulatorPlugin, isolated HOME) listening on 127.0.0.1:{proxy_port or '?'}", proxy_port, log_tail):
            return
        if not check("Dev Proxy root certificate exported", pem, log_tail):
            return
        upstream = ["--proxy", f"http://127.0.0.1:{proxy_port}", "--ca", pem]
    else:
        sim_port = free_port()
        cli, up = start_cli(args.cli_dll, sim_port, os.path.join(WORK, "graphsim.log"))
        started.append(cli)
        log_tail = open(os.path.join(WORK, "graphsim.log"), encoding="utf-8", errors="replace").read()[-600:]
        shown = os.path.relpath(args.cli_dll, ROOT) if args.cli_dll.startswith(ROOT) else args.cli_dll
        if not check(f"graphsim serve listening on localhost:{sim_port} ({shown})", up, log_tail):
            return
        upstream = ["--target", f"http://localhost:{sim_port}"]
    gateway, gw_port, banner = start_gateway(upstream, os.path.join(WORK, "gateway.log"))
    started.append(gateway)
    if not check("gateway listening on 127.0.0.1 (free port)", gw_port, banner):
        return
    note(banner)
    gw = Gateway(gw_port)
    try:
        check_static(gw)
        check_gateway_security(gw)
        megan_token, adele_token = check_auth(gw, scopes, scope_names)
        if not megan_token or not adele_token:
            return
        chat_id = check_chat_flows(gw, megan_token, adele_token, marker)
        channel = check_channel_flows(gw, megan_token, marker)
        check_presence(gw, megan_token)
    except Exception as error:  # noqa: BLE001 - a crashed stage is a failure, not a traceback
        check("API stages completed without exceptions", False, f"{type(error).__name__}: {error}")
        return
    if args.no_browser:
        note("browser smoke skipped (--no-browser)")
    elif not chat_id or not channel:
        note("browser smoke skipped: API stage failed")
    else:
        driver = find_chromedriver()
        if driver:
            browser_smoke(gw, driver, args.shots, adele_token, {"chat_id": chat_id, **channel}, marker)
        else:
            note("browser smoke skipped: no chromedriver (set CHROMEDRIVER or install chromium's driver)")


def main():
    parser = argparse.ArgumentParser(description="Teams web client + gateway check")
    parser.add_argument("--cli-dll", default=os.environ.get("GRAPHSIM_CLI_DLL", DEFAULT_CLI), help="graphsim.dll to run with 'serve'")
    parser.add_argument("--devproxy", action="store_true", help="run the simulator inside Dev Proxy (gateway --proxy/--ca) instead of graphsim serve")
    parser.add_argument("--no-browser", action="store_true", help="skip the headless Chromium smoke")
    parser.add_argument("--shots", default=os.path.join(WORK, "screenshots"), help="screenshot directory")
    parser.add_argument("--headed", action="store_true", help="run the browser smoke in a visible window on $DISPLAY instead of headless")
    args = parser.parse_args()
    global HEADED
    HEADED = args.headed
    os.makedirs(WORK, exist_ok=True)
    scopes, scope_names = spa_scopes()
    started = []
    try:
        run_stages(args, scopes, scope_names, secrets.token_hex(3), started)
    finally:
        for proc in reversed(started):
            stop(proc, signal.SIGINT if proc is started[0] else signal.SIGTERM)
        check(f"stopped {'Dev Proxy' if args.devproxy else 'graphsim serve'} and the gateway", all(p.poll() is not None for p in started))
    print(f"\nlogs: {WORK}/{'devproxy' if args.devproxy else 'graphsim'}.log, {WORK}/gateway.log")
    if gaps:
        print(f"{len(gaps)} simulator gap(s) noted (informational).")
    print("ALL OK" if not failures else f"{len(failures)} FAILURE(S): {failures}")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
