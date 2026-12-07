"""Shared harness for the cross-feature Graph e2e suite (stdlib only).

Two transports, same scenarios:
  * direct   - `graphsim serve` over loopback HTTP: https://<host>/<path> becomes http://localhost:<port>/<host>/<path>.
  * devproxy - the real Dev Proxy with GraphSimulatorPlugin: HTTPS CONNECT through the proxy, TLS pinned to the Dev Proxy
               root exported into the run's isolated HOME (nothing trusted system-wide, no system proxy).
Requests only ever go to hosts the plugin watches; anything else is refused before it can reach the internet.

Tokens come from the simulated Entra ID through the same transport (ROPC / client credentials / auth code + PKCE ...),
never minted locally, so every scenario also exercises the identity layer.

A scenario module exposes NAME, TITLE and run(ctx). Use ctx.check / ctx.expect for assertions (they never raise), and
ctx.gap(...) for a documented simulator limitation that is not a failure of what the module asserts.
"""
import base64
import hashlib
import http.client
import json
import os
import re
import secrets
import ssl
import time
import urllib.parse

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
TENANT = "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b"
GRAPH = "https://graph.microsoft.com/v1.0"
GRAPH_BETA = "https://graph.microsoft.com/beta"
LOGIN = f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0"

USERS = {
    "megan": ("6e7b768e-07e2-4810-8459-485f84f8f204", "megan@contoso.com"),
    "adele": ("87d349ed-44d7-43e1-9a83-5f2406dee5bd", "adele@contoso.com"),
    "alex": ("4782e723-f4f4-4af3-a76e-25e3bab0d896", "alex@contoso.com"),
    "diego": ("d4957c9d-869e-4364-830c-d0c95be72738", "diego@contoso.com"),
    "lynne": ("626cbf8c-5dde-46b0-8385-9e40d64736fe", "lynne@contoso.com"),
    "lee": ("c3b8a9d2-1e4f-4a6b-9c7d-2e5f8a1b3c4d", "leeg@contoso.com"),
}
SALES_TEAM = "b320ee12-b1cd-4cca-b648-a437be61c5cd"
ENGINEERS_GROUP = "02bd9fd6-8f93-4758-87c3-1fb73740a315"
HR_SITE = "contoso.sharepoint.com,7f1d0c3e-2b4a-4d6e-9f8a-1c2b3d4e5f60,0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"
ROOT_SITE = "contoso.sharepoint.com,2c712a7a-5a9c-4c8a-a2ba-0d3e5ad2f7e1,9e5a1b3f-0d4c-4b8e-8f2a-6c1d7e9b0a52"
SUBSCRIPTION = "9f1c2d3e-4b5a-6789-0abc-def123456789"
# Public client used for delegated tokens (ROPC / auth code + PKCE): the repo's sample client.
PUBLIC_CLIENT = "3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c"
# Confidential sample client (client credentials): Mail.Read, User.Read.All, Files.Read.All, Sites.Read.All, Calendars.Read.
AGENT_APP = "8d9f2a1e-7c3b-4e5d-9a0f-1b2c3d4e5f6a"

# Hosts the Dev Proxy plugin watches (devproxyrc.json); requests to anything else are refused.
WATCHED = re.compile(r"^(graph\.microsoft\.com|login\.microsoftonline\.com|login\.microsoft\.com|login\.windows\.net|"
                     r"sts\.windows\.net|workiq\.svc\.cloud\.microsoft|management\.azure\.com|[a-z0-9-]+\.vault\.azure\.net|"
                     r"login\.botframework\.com|smba\.trafficmanager\.net|169\.254\.169\.254|"
                     r"api\.bap\.microsoft\.com|([a-z0-9-]+\.)*api\.powerplatform\.com|api\.powerapps\.com|"
                     r"[a-z0-9-]+\.crm[0-9]*\.dynamics\.com|[a-z0-9.-]+\.azure-apim\.net|[a-z0-9.-]+\.azure-apihub\.net|"
                     r"contoso\.sharepoint\.com|azcliprod\.blob\.core\.windows\.net)$")


def seed_text():
    return open(os.path.join(ROOT, "packs", "seed.yaml"), encoding="utf-8").read()


def seed_password():
    """The shared persona password lives in the seed (passwordProfile); it is never hard-coded here."""
    match = re.search(r"'passwordProfile', object\('password', '([^']+)'", seed_text())
    return match.group(1) if match else ""


def seed_app_secret(app_id):
    match = re.search(r"'appId', '" + re.escape(app_id) + r"'.*?'_secrets', array\('([^']+)'\)", seed_text(), re.S)
    return match.group(1) if match else ""


def jwt_claims(token):
    try:
        part = token.split(".")[1]
        return json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))
    except (IndexError, ValueError, AttributeError):
        return {}


def b64url(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


# ------------------------------------------------------------------------------------------------ responses
class Response:
    def __init__(self, method, url, status, headers, body):
        self.method, self.url, self.status, self.headers, self.body = method, url, status, headers, body
        self.json = None
        if body and "json" in headers.get("content-type", ""):
            try:
                self.json = json.loads(body)
            except ValueError:
                self.json = None

    @property
    def text(self):
        return self.body.decode("utf-8", "replace") if self.body else ""

    def get(self, key, default=None):
        return self.json.get(key, default) if isinstance(self.json, dict) else default

    @property
    def value(self):
        """The `value` array of a collection response ([] when absent)."""
        return self.get("value") or []

    @property
    def error(self):
        err = self.get("error")
        return err if isinstance(err, dict) else {}

    def __repr__(self):
        return f"{self.method} {self.url} -> {self.status} {self.text[:300]}"


# ------------------------------------------------------------------------------------------------ transports
class Transport:
    mode = "?"

    def __init__(self):
        self.log = []  # (method, url, status)

    def request(self, method, url, headers=None, data=None, timeout=60):
        split = urllib.parse.urlsplit(url)
        if split.scheme not in ("https", "http") or not WATCHED.match(split.hostname or ""):
            raise ValueError(f"refusing a request to an unwatched host: {url}")
        path = (split.path or "/") + (f"?{split.query}" if split.query else "")
        path = path.replace(" ", "%20")
        status, out_headers, body = self._send(method, split, path, dict(headers or {}), data, timeout)
        self.log.append((method, url, status))
        return Response(method, url, status, out_headers, body)


class DirectTransport(Transport):
    mode = "direct"

    def __init__(self, port):
        super().__init__()
        self.port = port

    def _send(self, method, split, path, headers, data, timeout):
        conn = http.client.HTTPConnection("localhost", self.port, timeout=timeout)
        try:
            conn.request(method, f"/{split.hostname}{path}", body=data, headers=headers)
            response = conn.getresponse()
            return response.status, {k.lower(): v for k, v in response.getheaders()}, response.read()
        finally:
            conn.close()


class ProxyTransport(Transport):
    mode = "devproxy"

    def __init__(self, proxy_port, cafile):
        super().__init__()
        self.proxy_port = proxy_port
        # Only the exported Dev Proxy root is trusted (create_default_context with cafile skips the system store).
        self.context = ssl.create_default_context(cafile=cafile)

    def _send(self, method, split, path, headers, data, timeout):
        if split.scheme == "https":
            conn = http.client.HTTPSConnection("127.0.0.1", self.proxy_port, timeout=timeout, context=self.context)
            conn.set_tunnel(split.hostname, split.port or 443)
            target = path
        else:
            conn = http.client.HTTPConnection("127.0.0.1", self.proxy_port, timeout=timeout)
            target = urllib.parse.urlunsplit(split)
        try:
            conn.request(method, target, body=data, headers=headers)
            response = conn.getresponse()
            return response.status, {k.lower(): v for k, v in response.getheaders()}, response.read()
        finally:
            conn.close()


# ------------------------------------------------------------------------------------------------ API clients
class Api:
    """Bearer-authenticated client for one resource. Paths are relative to `base` unless absolute."""

    def __init__(self, ctx, token, base=GRAPH):
        self.ctx, self.token, self.base = ctx, token, base

    @property
    def claims(self):
        return jwt_claims(self.token)

    def url(self, path):
        return path if path.startswith("https://") or path.startswith("http://") else f"{self.base}{path}"

    def call(self, method, path, body=None, headers=None, raw=None, content_type=None):
        hdrs = {"Accept": "application/json"}
        if self.token:
            hdrs["Authorization"] = f"Bearer {self.token}"
        data = None
        if raw is not None:
            data = raw if isinstance(raw, bytes) else str(raw).encode()
            hdrs["Content-Type"] = content_type or "application/octet-stream"
        elif body is not None:
            data = json.dumps(body).encode()
            hdrs["Content-Type"] = content_type or "application/json"
        hdrs.update(headers or {})
        return self.ctx.transport.request(method, self.url(path), hdrs, data)

    def get(self, path, **kw):
        return self.call("GET", path, **kw)

    def post(self, path, body=None, **kw):
        return self.call("POST", path, body=body if body is not None or "raw" in kw else {}, **kw)

    def patch(self, path, body, **kw):
        return self.call("PATCH", path, body=body, **kw)

    def put(self, path, body=None, **kw):
        return self.call("PUT", path, body=body, **kw)

    def delete(self, path, **kw):
        return self.call("DELETE", path, **kw)

    def all(self, path, max_pages=20, headers=None):
        """Follow @odata.nextLink; returns (last response, items)."""
        items, url, response = [], path, None
        for _ in range(max_pages):
            response = self.get(url, headers=headers)
            if response.status != 200:
                return response, items
            items.extend(response.value)
            url = response.get("@odata.nextLink")
            if not url:
                break
        return response, items

    def delta(self, path, max_rounds=20):
        """Run a delta round to completion; returns (items, deltaLink)."""
        items, url = [], path
        for _ in range(max_rounds):
            response = self.get(url)
            if response.status != 200:
                return None, None
            items.extend(response.value)
            if response.get("@odata.deltaLink"):
                return items, response.get("@odata.deltaLink")
            url = response.get("@odata.nextLink")
            if not url:
                return items, None
        return items, None


# ------------------------------------------------------------------------------------------------ context
class Ctx:
    def __init__(self, transport, marker=None):
        self.transport = transport
        self.marker = marker or time.strftime("%H%M%S")
        self.password = seed_password()
        self.feature = None
        self.results = []  # (feature, name, ok, detail)
        self.gaps = []
        self._tokens = {}

    # -------------------------------------------------------------------------------- reporting
    def check(self, name, condition, detail=""):
        ok = bool(condition)
        print(f"{'ok  ' if ok else 'FAIL'} [{self.feature}] {name}" + ("" if ok or detail in ("", None) else f"  [{str(detail)[:500]}]"),
              flush=True)
        self.results.append((self.feature, name, ok, "" if ok else str(detail)[:2000]))
        return ok

    def expect(self, response, status, name, predicate=None):
        """Assert the status (int or tuple) and an optional predicate on the response; returns the response."""
        wanted = status if isinstance(status, tuple) else (status,)
        ok = response.status in wanted
        if ok and predicate is not None:
            try:
                ok = bool(predicate(response))
            except Exception as error:  # noqa: BLE001 - a predicate crash is a failed assertion
                self.check(name, False, f"predicate raised {type(error).__name__}: {error}; {response!r}")
                return response
        self.check(name, ok, repr(response))
        return response

    def gap(self, text):
        self.gaps.append((self.feature, text))
        print(f"gap  [{self.feature}] {text}", flush=True)

    def note(self, text):
        print(f"note [{self.feature}] {text}", flush=True)

    # -------------------------------------------------------------------------------- Entra
    def token_request(self, form, tenant=TENANT, version="v2.0"):
        url = f"https://login.microsoftonline.com/{tenant}/oauth2/{version}/token" if version else \
            f"https://login.microsoftonline.com/{tenant}/oauth2/token"
        return self.transport.request("POST", url, {"Content-Type": "application/x-www-form-urlencoded", "Accept": "application/json"},
                                      urllib.parse.urlencode(form).encode())

    def ropc(self, user, scopes, client=PUBLIC_CLIENT, resource="https://graph.microsoft.com"):
        upn = USERS[user][1] if user in USERS else user
        key = ("ropc", upn, client, resource, tuple(sorted(scopes)))
        if key not in self._tokens:
            response = self.token_request({"client_id": client, "grant_type": "password", "username": upn, "password": self.password,
                                           "scope": " ".join(f"{resource}/{s}" if "://" not in s else s for s in scopes)})
            if response.status != 200:
                raise RuntimeError(f"ROPC for {upn} failed: {response!r}")
            self._tokens[key] = response.json["access_token"]
        return self._tokens[key]

    def client_credentials(self, client=AGENT_APP, secret=None, resource="https://graph.microsoft.com"):
        key = ("cc", client, resource)
        if key not in self._tokens:
            response = self.token_request({"client_id": client, "client_secret": secret or seed_app_secret(client),
                                           "grant_type": "client_credentials", "scope": f"{resource}/.default"})
            if response.status != 200:
                raise RuntimeError(f"client credentials for {client} failed: {response!r}")
            self._tokens[key] = response.json["access_token"]
        return self._tokens[key]

    def user(self, user, scopes, base=GRAPH, client=PUBLIC_CLIENT, resource="https://graph.microsoft.com"):
        """A delegated API client for a persona (megan/adele/alex/diego/lynne or a UPN)."""
        return Api(self, self.ropc(user, scopes, client=client, resource=resource), base)

    def app(self, client=AGENT_APP, secret=None, base=GRAPH, resource="https://graph.microsoft.com"):
        return Api(self, self.client_credentials(client, secret, resource), base)

    def anonymous(self, base=GRAPH):
        return Api(self, None, base)

    def pkce(self):
        verifier = b64url(secrets.token_bytes(32))
        return verifier, b64url(hashlib.sha256(verifier.encode()).digest())

    def authorize(self, params, tenant=TENANT):
        """GET /authorize without following redirects; returns (response, parsed Location query)."""
        url = f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize?" + urllib.parse.urlencode(params)
        response = self.transport.request("GET", url, {"Accept": "text/html"})
        location = response.headers.get("location", "")
        split = urllib.parse.urlsplit(location)
        query = dict(urllib.parse.parse_qsl(split.query or split.fragment))
        return response, location, query
