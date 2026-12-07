#!/usr/bin/env python3
"""Teams bot channel smoke against `graphsim serve` with a fake bot (no Dev Proxy, no .NET bot).

Checks the channel side end to end: login.botframework.com metadata + JWKS, a delivered Activity's JWT
(RS256 signature verified with openssl against the published key, iss/aud/serviceurl claims), the bot's
client-credentials token, Bot Connector replies becoming Graph chatMessages, mention handling and auth errors.
"""
import base64
import json
import os
import queue
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DOTNET = os.path.join(os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")), "dotnet")
CLI = f"{ROOT}/src/GraphSimulator.Cli/bin/Debug/net11.0/graphsim.dll"
TENANT = "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b"
MEGAN = "6e7b768e-07e2-4810-8459-485f84f8f204"
ADELE = "87d349ed-44d7-43e1-9a83-5f2406dee5bd"
BOT = "5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90"
SALES_TEAM = "b320ee12-b1cd-4cca-b648-a437be61c5cd"
PUBLIC_CLIENT = "3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c"
failures = []


def check(name, ok, detail=""):
    print(f"{'ok  ' if ok else 'FAIL'} {name}" + (f"  [{detail}]" if detail and not ok else ""))
    if not ok:
        failures.append(name)


def b64url(data):
    return base64.urlsafe_b64decode(data + "=" * (-len(data) % 4))


def jwt_parts(token):
    h, p, s = token.split(".")
    return json.loads(b64url(h)), json.loads(b64url(p)), (h + "." + p).encode(), b64url(s)


class Sim:
    def __init__(self, port):
        self.base = f"http://localhost:{port}"

    def call(self, method, url, token=None, body=None, form=None):
        target = self.base + "/" + url.split("://", 1)[1]
        data, headers = None, {}
        if form is not None:
            data = urllib.parse.urlencode(form).encode()
            headers["Content-Type"] = "application/x-www-form-urlencoded"
        elif body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        if token:
            headers["Authorization"] = f"Bearer {token}"
        req = urllib.request.Request(target, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=30) as r:
                text = r.read().decode()
                return r.status, (json.loads(text) if text.strip().startswith(("{", "[")) else text)
        except urllib.error.HTTPError as e:
            text = e.read().decode()
            try:
                return e.code, json.loads(text)
            except ValueError:
                return e.code, text


class FakeBot(BaseHTTPRequestHandler):
    inbox = queue.Queue()

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))))
        FakeBot.inbox.put((self.headers.get("Authorization", ""), body))
        self.send_response(202)
        self.end_headers()

    def log_message(self, *args):
        pass


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait_activity(kind, timeout=15):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            auth, act = FakeBot.inbox.get(timeout=0.5)
        except queue.Empty:
            continue
        if act.get("type") == kind:
            return auth, act
    return None, None


def main():
    # Fake bot on the registered endpoint (localhost:3978).
    bot_server = ThreadingHTTPServer(("127.0.0.1", 3978), FakeBot)
    threading.Thread(target=bot_server.serve_forever, daemon=True).start()
    port = free_port()
    log = open(os.path.join(os.environ.get("TMPDIR", "/tmp"), "teams-bot-smoke-serve.log"), "w")
    serve = subprocess.Popen([DOTNET, CLI, "serve", "--port", str(port), "--manifest", f"{ROOT}/packs/simulator.yaml"],
                             cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, env={**os.environ, "DOTNET_ROOT": os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))})
    try:
        for _ in range(120):
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=1):
                    break
            except OSError:
                time.sleep(0.5)
        sim = Sim(port)

        # --- channel metadata
        st, cfg = sim.call("GET", "https://login.botframework.com/v1/.well-known/openidconfiguration")
        check("openidconfiguration", st == 200 and cfg.get("issuer") == "https://api.botframework.com", cfg)
        st2, cfg2 = sim.call("GET", "https://login.botframework.com/v1/.well-known/openid-configuration")
        check("openid-configuration (Teams SDK path)", st2 == 200 and cfg2 == cfg)
        st, jwks = sim.call("GET", "https://login.botframework.com/v1/.well-known/keys")
        key = (jwks.get("keys") or [{}])[0] if isinstance(jwks, dict) else {}
        check("JWKS: endorsed for msteams, no issuer member", st == 200 and "msteams" in key.get("endorsements", []) and "issuer" not in key, key)

        # --- user + bot tokens
        st, tok = sim.call("POST", f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token", form={
            "client_id": PUBLIC_CLIENT, "grant_type": "password", "username": "megan@contoso.com", "password": seed_password("megan@contoso.com"),
            "scope": "https://graph.microsoft.com/Chat.ReadWrite https://graph.microsoft.com/ChannelMessage.Send https://graph.microsoft.com/Team.ReadBasic.All https://graph.microsoft.com/Channel.ReadBasic.All https://graph.microsoft.com/ChannelMessage.Read.All https://graph.microsoft.com/TeamsAppInstallation.ReadWriteForUser https://graph.microsoft.com/TeamsAppInstallation.ReadWriteForChat"})
        megan = tok.get("access_token") if st == 200 else None
        check("Megan ROPC token", megan is not None, tok)
        st, tok = sim.call("POST", f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token", form={
            "client_id": BOT, "client_secret": "sim-echo-bot-secret", "grant_type": "client_credentials", "scope": "https://api.botframework.com/.default"})
        bot_token = tok.get("access_token") if st == 200 else None
        claims = jwt_parts(bot_token)[1] if bot_token else {}
        check("bot client_credentials token: aud api.botframework.com, appid = bot", claims.get("aud") == "https://api.botframework.com" and claims.get("appid") == BOT, claims)
        st, tok = sim.call("POST", "https://login.microsoftonline.com/botframework.com/oauth2/v2.0/token", form={
            "client_id": BOT, "client_secret": "sim-echo-bot-secret", "grant_type": "client_credentials", "scope": "https://api.botframework.com/.default"})
        check("multi-tenant authority botframework.com accepted", st == 200, tok)

        # --- seeded state: Megan's chat with the bot, the group chat
        st, chats = sim.call("GET", "https://graph.microsoft.com/v1.0/me/chats", megan)
        values = chats.get("value", []) if isinstance(chats, dict) else []
        bot_chat = next((c for c in values if c["id"] == f"19:{MEGAN}_{BOT}@unq.gbl.spaces"), None)
        launch = next((c for c in values if c.get("topic") == "Launch prep"), None)
        check("Megan's 1:1 chat with Echo Bot exists (personal install)", bot_chat is not None, [c["id"] for c in values])
        check("group chat 'Launch prep' exists", launch is not None)
        st, apps = sim.call("GET", "https://graph.microsoft.com/v1.0/me/teamwork/installedApps", megan)
        check("GET /me/teamwork/installedApps lists Echo Bot", st == 200 and any(a.get("teamsApp", {}).get("displayName") == "Echo Bot" for a in apps.get("value", [])), apps)
        install_id = apps["value"][0]["id"] if st == 200 and apps.get("value") else ""
        st, chat = sim.call("GET", f"https://graph.microsoft.com/v1.0/me/teamwork/installedApps/{install_id}/chat", megan)
        check("GET .../installedApps/{id}/chat → the bot chat", st == 200 and isinstance(chat, dict) and chat.get("id") == (bot_chat or {}).get("id"), chat)

        # --- B2: personal message → activity → bot replies through the connector
        enc = lambda s: urllib.parse.quote(s, safe="")
        st, msg = sim.call("POST", f"https://graph.microsoft.com/v1.0/chats/{enc(bot_chat['id'])}/messages", megan, {"body": {"content": "hello"}})
        check("Megan posts 'hello' to the bot chat", st == 201, msg)
        auth, act = wait_activity("message")
        check("bot received a message activity", act is not None)
        if act:
            header, payload, signed, signature = jwt_parts(auth.split(" ", 1)[1])
            check("activity token: iss/aud/serviceurl", payload.get("iss") == "https://api.botframework.com" and payload.get("aud") == BOT
                  and payload.get("serviceurl") == act["serviceUrl"] and "ver" not in payload and "appid" not in payload, payload)
            check("activity token signature verifies with the published JWKS key (openssl)", verify_rs256(key, signed, signature))
            check("activity: id = Graph message id, personal a: conversation, from 29:/aadObjectId, recipient 28:bot",
                  act["id"] == msg["id"] and act["conversation"]["conversationType"] == "personal" and act["conversation"]["id"].startswith("a:")
                  and act["from"]["aadObjectId"] == MEGAN and act["from"]["id"].startswith("29:") and act["recipient"]["id"] == f"28:{BOT}"
                  and act["text"] == "hello" and act["channelId"] == "msteams", act)
            conn = act["serviceUrl"] + "v3/conversations/" + enc(act["conversation"]["id"]) + "/activities/" + act["id"]
            reply = {"type": "message", "text": "echo: hello", "replyToId": act["id"], "from": act["recipient"], "recipient": act["from"], "conversation": act["conversation"]}
            st, rr = sim.call("POST", conn, None, reply)
            check("connector without token → 401 ErrorResponse", st == 401 and isinstance(rr, dict) and rr.get("error", {}).get("code") == "Unauthorized", rr)
            st, rr = sim.call("POST", conn, bot_token, reply)
            check("connector replyToActivity → 201 {id}", st == 201 and isinstance(rr, dict) and rr.get("id"), rr)
            st, msgs = sim.call("GET", f"https://graph.microsoft.com/v1.0/chats/{enc(bot_chat['id'])}/messages", megan)
            top = next((m for m in msgs.get("value", []) if m.get("id") == rr.get("id")), {})
            check("Graph shows the reply from the bot (from.application, bot)", top.get("from", {}).get("application", {}).get("id") == BOT
                  and top["from"]["application"].get("applicationIdentityType") == "bot" and "echo: hello" in top.get("body", {}).get("content", ""), top)
            check("bot's own reply is not delivered back (loop guard)", wait_activity("message", timeout=2)[1] is None)
            # update + delete own message
            st, up = sim.call("PUT", act["serviceUrl"] + "v3/conversations/" + enc(act["conversation"]["id"]) + "/activities/" + rr["id"], bot_token, {"type": "message", "text": "edited"})
            check("connector updateActivity → 200 {id}", st == 200 and up.get("id") == rr["id"], up)
            st, dl = sim.call("DELETE", act["serviceUrl"] + "v3/conversations/" + enc(act["conversation"]["id"]) + "/activities/" + rr["id"], bot_token)
            check("connector deleteActivity → 200 (not 204)", st == 200, dl)
            st, gone = sim.call("GET", f"https://graph.microsoft.com/v1.0/chats/{enc(bot_chat['id'])}/messages/{rr['id']}", megan)
            check("Graph shows deletedDateTime", st == 200 and gone.get("deletedDateTime"), gone)
            st, members = sim.call("GET", act["serviceUrl"] + "v3/conversations/" + enc(act["conversation"]["id"]) + "/members", bot_token)
            check("connector members: Megan as 29: with aadObjectId", st == 200 and any(m.get("aadObjectId") == MEGAN and m["id"].startswith("29:") for m in members), members)

        # --- B4/B5: group chat, mention vs no mention
        st, msg = sim.call("POST", f"https://graph.microsoft.com/v1.0/chats/{enc(launch['id'])}/messages", megan, {"body": {"content": "no mention here"}})
        check("group chat without mention: no delivery", st == 201 and wait_activity("message", timeout=3)[1] is None)
        st, msg = sim.call("POST", f"https://graph.microsoft.com/v1.0/chats/{enc(launch['id'])}/messages", megan, {
            "body": {"contentType": "html", "content": "<at id=\"0\">Echo Bot</at> ping"},
            "mentions": [{"id": 0, "mentionText": "Echo Bot", "mentioned": {"application": {"id": BOT, "displayName": "Echo Bot", "applicationIdentityType": "bot"}}}]})
        auth, act = wait_activity("message")
        check("group chat @mention delivered: groupChat conversation, <at> text + mention entity",
              act is not None and act["conversation"]["conversationType"] == "groupChat" and act["text"] == "<at>Echo Bot</at> ping"
              and any(e.get("type") == "mention" and e["mentioned"]["id"] == f"28:{BOT}" and e["text"] == "<at>Echo Bot</at>" for e in act.get("entities", [])), act)

        # --- Adele (persona agent) answers @mentions in her group chats
        st, msg = sim.call("POST", f"https://graph.microsoft.com/v1.0/chats/{enc(launch['id'])}/messages", megan, {
            "body": {"contentType": "html", "content": "<at id=\"0\">Adele Vance</at> can you check the store list?"},
            "mentions": [{"id": 0, "mentionText": "Adele Vance", "mentioned": {"user": {"id": ADELE, "displayName": "Adele Vance", "userIdentityType": "aadUser"}}}]})
        found = None
        for _ in range(20):
            st, msgs = sim.call("GET", f"https://graph.microsoft.com/v1.0/chats/{enc(launch['id'])}/messages", megan)
            found = next((m for m in msgs.get("value", []) if (m.get("from") or {}).get("user", {}).get("id") == ADELE and "store list" in m.get("body", {}).get("content", "")), None)
            if found:
                break
            time.sleep(0.5)
        check("Adele (agent) replies to her @mention in the group chat", found is not None)

        # --- B6: channel post with mention → reply in the thread
        st, channels = sim.call("GET", f"https://graph.microsoft.com/v1.0/teams/{SALES_TEAM}/channels", megan)
        q4 = next(c for c in channels["value"] if c["displayName"] == "Q4 Planning")
        st, post = sim.call("POST", f"https://graph.microsoft.com/v1.0/teams/{SALES_TEAM}/channels/{enc(q4['id'])}/messages", megan, {
            "body": {"contentType": "html", "content": "<at id=\"0\">Echo Bot</at> status?"},
            "mentions": [{"id": 0, "mentionText": "Echo Bot", "mentioned": {"application": {"id": BOT, "displayName": "Echo Bot", "applicationIdentityType": "bot"}}}]})
        check("Megan posts in Q4 Planning", st == 201, post)
        auth, act = wait_activity("message")
        ok = act is not None and act["conversation"]["conversationType"] == "channel" and act["conversation"]["id"] == f"{q4['id']};messageid={post['id']}" \
            and act["channelData"]["team"]["aadGroupId"] == SALES_TEAM
        check("channel activity: 19:..;messageid=root, channelData.team", ok, act)
        if act:
            st, rr = sim.call("POST", act["serviceUrl"] + "v3/conversations/" + enc(act["conversation"]["id"]) + "/activities/" + act["id"], bot_token,
                              {"type": "message", "text": "echo: status?"})
            st2, replies = sim.call("GET", f"https://graph.microsoft.com/v1.0/teams/{SALES_TEAM}/channels/{enc(q4['id'])}/messages/{post['id']}/replies", megan)
            check("bot's channel reply lands in the thread (replies), not as a root post",
                  st == 201 and any(r.get("id") == rr.get("id") for r in replies.get("value", [])), [st, rr, replies])
            st, team = sim.call("GET", act["serviceUrl"] + "v3/teams/" + enc(act["channelData"]["team"]["id"]), bot_token)
            check("connector fetchTeamDetails", st == 200 and team.get("aadGroupId") == SALES_TEAM, team)

        # --- B1: fresh install (Adele, personal) → conversationUpdate + installationUpdate
        st, tok = sim.call("POST", f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token", form={
            "client_id": PUBLIC_CLIENT, "grant_type": "password", "username": "adele@contoso.com", "password": seed_password("adele@contoso.com"),
            "scope": "https://graph.microsoft.com/TeamsAppInstallation.ReadWriteSelfForUser https://graph.microsoft.com/Chat.ReadWrite"})
        adele = tok.get("access_token")
        st, inst = sim.call("POST", "https://graph.microsoft.com/v1.0/me/teamwork/installedApps", adele,
                            {"teamsApp@odata.bind": "https://graph.microsoft.com/v1.0/appCatalogs/teamsApps/0d8c6b1e-3f2a-4b5c-9d7e-8f1a2b3c4d5e"})
        check("Adele installs Echo Bot (personal)", st == 201, inst)
        auth, cu = wait_activity("conversationUpdate")
        check("conversationUpdate with membersAdded [bot, Adele]", cu is not None and [m["id"] for m in cu["membersAdded"]][0] == f"28:{BOT}"
              and any(m.get("aadObjectId") == ADELE for m in cu["membersAdded"]), cu)
        auth, iu = wait_activity("installationUpdate")
        check("installationUpdate action add", iu is not None and iu.get("action") == "add", iu)
        st, again = sim.call("POST", "https://graph.microsoft.com/v1.0/me/teamwork/installedApps", adele,
                             {"teamsApp@odata.bind": "https://graph.microsoft.com/v1.0/appCatalogs/teamsApps/0d8c6b1e-3f2a-4b5c-9d7e-8f1a2b3c4d5e"})
        check("second install → 409", st == 409, again)
        st, hidden = sim.call("POST", "https://graph.microsoft.com/v1.0/chats", adele,
                              {"chatType": "oneOnOne", "_botAppId": BOT, "members": [{"@odata.type": "#microsoft.graph.aadUserConversationMember", "roles": ["owner"], "user@odata.bind": f"https://graph.microsoft.com/v1.0/users('{ADELE}')"}]})
        check("clients cannot set hidden state (_botAppId) → 1:1 with one member rejected", st == 400, hidden)
    finally:
        serve.terminate()
        try:
            serve.wait(timeout=15)
        except subprocess.TimeoutExpired:
            serve.kill()
        bot_server.shutdown()
    print("ALL OK" if not failures else f"{len(failures)} FAILURE(S): {failures}")
    return 0 if not failures else 1


def seed_password(upn):
    # Every seeded persona shares the synthetic seed password (packs/seed.yaml passwordProfile).
    import re
    m = re.search(r"'passwordProfile', object\('password', '([^']+)'", open(f"{ROOT}/packs/seed.yaml").read())
    return m.group(1) if m else ""


def verify_rs256(jwk, signed, signature):
    from_cert = jwk.get("x5c", [None])[0]
    if not from_cert:
        return False
    with tempfile.TemporaryDirectory() as d:
        pem = "-----BEGIN CERTIFICATE-----\n" + "\n".join(from_cert[i:i + 64] for i in range(0, len(from_cert), 64)) + "\n-----END CERTIFICATE-----\n"
        open(f"{d}/c.pem", "w").write(pem)
        subprocess.run(["openssl", "x509", "-in", f"{d}/c.pem", "-pubkey", "-noout", "-out", f"{d}/k.pem"], check=True)
        open(f"{d}/data", "wb").write(signed)
        open(f"{d}/sig", "wb").write(signature)
        r = subprocess.run(["openssl", "dgst", "-sha256", "-verify", f"{d}/k.pem", "-signature", f"{d}/sig", f"{d}/data"], capture_output=True, text=True)
        return r.returncode == 0 and "Verified OK" in r.stdout


if __name__ == "__main__":
    sys.exit(main())
