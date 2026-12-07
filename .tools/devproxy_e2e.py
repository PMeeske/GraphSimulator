#!/usr/bin/env python3
"""End-to-end check of the Dev Proxy integration: Dev Proxy 4.1 + GraphSimulatorPlugin + the LLM rewrite,
driven with curl (README scenario) and the Microsoft Agent Framework agent sample.

No model runs here. The repo's devproxyrc.json is copied with its LLM rewrite pointed at a local stub that
speaks the OpenAI chat-completions protocol and scripts the tool calls a model would make
(list_messages -> create_draft -> answer). Dev Proxy runs with an isolated HOME, so it creates its own root
certificate under the work dir and never touches the user's profile or trust store.

usage: devproxy_e2e.py [--skip-agent] [--skip-bot]

The Teams stage runs the Microsoft 365 Agents SDK sample bot (samples/GraphSimulator.TeamsBot) on :3978 against
the simulated Teams channel: inbound JWTs validated by the SDK, replies through the simulated Bot Connector.
"""
import http.server
import json
import os
import re
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request


def jwt_claims(token):
    import base64
    try:
        part = token.split(".")[1]
        return json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))
    except (IndexError, ValueError, AttributeError):
        return {}

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PROXY_BIN = f"{ROOT}/.tools/devproxy-v4.1.0-beta.2/devproxy-beta"
DOTNET = os.path.join(os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")), "dotnet")
AGENT_DLL = f"{ROOT}/samples/GraphSimulator.Agent/bin/Debug/net11.0/GraphSimulator.Agent.dll"
WORK = os.path.join(os.environ.get("TMPDIR", "/tmp"), "graphsim-e2e")
SAMPLE_CLIENT = "3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c"
GRAPH = "https://graph.microsoft.com/v1.0"
MEGAN = "6e7b768e-07e2-4810-8459-485f84f8f204"
ADELE = "87d349ed-44d7-43e1-9a83-5f2406dee5bd"
SALES_TEAM = "b320ee12-b1cd-4cca-b648-a437be61c5cd"
TEAMS_BOT = "5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90"
TEAMS_APP = "0d8c6b1e-3f2a-4b5c-9d7e-8f1a2b3c4d5e"
SEND_SUBJECT = "Retail launch budget confirmed"

failures = []


def check(name, condition, detail=""):
    print(f"{'ok  ' if condition else 'FAIL'} {name}" + (f"  [{detail}]" if detail and not condition else ""))
    if not condition:
        failures.append(name)
    return condition


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


# ---------------------------------------------------------------- stub chat-completions endpoint
class StubModel(http.server.BaseHTTPRequestHandler):
    calls = []

    def log_message(self, *args):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        StubModel.calls.append({"path": self.path, "body": body})
        reply = json.dumps(self.respond(body)).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(reply)))
        self.end_headers()
        self.wfile.write(reply)

    @staticmethod
    def respond(request):
        tools = [t["function"]["name"] for t in request.get("tools") or []]
        results = [m for m in request.get("messages", []) if m.get("role") == "tool"]
        sending = "send adele" in first_user_text(request).lower()

        def tool(suffix):
            return next((n for n in tools if n.endswith(suffix)), None)

        if tools and not results and sending:
            return completion(tool_call(tool("send_mail"), {
                "to": "adele@contoso.com", "subject": SEND_SUBJECT,
                "body": "Confirmed: the retail launch budget stays at $80,000."}))
        if tools and not results:
            return completion(tool_call(tool("list_messages"), {"top": 3}))
        if sending:
            return completion({"role": "assistant", "content": f"send_mail result: {results[-1]['content']}"})
        if tools and len(results) == 1:
            newest = lower_keys(json.loads(results[0]["content"])[0])
            return completion(tool_call(tool("create_draft"), {
                "to": newest["from"] or newest["fromname"],
                "subject": f"Re: {newest['subject']}",
                "body": "Thanks for the note - I'll get back to you by tomorrow.",
            }))
        if results:
            draft = lower_keys(json.loads(results[-1]["content"]))
            return completion({"role": "assistant", "content": f"Drafted '{draft['subject']}' to {draft['to']} (id {draft['id']})."})
        last = request.get("messages", [{}])[-1].get("content")
        return completion({"role": "assistant", "content": f"stub reply to: {last}"})


def lower_keys(item):
    # Tool results are serialized by the agent framework; accept camelCase or PascalCase.
    return {k.lower(): v for k, v in item.items()}


def first_user_text(request):
    for message in request.get("messages", []):
        if message.get("role") == "user":
            content = message.get("content") or ""
            if isinstance(content, list):
                content = " ".join(part.get("text", "") for part in content if isinstance(part, dict))
            return content
    return ""


def tool_call(name, arguments):
    return {"role": "assistant", "content": None, "tool_calls": [
        {"id": f"call_{len(StubModel.calls)}", "type": "function", "function": {"name": name, "arguments": json.dumps(arguments)}}]}


def completion(message):
    return {
        "id": f"chatcmpl-stub-{len(StubModel.calls)}", "object": "chat.completion", "created": int(time.time()), "model": "stub",
        "choices": [{"index": 0, "message": message, "finish_reason": "tool_calls" if message.get("tool_calls") else "stop"}],
        "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
    }


# ---------------------------------------------------------------- Dev Proxy
def write_config(stub_port):
    rc = json.load(open(f"{ROOT}/devproxyrc.json"))
    for plugin in rc["plugins"]:
        if plugin["name"] == "GraphSimulatorPlugin":
            plugin["pluginPath"] = f"{ROOT}/{plugin['pluginPath']}"
    rc["graphSimulator"]["manifest"] = f"{ROOT}/{rc['graphSimulator']['manifest']}"
    rewrites = json.load(open(f"{ROOT}/{rc['llmRewrites']['rewritesFile']}"))
    for rewrite in rewrites["rewrites"]:
        target = urllib.parse.urlsplit(rewrite["out"]["url"])
        rewrite["out"]["url"] = urllib.parse.urlunsplit(target._replace(netloc=f"127.0.0.1:{stub_port}"))
    json.dump(rewrites, open(f"{WORK}/llm-rewrites.json", "w"), indent=2)
    rc["llmRewrites"]["rewritesFile"] = f"{WORK}/llm-rewrites.json"
    json.dump(rc, open(f"{WORK}/devproxyrc.json", "w"), indent=2)
    return f"{WORK}/devproxyrc.json"


def proxy_env():
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(HOME=f"{WORK}/home", XDG_CONFIG_HOME=f"{WORK}/home/.config", XDG_DATA_HOME=f"{WORK}/home/.local/share", CI="1")
    return env


def start_proxy(config, port, api_port):
    log = open(f"{WORK}/devproxy.log", "w")
    proc = subprocess.Popen(
        [PROXY_BIN, "--config-file", config, "--port", str(port), "--api-port", str(api_port), "--no-first-run", "--log-level", "information"],
        cwd=WORK, env=proxy_env(), stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
    deadline = time.time() + 120
    while time.time() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"Dev Proxy exited with {proc.returncode}; see {WORK}/devproxy.log")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                return proc
        except OSError:
            time.sleep(0.5)
    raise RuntimeError("Dev Proxy did not start listening within 120s")


def stop(proc):
    if proc and proc.poll() is None:
        os.killpg(proc.pid, signal.SIGINT)
        try:
            proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            os.killpg(proc.pid, signal.SIGKILL)
            proc.wait()


# ---------------------------------------------------------------- curl
class Curl:
    def __init__(self, port, cacert):
        self.base = ["curl", "-sS", "--max-time", "60", "--proxy", f"http://127.0.0.1:{port}", "--cacert", cacert]

    def __call__(self, method, url, token=None, json_body=None, form=None, headers=False):
        args = self.base + ["-X", method, url, "-w", "\n__STATUS__%{http_code}"]
        if headers:
            args += ["-D", f"{WORK}/headers.txt"]
        if token:
            args += ["-H", f"Authorization: Bearer {token}"]
        if json_body is not None:
            args += ["-H", "Content-Type: application/json", "--data-binary", json.dumps(json_body)]
        if form is not None:
            args += ["--data-binary", urllib.parse.urlencode(form)]
        out = subprocess.run(args, capture_output=True, text=True, timeout=90)
        text, _, status = out.stdout.rpartition("\n__STATUS__")
        try:
            body = json.loads(text) if text.strip() else None
        except json.JSONDecodeError:
            body = text
        return int(status or 0), body


def seed_value(pattern, path):
    return re.search(pattern, open(path).read()).group(1)


# ---------------------------------------------------------------- Teams bot (Microsoft 365 Agents SDK)
def teams_bot_stage(curl, port, tenant, password):
    """A real Agents SDK bot (samples/GraphSimulator.TeamsBot) on the simulated Teams channel, through Dev Proxy."""
    enc = lambda s: urllib.parse.quote(s, safe="")
    secret = seed_value(r"'appId', '" + TEAMS_BOT + r"', 'displayName', 'Echo Bot'.*?'_secrets', array\('([^']+)'\)", f"{ROOT}/packs/teams-bots.yaml")
    token_url = f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token"

    def user_token(upn, scopes):
        status, body = curl("POST", token_url, form={
            "client_id": SAMPLE_CLIENT, "grant_type": "password", "username": upn, "password": password,
            "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
        return body.get("access_token") if status == 200 and isinstance(body, dict) else None

    megan = user_token("megan@contoso.com", ["Chat.ReadWrite", "ChannelMessage.Send", "ChannelMessage.Read.All", "Channel.ReadBasic.All", "Team.ReadBasic.All"])
    adele = user_token("adele@contoso.com", ["Chat.ReadWrite", "TeamsAppInstallation.ReadWriteSelfForUser"])
    check("bot stage: persona tokens", megan and adele)

    # Channel-side protocol checks through the proxy (spec A1-A5).
    status, cfg = curl("GET", "https://login.botframework.com/v1/.well-known/openidconfiguration")
    check("bot: login.botframework.com metadata via Dev Proxy", status == 200 and cfg.get("issuer") == "https://api.botframework.com", f"{status} {cfg}")
    status, jwks = curl("GET", "https://login.botframework.com/v1/.well-known/keys")
    key = (jwks or {}).get("keys", [{}])[0]
    check("bot: JWKS key endorsed for msteams, no issuer", status == 200 and "msteams" in key.get("endorsements", []) and "issuer" not in key, f"{status} {key}")
    status, body = curl("POST", "https://smba.trafficmanager.net/teams/v3/conversations/x/activities", json_body={"type": "message", "text": "hi"})
    check("bot: connector without token -> 401 ErrorResponse", status == 401 and (body or {}).get("error", {}).get("code") == "Unauthorized", f"{status} {body}")

    bot_dir = f"{ROOT}/samples/GraphSimulator.TeamsBot/bin/Debug/net11.0"
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(DOTNET_ROOT=os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")), ASPNETCORE_URLS="http://localhost:3978", ASPNETCORE_ENVIRONMENT="Production",
               DEVPROXY_URL=f"http://127.0.0.1:{port}", DEVPROXY_ROOT_CERT=f"{WORK}/devproxy-root.pem",
               Connections__ServiceConnection__Settings__ClientSecret=secret)
    bot_log = open(f"{WORK}/teams-bot.log", "w")
    bot = subprocess.Popen([DOTNET, f"{bot_dir}/GraphSimulator.TeamsBot.dll"], cwd=bot_dir, env=env, stdin=subprocess.DEVNULL,
                           stdout=bot_log, stderr=subprocess.STDOUT, start_new_session=True)
    try:
        up = False
        for _ in range(120):
            if bot.poll() is not None:
                break
            try:
                with urllib.request.urlopen(urllib.request.Request("http://localhost:3978/"), timeout=2) as r:
                    up = r.status == 200
                    break
            except (OSError, urllib.error.URLError):
                time.sleep(0.5)
        check("bot: sample bot listening on :3978", up, open(f"{WORK}/teams-bot.log").read()[-1500:])
        if not up:
            return

        # C1: inbound validation is on — a forged channel token is rejected by the bot itself.
        forged = subprocess.run(["curl", "-sS", "-o", "/dev/null", "-w", "%{http_code}", "-X", "POST", "http://localhost:3978/api/messages",
                                 "-H", "Content-Type: application/json", "-H", "Authorization: Bearer eyJhbGciOiJub25lIn0.eyJpc3MiOiJodHRwczovL2FwaS5ib3RmcmFtZXdvcmsuY29tIn0.",
                                 "--data-binary", '{"type":"message"}'], capture_output=True, text=True, timeout=30).stdout
        check("bot: forged inbound token -> 401 from the bot (JWT validation enforced)", forged == "401", forged)

        bot_chat = f"19:{MEGAN}_{TEAMS_BOT}@unq.gbl.spaces"

        def bot_replies(path, token, contains, since_ids=(), timeout=25):
            deadline = time.time() + timeout
            while time.time() < deadline:
                status, body = curl("GET", f"{GRAPH}{path}", token)
                for m in (body or {}).get("value", []) if status == 200 else []:
                    app = (m.get("from") or {}).get("application") or {}
                    if app.get("id") == TEAMS_BOT and contains in (m.get("body") or {}).get("content", "") and m["id"] not in since_ids:
                        return m
                time.sleep(0.5)
            return None

        def ids(path, token):
            return {m["id"] for m in (curl("GET", f"{GRAPH}{path}", token)[1] or {}).get("value", [])}

        # B2: personal chat round trip (inbound JWT validated, outbound client-credentials token, connector reply).
        chat_path = f"/chats/{enc(bot_chat)}/messages"
        status, sent = curl("POST", f"{GRAPH}{chat_path}", megan, json_body={"body": {"content": "hello"}})
        check("bot: Megan -> 'hello' in her chat with Echo Bot", status == 201, f"{status} {sent}")
        reply = bot_replies(chat_path, megan, "echo: hello")
        check("bot: real Agents SDK bot replied 'echo: hello' (from.application = bot)", reply is not None, open(f"{WORK}/teams-bot.log").read()[-2500:])
        before = ids(chat_path, megan)
        curl("POST", f"{GRAPH}{chat_path}", megan, json_body={"body": {"content": "again"}})
        check("bot: second turn 'echo: again'", bot_replies(chat_path, megan, "echo: again", before) is not None)

        # B4/B5: group chat — mention delivered (mention stripped by the SDK), no mention ignored.
        status, chats = curl("GET", f"{GRAPH}/me/chats", megan)
        launch = next((c for c in (chats or {}).get("value", []) if c.get("topic") == "Launch prep"), {})
        group_path = f"/chats/{enc(launch.get('id', ''))}/messages"
        before = ids(group_path, megan)
        curl("POST", f"{GRAPH}{group_path}", megan, json_body={"body": {"content": "plain message, no mention"}})
        curl("POST", f"{GRAPH}{group_path}", megan, json_body={
            "body": {"contentType": "html", "content": "<at id=\"0\">Echo Bot</at> ping"},
            "mentions": [{"id": 0, "mentionText": "Echo Bot", "mentioned": {"application": {"id": TEAMS_BOT, "displayName": "Echo Bot", "applicationIdentityType": "bot"}}}]})
        ping = bot_replies(group_path, megan, "echo: ping", before)
        check("bot: group @mention -> exactly 'echo: ping' (SDK stripped the mention)", ping is not None and ping["body"]["content"] == "echo: ping", str(ping))
        time.sleep(3)
        bot_msgs = [m for m in (curl("GET", f"{GRAPH}{group_path}", megan)[1] or {}).get("value", [])
                    if m["id"] not in before and ((m.get("from") or {}).get("application") or {}).get("id") == TEAMS_BOT]
        check("bot: unmentioned group message got no bot reply", len(bot_msgs) == 1, str([m["body"]["content"] for m in bot_msgs]))

        # B6: channel post that @mentions the bot -> reply in the thread.
        status, channels = curl("GET", f"{GRAPH}/teams/{SALES_TEAM}/channels", megan)
        q4 = next((c for c in (channels or {}).get("value", []) if c.get("displayName") == "Q4 Planning"), {})
        status, post = curl("POST", f"{GRAPH}/teams/{SALES_TEAM}/channels/{enc(q4.get('id', ''))}/messages", megan, json_body={
            "body": {"contentType": "html", "content": "<at id=\"0\">Echo Bot</at> status?"},
            "mentions": [{"id": 0, "mentionText": "Echo Bot", "mentioned": {"application": {"id": TEAMS_BOT, "displayName": "Echo Bot", "applicationIdentityType": "bot"}}}]})
        thread = f"/teams/{SALES_TEAM}/channels/{enc(q4.get('id', ''))}/messages/{(post or {}).get('id', '')}/replies"
        check("bot: channel @mention -> 'echo: status?' in the thread", status == 201 and bot_replies(thread, megan, "echo: status?") is not None)

        # B1: Adele installs the app (personal) -> conversationUpdate -> welcome message in her new chat.
        status, inst = curl("POST", f"{GRAPH}/me/teamwork/installedApps", adele,
                            json_body={"teamsApp@odata.bind": f"{GRAPH}/appCatalogs/teamsApps/{TEAMS_APP}"})
        check("bot: Adele installs Echo Bot", status == 201, f"{status} {inst}")
        welcome = bot_replies(f"/chats/{enc(f'19:{ADELE}_{TEAMS_BOT}@unq.gbl.spaces')}/messages", adele, "I echo what you say")
        check("bot: install -> welcome message (conversationUpdate handled by the SDK)", welcome is not None)
    finally:
        stop(bot)
        log = open(f"{WORK}/teams-bot.log").read()
        # The only expected exception is the forged-token rejection (IDX10504) from the C1 check above.
        unexpected = [line for line in log.splitlines() if ("Exception" in line or "Unhandled" in line) and "IDX10504" not in line]
        check("bot: no unexpected exceptions / unhandled turn errors in the bot log", not unexpected, "\n".join(unexpected[:5]))
        check("bot: connector token fetched from the simulated Entra once, then MSAL cache (B3)",
              log.count("source: IdentityProvider") == 1, str(log.count("source: IdentityProvider")))
        print(f"bot log: {WORK}/teams-bot.log")


def main():
    skip_agent = "--skip-agent" in sys.argv
    skip_bot = "--skip-bot" in sys.argv
    shutil.rmtree(WORK, ignore_errors=True)
    os.makedirs(f"{WORK}/home", exist_ok=True)
    password = seed_value(r"'passwordProfile', object\('password', '([^']+)'", f"{ROOT}/packs/seed.yaml")
    tenant = seed_value(r"tenant:\s*\n\s*id:\s*(\S+)", f"{ROOT}/packs/simulator.yaml")

    stub = http.server.ThreadingHTTPServer(("127.0.0.1", 0), StubModel)
    threading.Thread(target=stub.serve_forever, daemon=True).start()
    port, api_port = free_port(), free_port()
    proxy = None
    try:
        proxy = start_proxy(write_config(stub.server_address[1]), port, api_port)
        export = subprocess.run([PROXY_BIN, "cert", "export", "--file", f"{WORK}/devproxy-root.pem"],
                                cwd=WORK, env=proxy_env(), capture_output=True, text=True, timeout=60)
        check("cert export", export.returncode == 0 and os.path.exists(f"{WORK}/devproxy-root.pem"), export.stderr[-300:])
        curl = Curl(port, f"{WORK}/devproxy-root.pem")
        token_url = f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token"

        def sign_in(scopes, client=SAMPLE_CLIENT):
            return curl("POST", token_url, form={
                "client_id": client, "grant_type": "password", "username": "megan@contoso.com", "password": password,
                "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})

        status, body = sign_in(["User.Read", "Mail.ReadWrite", "Mail.Send"])
        token = body.get("access_token") if isinstance(body, dict) else None
        check("ROPC sign-in via simulated Entra -> 200 + access_token", status == 200 and token, f"{status} {str(body)[:200]}")

        status, body = curl("GET", f"{GRAPH}/me?$select=displayName,mail", token, headers=True)
        check("GET /me -> 200 Megan Bowen", status == 200 and body.get("displayName") == "Megan Bowen", f"{status} {body}")
        check("GET /me carries @odata.context", "@odata.context" in (body or {}))
        check("response Content-Type is JSON", "application/json" in open(f"{WORK}/headers.txt").read().lower())

        status, body = curl("GET", f"{GRAPH}/me/messages?$top=2&$select=subject,from&$orderby=receivedDateTime%20desc", token)
        check("GET /me/messages $top=2 -> 2 items", status == 200 and len(body.get("value", [])) == 2, f"{status} {str(body)[:200]}")

        status, created = curl("POST", f"{GRAPH}/me/messages", token, json_body={
            "subject": "E2E draft", "body": {"contentType": "text", "content": "Created through Dev Proxy."},
            "toRecipients": [{"emailAddress": {"address": "adele@contoso.com"}}]})
        draft_id = created.get("id") if isinstance(created, dict) else None
        check("POST /me/messages -> 201 draft", status == 201 and draft_id and created.get("isDraft") is True, f"{status} {str(created)[:200]}")
        status, body = curl("PATCH", f"{GRAPH}/me/messages/{draft_id}", token, json_body={"subject": "E2E draft (edited)"})
        check("PATCH message -> 200", status == 200 and body.get("subject") == "E2E draft (edited)", f"{status} {str(body)[:200]}")
        status, body = curl("GET", f"{GRAPH}/me/messages/{draft_id}?$select=subject", token)
        check("GET message reflects PATCH (stateful)", status == 200 and body.get("subject") == "E2E draft (edited)", f"{status} {body}")
        status, _ = curl("DELETE", f"{GRAPH}/me/messages/{draft_id}", token)
        check("DELETE message -> 204", status == 204, str(status))
        status, body = curl("GET", f"{GRAPH}/me/messages/{draft_id}", token)
        check("GET deleted message -> 404 OData error", status == 404 and "error" in (body or {}), f"{status} {body}")

        status, body = curl("GET", f"{GRAPH}/me/notARealSegment", token)
        check("unknown segment -> 400 BadRequest naming the segment (as Graph)",
              status == 400 and (body or {}).get("error", {}).get("code") == "BadRequest"
              and "'notARealSegment'" in (body or {}).get("error", {}).get("message", ""), f"{status} {body}")

        # Like Entra v2, a token carries every scope consented for that client+resource, so use a client (Graph
        # Explorer, seeded public client) that only ever consented User.Read.
        status, body = sign_in(["User.Read"], client="de8bc8b5-d9f9-48b1-a8ad-b748da725064")
        narrow = body.get("access_token") if isinstance(body, dict) else None
        claims = jwt_claims(narrow) if narrow else {}
        check("User.Read-only client -> token scp is User.Read (response scope echoes the requested form)",
              status == 200 and claims.get("scp") == "User.Read"
              and [s.rsplit("/", 1)[-1] for s in body.get("scope", "").split()] == ["User.Read"], f"{status} {str(body)[:200]}")
        status, body = curl("GET", f"{GRAPH}/me/messages", narrow)
        check("User.Read-only token on /me/messages -> 403", status == 403, f"{status} {str(body)[:200]}")
        status, body = curl("GET", f"{GRAPH}/me", "not-a-jwt")
        check("malformed bearer token -> 401", status == 401, f"{status} {str(body)[:200]}")
        status, body = curl("GET", f"{GRAPH}/me?$select=id")
        check("no token -> 401 InvalidAuthenticationToken (settings.auth.requireToken: true)",
              status == 401 and (body or {}).get("error", {}).get("code") == "InvalidAuthenticationToken", f"{status} {str(body)[:200]}")

        # App-only: seeded confidential client with application roles Mail.Read, User.Read.All, ... (no Mail.ReadWrite).
        secret = seed_value(r"'_secrets', array\('([^']+)'\)", f"{ROOT}/packs/seed.yaml")
        status, body = curl("POST", token_url, form={
            "client_id": "8d9f2a1e-7c3b-4e5d-9a0f-1b2c3d4e5f6a", "client_secret": secret, "grant_type": "client_credentials",
            "scope": "https://graph.microsoft.com/.default"})
        app_token = body.get("access_token") if isinstance(body, dict) else None
        check("client_credentials -> 200 app token", status == 200 and app_token, f"{status} {str(body)[:200]}")
        megan = f"{GRAPH}/users/6e7b768e-07e2-4810-8459-485f84f8f204"
        status, body = curl("GET", f"{megan}/messages?$top=1&$select=subject", app_token)
        check("app token with Mail.Read role reads a user's mail -> 200", status == 200 and len(body.get("value", [])) == 1, f"{status} {str(body)[:200]}")
        status, body = curl("POST", f"{megan}/messages", app_token, json_body={"subject": "app write"})
        check("app token without Mail.ReadWrite role writes mail -> 403", status == 403, f"{status} {str(body)[:200]}")
        status, body = curl("GET", f"{GRAPH}/me", app_token)
        check("app token on /me -> 400 (delegated-only)", status == 400, f"{status} {str(body)[:200]}")

        before = len(StubModel.calls)
        status, body = curl("POST", "https://api.openai.com/v1/chat/completions",
                            json_body={"model": "llama3.2", "messages": [{"role": "user", "content": "ping"}]})
        check("LLM call rewritten to the local endpoint", status == 200 and len(StubModel.calls) == before + 1
              and StubModel.calls[-1]["path"] == "/v1/chat/completions", f"{status} {str(body)[:200]}")

        if not skip_agent:
            newest = curl("GET", f"{GRAPH}/me/messages?$top=1&$select=subject&$orderby=receivedDateTime%20desc", token)[1]["value"][0]["subject"]
            env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
            env.update(DOTNET_ROOT=os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")), DEVPROXY_URL=f"http://127.0.0.1:{port}",
                       DEVPROXY_ROOT_CERT=f"{WORK}/devproxy-root.pem", GRAPHSIM_PASSWORD=password)
            env.pop("GRAPHSIM_AGENT_APPROVE", None)

            def run_agent(label, prompt=None, approve=None):
                run_env = dict(env, **({"GRAPHSIM_AGENT_APPROVE": approve} if approve else {}))
                before = len(StubModel.calls)
                proc = subprocess.run([DOTNET, AGENT_DLL] + ([prompt] if prompt else []), env=run_env,
                                      stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=300)
                print(f"--- agent: {label} ---\n" + proc.stdout + proc.stderr[-2000:] + "--------------------")
                return proc, len(StubModel.calls) - before

            def adele_has(subject):
                messages = curl("GET", f"{GRAPH}/users/{ADELE}/messages?$select=subject&$top=100", app_token)[1].get("value", [])
                return sum(1 for m in messages if m.get("subject") == subject)

            # 1. Read + draft (default prompt).
            agent, turns = run_agent("draft reply")
            check("agent exit 0", agent.returncode == 0, str(agent.returncode))
            check("agent called list_messages then create_draft",
                  "tool> list_messages" in agent.stdout and "tool> create_draft" in agent.stdout)
            check("model saw 3 turns (2 tool results)", turns == 3, str(turns))
            status, body = curl("GET", f"{GRAPH}/me/messages?$select=subject,isDraft,toRecipients&$top=50", token)
            drafts = [m for m in body.get("value", []) if m.get("subject") == f"Re: {newest}" and m.get("isDraft")]
            check(f"draft 'Re: {newest}' exists in Graph state", len(drafts) == 1, f"{status} {[m.get('subject') for m in body.get('value', [])]}")

            # 2. send_mail is approval-gated: non-interactive and no approval mode -> rejected, nothing sent.
            send_prompt = "Send Adele a short note confirming the retail launch budget."
            agent, turns = run_agent("send, non-interactive", send_prompt)
            check("send: approval requested for send_mail", "approve> send_mail(" in agent.stdout, agent.stdout[-500:])
            check("send: rejected without an interactive console",
                  "(no interactive console)" in agent.stdout and "rejected" in agent.stdout and "tool> send_mail" not in agent.stdout)
            check("send: rejected call never reached Graph (Adele has no such mail)", adele_has(SEND_SUBJECT) == 0)
            check("send: agent finished after the rejection (exit 0, 2 model turns)", agent.returncode == 0 and turns == 2, f"{agent.returncode} {turns}")

            # 3. Explicit approval -> the tool runs and the mail is delivered exactly once.
            agent, turns = run_agent("send, approved", send_prompt, approve="always")
            check("send: approved call executed", "approved" in agent.stdout and "tool> send_mail" in agent.stdout, agent.stdout[-500:])
            check("send: Adele received the mail exactly once", adele_has(SEND_SUBJECT) == 1, str(adele_has(SEND_SUBJECT)))

        if not skip_bot:
            teams_bot_stage(curl, port, tenant, password)
    finally:
        stop(proxy)
        stub.shutdown()

    log = open(f"{WORK}/devproxy.log").read()
    check("Dev Proxy log shows the plugin loaded", "GraphSimulator loaded" in log, log[-1500:])
    check("Dev Proxy log has no plugin errors", "fail:" not in log.lower() and "Failed to" not in log, log[-1500:])
    print(f"\nlog: {WORK}/devproxy.log")
    print("ALL OK" if not failures else f"{len(failures)} FAILURE(S): {failures}")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
