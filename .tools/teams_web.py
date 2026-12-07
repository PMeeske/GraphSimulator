#!/usr/bin/env python3
"""Teams web client gateway: serves ui/teams-web/ and forwards simulated Microsoft cloud traffic.

The browser only ever talks to this gateway (same origin, so no CORS). Requests to /<host>/<path> for an allowed
Microsoft host are forwarded either
  * to the GraphSimulator CLI (`graphsim serve`):  --target http://localhost:5480
        /graph.microsoft.com/v1.0/me  ->  http://localhost:5480/graph.microsoft.com/v1.0/me
  * or through Dev Proxy (GraphSimulatorPlugin):   --proxy http://127.0.0.1:8000 --ca devproxy-root.pem
        /graph.microsoft.com/v1.0/me  ->  https://graph.microsoft.com/v1.0/me via the HTTP proxy, with TLS verified
        against that root certificate ONLY (no system trust store, so nothing can reach the real cloud).

30x Location headers are rewritten so redirects stay on the gateway: a Location that points at the gateway itself
(the OAuth redirect_uri http://127.0.0.1:<port>/auth/callback) becomes relative, https://<allowed host>/... becomes
/<host>/..., and a Location under the --target base is stripped back to /<host>/....

Everything else is a static file from --root (default ui/teams-web); /auth/callback serves index.html.
Binds 127.0.0.1 only; rejects foreign Host headers (DNS rebinding) and cross-origin requests to the proxied routes
(a random web page must not be able to drive the simulator through the gateway, least of all one that runs with
settings.auth.requireToken: false, where a request without a token acts as the default user).
Stdlib only.

usage: teams_web.py (--target URL | --proxy URL --ca PEM) [--port 5490] [--root DIR] [--allow-host HOST]... [--timeout S] [--verbose]
The Copilot agent chat (ui/copilot-web) uses the same gateway: .tools/copilot_web.py.
"""
import argparse
import http.client
import http.server
import json
import mimetypes
import os
import posixpath
import re
import ssl
import sys
import urllib.parse

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_UI = os.path.join(ROOT, "ui", "teams-web")
DEFAULT_HOSTS = [
    "graph.microsoft.com",
    "login.microsoftonline.com",
    "login.microsoft.com",
    "login.windows.net",
    "sts.windows.net",
]
SPA_ROUTES = {"/", "/auth/callback", "/index.html"}
HOP_BY_HOP = {"connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "te", "trailer", "trailers",
              "transfer-encoding", "upgrade", "proxy-connection"}
# Request headers never forwarded upstream: browser/origin metadata and encodings we would have to decode.
DROP_REQUEST = HOP_BY_HOP | {"host", "origin", "referer", "accept-encoding", "content-length", "cookie"}
STATIC_TYPES = {".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8",
                ".mjs": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8",
                ".svg": "image/svg+xml", ".png": "image/png", ".ico": "image/x-icon", ".json": "application/json"}
CSP = ("default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; "
       "connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'")
HOST_SEGMENT = re.compile(r"^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+(:\d+)?$")


class Upstream:
    """Forwards one request to the simulated host; returns (status, reason, headers, body)."""

    def __init__(self, target=None, proxy=None, ca=None, timeout=60):
        self.timeout = timeout
        self.target = urllib.parse.urlsplit(target.rstrip("/")) if target else None
        self.proxy = urllib.parse.urlsplit(proxy) if proxy else None
        self.context = None
        if self.proxy:
            if not ca or not os.path.isfile(ca):
                raise SystemExit("--proxy needs --ca <root certificate PEM exported from Dev Proxy>")
            # cafile given => the default system CAs are NOT loaded: only the Dev Proxy root is trusted.
            self.context = ssl.create_default_context(cafile=ca)
            self.context.check_hostname = True
            self.context.verify_mode = ssl.CERT_REQUIRED

    def describe(self):
        if self.target:
            return f"target {urllib.parse.urlunsplit(self.target)}"
        return f"Dev Proxy {urllib.parse.urlunsplit(self.proxy)} (TLS pinned to the given root CA)"

    def base_url(self):
        return urllib.parse.urlunsplit(self.target) if self.target else None

    def forward(self, method, host, path_qs, headers, body):
        if self.target:
            port = self.target.port or (443 if self.target.scheme == "https" else 80)
            cls = http.client.HTTPSConnection if self.target.scheme == "https" else http.client.HTTPConnection
            conn = cls(self.target.hostname, port, timeout=self.timeout)
            url = f"{self.target.path}/{host}{path_qs}"
            headers["Host"] = self.target.netloc
        elif host.split(":")[0] == "169.254.169.254":
            # Plain-HTTP host (IMDS): absolute-form request through the proxy.
            conn = http.client.HTTPConnection(self.proxy.hostname, self.proxy.port or 8000, timeout=self.timeout)
            url = f"http://{host}{path_qs}"
            headers["Host"] = host
        else:
            conn = http.client.HTTPSConnection(self.proxy.hostname, self.proxy.port or 8000, timeout=self.timeout,
                                               context=self.context)
            name, _, port = host.partition(":")
            conn.set_tunnel(name, int(port or 443))
            url = path_qs
            headers["Host"] = host
        try:
            conn.request(method, url, body=body, headers=headers)
            response = conn.getresponse()
            data = response.read()
            return response.status, response.reason, response.getheaders(), data
        finally:
            conn.close()


class Gateway(http.server.ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def __init__(self, port, root, upstream, hosts, verbose):
        self.root = os.path.realpath(root)
        self.upstream = upstream
        self.hosts = {h.lower() for h in hosts if not h.startswith("*.")}
        self.suffixes = tuple(sorted(h[1:].lower() for h in hosts if h.startswith("*.")))   # "*.crm.dynamics.com" -> ".crm.dynamics.com"
        self.verbose = verbose
        super().__init__(("127.0.0.1", port), Handler)
        self.port = self.server_address[1]
        self.self_hosts = {f"127.0.0.1:{self.port}", f"localhost:{self.port}"}
        self.origins = {f"http://{h}" for h in self.self_hosts}

    def allows(self, host):
        host = host.lower()
        return host in self.hosts or (bool(self.suffixes) and host.split(":")[0].endswith(self.suffixes))


class Handler(http.server.BaseHTTPRequestHandler):
    server_version = "teams-web-gateway"
    sys_version = ""
    protocol_version = "HTTP/1.1"

    # ------------------------------------------------------------------ plumbing
    def log_message(self, fmt, *args):
        pass

    def log(self, status, note=""):
        if self.server.verbose or status >= 500:
            path = self.path.split("?", 1)[0]  # never log query strings (authorization codes live there)
            sys.stderr.write(f"[teams-web] {self.command} {path} -> {status}{(' ' + note) if note else ''}\n")

    def send(self, status, body=b"", content_type="text/plain; charset=utf-8", headers=()):
        self.send_response(status)
        sent = set()
        for name, value in headers:
            self.send_header(name, value)
            sent.add(name.lower())
        if body is not None and "content-type" not in sent:
            self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body or b"")))
        self.end_headers()
        if self.command != "HEAD" and body:
            self.wfile.write(body)
        self.log(status)

    def error_json(self, status, code, message):
        body = json.dumps({"error": {"code": code, "message": message}}).encode()
        self.send(status, body, "application/json; charset=utf-8")

    def do_GET(self):
        self.dispatch()

    def do_HEAD(self):
        self.dispatch()

    def do_POST(self):
        self.dispatch()

    def do_PUT(self):
        self.dispatch()

    def do_PATCH(self):
        self.dispatch()

    def do_DELETE(self):
        self.dispatch()

    def do_OPTIONS(self):
        self.dispatch()

    # ------------------------------------------------------------------ routing
    def dispatch(self):
        try:
            host_header = (self.headers.get("Host") or "").lower()
            if host_header not in self.server.self_hosts:
                return self.send(403, b"Forbidden: unexpected Host header.\n")
            raw = self.path if self.path.startswith("/") else "/"
            path, _, query = raw.partition("?")
            if path == "/_gateway/info":
                info = {"upstream": self.server.upstream.describe(), "hosts": sorted(self.server.hosts) + [f"*{s}" for s in self.server.suffixes]}
                return self.send(200, json.dumps(info).encode(), "application/json; charset=utf-8",
                                 [("Cache-Control", "no-store")])
            first, _, rest = path[1:].partition("/")
            if HOST_SEGMENT.match(first) and self.server.allows(first):
                return self.proxy(first.lower(), "/" + rest + (("?" + query) if query else ""))
            return self.static(path)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def static(self, path):
        if self.command not in ("GET", "HEAD"):
            return self.send(405, b"Method not allowed.\n", headers=[("Allow", "GET, HEAD")])
        rel = "index.html" if path in SPA_ROUTES else urllib.parse.unquote(path).lstrip("/")
        normalized = posixpath.normpath("/" + rel).lstrip("/")
        if "\x00" in rel or normalized != rel or rel.startswith(".") or "/." in rel:
            return self.send(404, b"Not found.\n")
        full = os.path.realpath(os.path.join(self.server.root, normalized))
        if not full.startswith(self.server.root + os.sep) or not os.path.isfile(full):
            return self.send(404, b"Not found.\n")
        ext = os.path.splitext(full)[1].lower()
        content_type = STATIC_TYPES.get(ext) or mimetypes.guess_type(full)[0] or "application/octet-stream"
        with open(full, "rb") as handle:
            body = handle.read()
        self.send(200, body, content_type, [
            ("Cache-Control", "no-store"),
            ("Content-Security-Policy", CSP),
            ("X-Content-Type-Options", "nosniff"),
            ("Referrer-Policy", "no-referrer"),
            ("X-Frame-Options", "DENY"),
        ])

    def same_origin(self):
        origin = self.headers.get("Origin")
        if origin and origin.lower() not in self.server.origins:
            return False
        site = self.headers.get("Sec-Fetch-Site")
        return site in (None, "", "same-origin", "none")

    def proxy(self, host, path_qs):
        if not self.same_origin():
            return self.error_json(403, "CrossOriginBlocked", "This gateway only serves same-origin requests.")
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length else None
        headers = {k: v for k, v in self.headers.items() if k.lower() not in DROP_REQUEST and not k.lower().startswith("sec-")}
        cookies = self.forward_cookies(host)
        if cookies:
            headers["Cookie"] = cookies
        if body is not None:
            headers["Content-Length"] = str(len(body))
        try:
            status, reason, upstream_headers, data = self.server.upstream.forward(self.command, host, path_qs, headers, body)
        except (OSError, http.client.HTTPException, ssl.SSLError) as error:
            self.log(502, type(error).__name__)
            return self.error_json(502, "BadGateway", f"Upstream request failed: {type(error).__name__}: {error}")
        self.send_response(status, reason)
        for name, value in upstream_headers:
            lower = name.lower()
            if lower in HOP_BY_HOP or lower == "content-length":
                continue
            if lower == "location":
                value = self.rewrite_location(value, host)
            elif lower == "set-cookie":
                value = self.rewrite_cookie(value, host)
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        if self.command != "HEAD" and data:
            self.wfile.write(data)
        self.log(status)

    # ------------------------------------------------------------------ rewriting
    def rewrite_location(self, location, host):
        parts = urllib.parse.urlsplit(location)
        tail = urllib.parse.urlunsplit(("", "", parts.path or "/", parts.query, parts.fragment))
        if not parts.scheme and not parts.netloc:
            # Relative to the upstream URL: absolute paths are re-rooted under /<host>.
            return f"/{host}{location}" if location.startswith("/") else location
        base = self.server.upstream.base_url()
        if base and location.startswith(base + "/"):
            return location[len(base):]
        if parts.netloc.lower() in self.server.self_hosts:
            return tail  # the gateway itself (e.g. the OAuth redirect_uri): keep the browser on this origin
        if parts.scheme in ("https", "http") and self.server.allows(parts.netloc):
            return f"/{parts.netloc.lower()}{tail}"
        return location

    def rewrite_cookie(self, value, host):
        attributes = []
        for index, attribute in enumerate(value.split(";")):
            name = attribute.strip().split("=", 1)[0].lower()
            if index and name in ("domain", "secure", "samesite"):
                continue
            if index and name == "path":
                attribute = f" Path=/{host}{attribute.split('=', 1)[1].strip() if '=' in attribute else '/'}"
            attributes.append(attribute)
        if not any(a.strip().lower().startswith("path=") for a in attributes[1:]):
            attributes.append(f" Path=/{host}/")
        attributes.append(" SameSite=Strict")
        return ";".join(attributes)

    def forward_cookies(self, host):
        # Cookies set by a proxied host are path-scoped to /<host>/ by rewrite_cookie, so the browser only sends
        # that host's cookies here; forward them as-is.
        return self.headers.get("Cookie")


def main(name="teams-web"):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--target", help="graphsim serve base URL, e.g. http://localhost:5480")
    mode.add_argument("--proxy", help="Dev Proxy URL, e.g. http://127.0.0.1:8000 (requires --ca)")
    parser.add_argument("--ca", help="Dev Proxy root certificate PEM (devproxy-beta cert export --file ...)")
    parser.add_argument("--port", type=int, default=5490, help="listen port on 127.0.0.1 (0 = pick a free port)")
    parser.add_argument("--root", default=DEFAULT_UI, help="static SPA directory (default ui/teams-web)")
    parser.add_argument("--allow-host", action="append", default=[], help="extra simulated host to forward; '*.example.com' allows every host below example.com")
    parser.add_argument("--timeout", type=float, default=60, help="upstream timeout in seconds")
    parser.add_argument("--verbose", action="store_true", help="log every request (paths only, never query strings)")
    args = parser.parse_args()
    if args.ca and not args.proxy:
        parser.error("--ca only applies with --proxy")
    if not os.path.isfile(os.path.join(args.root, "index.html")):
        parser.error(f"{args.root} has no index.html")

    upstream = Upstream(target=args.target, proxy=args.proxy, ca=args.ca, timeout=args.timeout)
    server = Gateway(args.port, args.root, upstream, DEFAULT_HOSTS + args.allow_host, args.verbose)
    print(f"{name} gateway listening on http://127.0.0.1:{server.port}/ -> {upstream.describe()}", flush=True)
    try:
        server.serve_forever(poll_interval=0.25)
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
