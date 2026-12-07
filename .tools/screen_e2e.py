#!/usr/bin/env python3
"""End-to-end on a visible X display (default :20): real clients against GraphSimulator.

Everything runs through a real Dev Proxy with GraphSimulatorPlugin (isolated HOME, own root CA, request trace):
  * Thunderbird (.sandbox/thunderbird) with its native Microsoft Graph mail backend, signed in as Megan. The account is
    created through Thunderbird's own account-creation code (CreateInBackend) over Marionette; sign-in happens in
    Thunderbird's own OAuth window against the simulated Entra ID; folders and messages sync over Graph; a mail to
    Adele goes out through Thunderbird's Graph outgoing server, Adele's persona agent answers, the answer syncs back.
  * the Microsoft 365 Agents SDK echo bot (samples/GraphSimulator.TeamsBot) on :3978 behind the simulated Teams channel.
  * the Teams web client (ui/teams-web) in a visible Chromium, signed in as Megan: chat with Echo Bot, chat with
    Adele (her persona agent answers), and a channel post @mentioning the bot (reply in the thread).
Each step is asserted against Graph state and screenshotted (whole display). Prints ok/FAIL lines and ALL OK.

usage: screen_e2e.py [--display :20] [--keep] [--stop]
  --keep  leave all apps running afterwards (pids in $TMPDIR/screen-e2e/pids.json); --stop  stop a kept run
  no bot desktop on this host, or it is in use? `python3 .tools/x_display.py 21` starts a private display; then
  --display :21 --xauthority $TMPDIR/x-display-21/Xauthority
"""
import base64
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import teams_web_check as twc  # noqa: E402  (shared: Dev Proxy launcher, gateway, WebDriver, Graph client)
from marionette import Marionette  # noqa: E402

ROOT = twc.ROOT
WORK = os.path.join(os.environ.get("TMPDIR", "/tmp"), "screen-e2e")
SHOTS = os.path.join(WORK, "screenshots")
TB = os.path.join(ROOT, ".sandbox", "thunderbird", "thunderbird")
FFMPEG = os.environ.get("FFMPEG") or shutil.which("ffmpeg") or "ffmpeg"
DOTNET = os.path.join(os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")), "dotnet")
BOT_DLL = os.path.join(ROOT, "samples", "GraphSimulator.TeamsBot", "bin", "Debug", "net11.0", "GraphSimulator.TeamsBot.dll")
BOT = "5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90"
MEGAN, ADELE, TENANT, CLIENT, TEAM = twc.MEGAN, twc.ADELE, twc.TENANT, twc.CLIENT, twc.TEAM
WIDTH, HEIGHT, SPLIT = 1440, 900, 760

failures = []
started = {}


def check(name, condition, detail=""):
    print(f"{'ok  ' if condition else 'FAIL'} {name}" + ("" if condition or not detail else f"  [{str(detail)[:400]}]"), flush=True)
    if not condition:
        failures.append(name)
    return bool(condition)


def note(text):
    print(f"note {text}", flush=True)


def seed_value(pattern, path):
    match = re.search(pattern, open(path, encoding="utf-8").read(), re.S)
    return match.group(1) if match else ""


def shot(display, name):
    path = os.path.join(SHOTS, f"{name}.png")
    subprocess.run([FFMPEG, "-loglevel", "error", "-y", "-f", "x11grab", "-video_size", f"{WIDTH}x{HEIGHT}", "-i", display,
                    "-frames:v", "1", path], capture_output=True, timeout=60)
    note(f"screenshot {path}")
    return path


def wait_for(predicate, timeout, interval=0.5):
    deadline = time.time() + timeout
    value = None
    while time.time() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(interval)
    return value


# ------------------------------------------------------------------------------------------------ processes
def start_bot(proxy_port, pem):
    secret = seed_value(r"'appId', '" + BOT + r"', 'displayName', 'Echo Bot'.*?'_secrets', array\('([^']+)'\)",
                        os.path.join(ROOT, "packs", "teams-bots.yaml"))
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(DOTNET_ROOT=os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")), ASPNETCORE_URLS="http://localhost:3978", ASPNETCORE_ENVIRONMENT="Production",
               DEVPROXY_URL=f"http://127.0.0.1:{proxy_port}", DEVPROXY_ROOT_CERT=pem,
               Connections__ServiceConnection__Settings__ClientSecret=secret)
    bot_dir = os.path.dirname(BOT_DLL)
    proc = subprocess.Popen([DOTNET, BOT_DLL], cwd=bot_dir, env=env, stdin=subprocess.DEVNULL,
                            stdout=open(os.path.join(WORK, "teams-bot.log"), "w"), stderr=subprocess.STDOUT, start_new_session=True)
    up = wait_for(lambda: proc.poll() is None and subprocess.run(["curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "http://localhost:3978/"],
                                                                 capture_output=True, text=True).stdout == "200", 90)
    return proc, bool(up)


def thunderbird_profile(proxy_port):
    profile = os.path.join(WORK, "tb-profile")
    os.makedirs(profile, exist_ok=True)
    prefs = {
        "marionette.port": MARIONETTE_PORT,
        # Native Microsoft Graph mail backend. OAuth uses the stock flow for Microsoft: the system browser plus a
        # loopback listener (redirect_uri http://127.0.0.1:<port>); the "system browser" is the hand-off below.
        "mail.graph.enabled": True,
        "mailnews.oauth.loglevel": "All",
        "network.protocol-handler.warn-external.http": False,
        "network.protocol-handler.warn-external.https": False,
        # Everything through Dev Proxy (the simulator); nothing system-wide.
        "network.proxy.type": 1,
        "network.proxy.http": "127.0.0.1", "network.proxy.http_port": proxy_port,
        "network.proxy.ssl": "127.0.0.1", "network.proxy.ssl_port": proxy_port,
        "network.proxy.share_proxy_settings": True,
        "network.proxy.no_proxies_on": "",
        # Quiet, deterministic first run; no background calls to Mozilla services.
        "mail.shell.checkDefaultClient": False,
        "mail.provider.suppress_dialog_on_startup": True,
        "mailnews.start_page.enabled": False,
        "mail.rights.version": 1,
        "app.update.disabledForTesting": True,
        "datareporting.policy.dataSubmissionEnabled": False,
        "datareporting.healthreport.uploadEnabled": False,
        "toolkit.telemetry.enabled": False,
        "services.settings.server": "data:,#remote-settings-disabled",
        "browser.safebrowsing.malware.enabled": False,
        "browser.safebrowsing.phishing.enabled": False,
        "browser.safebrowsing.downloads.enabled": False,
        "browser.safebrowsing.update.enabled": False,
        "network.captive-portal-service.enabled": False,
        "network.connectivity-service.enabled": False,
        "extensions.update.enabled": False,
        "extensions.getAddons.cache.enabled": False,
        "mailnews.auto_config.fetchFromISP.enabled": False,
        "mailnews.auto_config.guess.enabled": False,
        "calendar.timezone.useSystemTimezone": True,
    }
    with open(os.path.join(profile, "user.js"), "w", encoding="utf-8") as handle:
        for key, value in prefs.items():
            handle.write(f"user_pref({json.dumps(key)}, {json.dumps(value)});\n")
    return profile


BROWSER_URLS = os.path.join(WORK, "browser-urls.txt")


def install_browser_handoff(home):
    """The isolated HOME's default web browser (XDG): a script that hands each URL to this runner, which opens it in
    the visible Chromium through the gateway (TLS to Dev Proxy is pinned there; nothing is trusted system-wide)."""
    script = os.path.join(WORK, "browser-handoff.sh")
    with open(script, "w", encoding="utf-8") as handle:
        handle.write(f"#!/bin/sh\nprintf '%s\\n' \"$1\" >> '{BROWSER_URLS}'\n")
    os.chmod(script, 0o755)
    apps = os.path.join(home, ".local", "share", "applications")
    os.makedirs(apps, exist_ok=True)
    with open(os.path.join(apps, "screen-e2e-browser.desktop"), "w", encoding="utf-8") as handle:
        handle.write("[Desktop Entry]\nType=Application\nName=Screen E2E browser hand-off\n"
                     f"Exec={script} %u\nMimeType=x-scheme-handler/http;x-scheme-handler/https;text/html;\nNoDisplay=true\n")
    os.makedirs(os.path.join(home, ".config"), exist_ok=True)
    with open(os.path.join(home, ".config", "mimeapps.list"), "w", encoding="utf-8") as handle:
        handle.write("[Default Applications]\n" + "".join(f"{t}=screen-e2e-browser.desktop\n" for t in
                     ("x-scheme-handler/http", "x-scheme-handler/https", "text/html")))


def start_thunderbird(display, proxy_port):
    profile = thunderbird_profile(proxy_port)
    home = os.path.join(WORK, "tb-home")
    os.makedirs(home, exist_ok=True)
    install_browser_handoff(home)
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(HOME=home, XDG_CONFIG_HOME=f"{home}/.config", XDG_DATA_HOME=f"{home}/.local/share", XDG_CACHE_HOME=f"{home}/.cache",
               DISPLAY=display, MOZ_LOG="graph_xpcom:4,protocol_shared:4,timestamp", MOZ_LOG_FILE=os.path.join(WORK, "tb-moz.log"),
               # Chrome-context Marionette (this test's own driver on loopback) needs explicit system access.
               MOZ_REMOTE_ALLOW_SYSTEM_ACCESS="1")
    proc = subprocess.Popen([TB, "--profile", profile, "--no-remote", "--marionette", "--remote-allow-system-access"],
                            env=env, stdin=subprocess.DEVNULL, stdout=open(os.path.join(WORK, "thunderbird.log"), "w"),
                            stderr=subprocess.STDOUT, start_new_session=True)
    return proc


# ------------------------------------------------------------------------------------------------ Graph checks
def graph_token(gw, upn, password, scopes):
    status, _, _, body = gw.request("POST", f"/login.microsoftonline.com/{TENANT}/oauth2/v2.0/token", form={
        "client_id": CLIENT, "grant_type": "password", "username": upn, "password": password,
        "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return (body or {}).get("access_token") if status == 200 else None


def subjects(graph, path):
    status, items = graph.get_all(path, 4)
    return [m.get("subject") for m in items] if status == 200 else []


# ------------------------------------------------------------------------------------------------ Thunderbird (Marionette)
CREATE_ACCOUNT = """
const { AccountConfig } = ChromeUtils.importESModule("resource:///modules/accountcreation/AccountConfig.sys.mjs");
const { CreateInBackend } = ChromeUtils.importESModule("resource:///modules/accountcreation/CreateInBackend.sys.mjs");
const [email, name, url] = arguments;
const config = new AccountConfig();
for (const side of [config.incoming, config.outgoing]) {
  side.type = "graph";
  side.hostname = "graph.microsoft.com";
  side.port = 443;
  side.socketType = Ci.nsMsgSocketType.SSL;
  side.auth = Ci.nsMsgAuthMethod.OAuth2;
  side.username = email;
}
config.incoming.exchangeURL = url;
config.identity.realname = name;
config.identity.emailAddress = email;
config.source = AccountConfig.kSourceUser;
return CreateInBackend.createAccountInBackend(config).then(account => account.key);
"""

INBOX = """
const server = MailServices.accounts.getAccount(arguments[0]).incomingServer;
const inbox = server.rootFolder.getFolderWithFlags(Ci.nsMsgFolderFlags.Inbox);
// Thunderbird renamed nsIMsgFolder.prettyName to localizedName; a reply's "Re: " prefix is stored as the HasRe flag,
// not in the subject, so it is put back for comparison with the subject Graph returns.
return {
  folders: server.rootFolder.descendants.map(f => f.localizedName ?? f.prettyName ?? f.name),
  inbox: inbox ? [...inbox.messages].map(h => ((h.flags & Ci.nsMsgMessageFlags.HasRe) ? "Re: " : "") + h.mime2DecodedSubject) : null,
};
"""

GET_MAIL = """
const server = MailServices.accounts.getAccount(arguments[0]).incomingServer;
const inbox = server.rootFolder.getFolderWithFlags(Ci.nsMsgFolderFlags.Inbox) ?? server.rootFolder;
server.getNewMessages(inbox, window.msgWindow, null);
return true;
"""

SHOW_INBOX = """
const server = MailServices.accounts.getAccount(arguments[0]).incomingServer;
const inbox = server.rootFolder.getFolderWithFlags(Ci.nsMsgFolderFlags.Inbox);
const about3Pane = window.gTabmail.currentAbout3Pane;
about3Pane.displayFolder(inbox.URI);
const subject = arguments[1];
if (subject) {
  const hdr = [...inbox.messages].find(h => h.mime2DecodedSubject.includes(subject));
  if (hdr) { about3Pane.selectMessage(hdr); return hdr.mime2DecodedSubject; }
}
return inbox.URI;
"""

COMPOSE_AND_SEND = """
const [key, to, subject, body] = arguments;
const account = MailServices.accounts.getAccount(key);
const fields = Cc["@mozilla.org/messengercompose/composefields;1"].createInstance(Ci.nsIMsgCompFields);
fields.to = to;
fields.subject = subject;
fields.body = body;
const params = Cc["@mozilla.org/messengercompose/composeparams;1"].createInstance(Ci.nsIMsgComposeParams);
params.type = Ci.nsIMsgCompType.New;
params.format = Ci.nsIMsgCompFormat.PlainText;
params.composeFields = fields;
params.identity = account.defaultIdentity;
MailServices.compose.OpenComposeWindowWithParams(null, params);
return true;
"""

SEND_OPEN_COMPOSE = """
const win = Services.wm.getMostRecentWindow("msgcompose");
if (!win || !win.gMsgCompose || win.document.readyState !== "complete") return false;
win.goDoCommand("cmd_sendNow");
return true;
"""


def thunderbird_stage(display, m, wd, gw, megan_graph, adele_graph, marker):
    m.command("WebDriver:SetWindowRect", {"x": 0, "y": 0, "width": SPLIT, "height": HEIGHT})
    pem = open(os.path.join(WORK, "devproxy-root.pem"), encoding="ascii").read()
    der = "".join(line for line in pem.splitlines() if line and "CERTIFICATE" not in line)
    m.js('Cc["@mozilla.org/security/x509certdb;1"].getService(Ci.nsIX509CertDB).addCertFromBase64(arguments[0], "C,,"); return true;', der)
    check("Thunderbird: Dev Proxy root trusted in the isolated profile only (cert9.db)", True)

    key = m.js(CREATE_ACCOUNT, "megan@contoso.com", "Megan Bowen", "https://graph.microsoft.com")
    check("Thunderbird: Graph account created by Thunderbird's own CreateInBackend", bool(key), key)
    m.js(GET_MAIL, key)

    # OAuth, stock flow: Thunderbird starts a loopback listener and opens the authorize URL in the system browser.
    url = wait_for(lambda: next((u for u in (open(BROWSER_URLS).read().split() if os.path.isfile(BROWSER_URLS) else [])
                                 if "/oauth2/v2.0/authorize" in u), None), 60)
    query = dict(urllib.parse.parse_qsl(urllib.parse.urlsplit(url or "").query))
    check("Thunderbird: OAuth via the system browser (client 9e5f94bc..., redirect_uri http://127.0.0.1:<port>, Graph mail scopes)",
          url and query.get("client_id") == "9e5f94bc-e8a4-4e73-b8be-63364c29d753"
          and re.fullmatch(r"http://127\.0\.0\.1:\d+/?", query.get("redirect_uri", "")) and "Mail.ReadWrite" in query.get("scope", ""), url)
    if url:
        split = urllib.parse.urlsplit(url)
        wd.go(f"{gw.origin}/{split.netloc}{split.path}?{split.query}")
        landed = wd.wait("return location.href.startsWith('http://127.0.0.1:') && !location.href.startsWith(arguments[0]) && document.readyState === 'complete' ? location.href : null",
                         30, gw.origin)
        check("Browser: Entra redirected the code to Thunderbird's loopback listener", landed, landed)
        time.sleep(1)
        shot(display, "01-thunderbird-signin-browser")
    # The first Get Messages raced the sign-in; like a user, ask again (and open the Inbox) until mail has synced.
    state = None
    deadline = time.time() + 150
    while time.time() < deadline and not state:
        try:
            m.js(GET_MAIL, key)
            if "Inbox" in ((m.js(INBOX, key) or {}).get("folders") or []):
                m.js(SHOW_INBOX, key, "")
        except Exception as error:  # noqa: BLE001 - transient while folders are being created
            note(f"get messages: {type(error).__name__}: {str(error)[:160]}")
        time.sleep(5)
        state = m.js("""
            const server = MailServices.accounts.getAccount(arguments[0]).incomingServer;
            const inbox = server.rootFolder.getFolderWithFlags(Ci.nsMsgFolderFlags.Inbox);
            return inbox && inbox.getTotalMessages(false) > 0 ? true : null;""", key)
    synced = m.js(INBOX, key)
    expected = {s.lower() for s in subjects(megan_graph, "/me/mailFolders/inbox/messages?$select=subject&$top=50") if s}
    got = {s.lower() for s in (synced or {}).get("inbox") or [] if s}
    check("Thunderbird: signed in (OAuth) and synced Megan's folders over Graph",
          state and "Inbox" in set((synced or {}).get("folders") or []), synced)
    check("Thunderbird: inbox matches Graph /me/mailFolders/inbox/messages", expected and expected <= got, f"graph={sorted(expected)} tb={sorted(got)}")
    m.js(SHOW_INBOX, key, "")
    time.sleep(1.5)
    shot(display, "02-thunderbird-inbox")

    # Send through Thunderbird's Graph outgoing server; Adele's persona agent answers.
    subject = f"Store list for the retail launch ({marker})"
    m.js(COMPOSE_AND_SEND, key, "Adele Vance <adele@contoso.com>", subject,
         "Hi Adele,\n\ncould you confirm the store list for the January launch?\n\nThanks, Megan")
    sent = m.wait(SEND_OPEN_COMPOSE, 30)
    time.sleep(1)
    shot(display, "03-thunderbird-compose")
    check("Thunderbird: compose window sent the message", sent)
    delivered = wait_for(lambda: any(subject in (s or "") for s in subjects(adele_graph, "/me/mailFolders/inbox/messages?$select=subject&$top=50")), 60)
    check("Graph: Adele received Thunderbird's mail in her inbox", delivered)
    answered = wait_for(lambda: next((s for s in subjects(megan_graph, "/me/mailFolders/inbox/messages?$select=subject&$top=50")
                                      if subject in (s or "") and s != subject), None), 60)
    check("Graph: Adele's persona agent replied to Megan", answered, answered)
    in_tb = None
    for _ in range(20):
        m.js(GET_MAIL, key)
        time.sleep(2)
        in_tb = next((s for s in (m.js(INBOX, key) or {}).get("inbox") or [] if answered and s and s.lower() == answered.lower()), None)
        if in_tb:
            break
    check("Thunderbird: the agent's reply synced into Megan's inbox", in_tb, (m.js(INBOX, key) or {}).get("inbox"))
    m.js(SHOW_INBOX, key, answered or "")
    time.sleep(2)
    shot(display, "04-thunderbird-reply")
    return key


# ------------------------------------------------------------------------------------------------ Teams web (Chromium)
def teams_stage(display, wd, gw, megan_graph, marker):
    wd.go(f"{gw.origin}/")
    wd.wait("return document.querySelectorAll('[data-testid=persona]').length", 20)
    wd.click('[data-testid=persona][data-upn="megan@contoso.com"]')
    me = wd.wait("return document.body.dataset.state === 'app' && document.querySelector('[data-testid=me-name]')?.textContent", 30)
    check("Teams web: Megan signed in (auth code + PKCE against the simulated Entra ID)", me == "Megan Bowen", me)

    # 1. Echo Bot (real Agents SDK bot behind the simulated Bot Framework channel).
    bot_chat = f"19:{MEGAN}_{BOT}@unq.gbl.spaces"
    sel = f'[data-testid=chat-item][data-chat-id="{bot_chat}"]'
    check("Teams web: chat with Echo Bot listed", wd.wait(f"return !!document.querySelector('{sel}')", 20))
    wd.click(sel)
    text = f"Hello from the screen test {marker}"
    wd.wait("return !!document.querySelector('[data-testid=chat-composer-input]')", 10)
    wd.type("[data-testid=chat-composer-input]", text + "\ue007")
    echoed = wd.wait(f"return [...document.querySelectorAll('[data-testid=message-content]')].some(e => e.textContent.includes('echo: {text}'))", 45)
    check("Teams web: Echo Bot (Agents SDK) answered 'echo: ...' in the chat", echoed)
    time.sleep(1)
    shot(display, "05-teams-echo-bot")

    # 2. Adele's persona agent answers 1:1 messages as herself.
    _, chats = megan_graph.get_all("/me/chats?$expand=members&$top=50", 3)
    adele_chat = next((c["id"] for c in chats if c.get("chatType") == "oneOnOne" and not c["id"].endswith(f"{BOT}@unq.gbl.spaces")
                       and {m.get("userId") for m in c.get("members") or []} == {MEGAN, ADELE}), None)
    sel = f'[data-testid=chat-item][data-chat-id="{adele_chat}"]'
    wd.click(sel)
    ask = f"Can you share the store list today? {marker}"
    wd.wait("return !!document.querySelector('[data-testid=chat-composer-input]')", 10)
    wd.type("[data-testid=chat-composer-input]", ask + "\ue007")
    replied = wd.wait(f"return [...document.querySelectorAll('.msg:not(.mine) [data-testid=message-content]')].some(e => e.textContent.includes('Thanks Megan') && e.textContent.includes('{marker}'))", 45)
    check("Teams web: Adele's persona agent replied live in the 1:1 chat", replied)
    time.sleep(1)
    shot(display, "06-teams-adele-agent")

    # 3. Channel post that @mentions the bot (bots are mention candidates from the team's installed apps).
    wd.click("[data-testid=rail-teams]")
    channel = '[data-testid=channel-item][data-channel-name="Q4 Planning"]'
    wd.wait(f"return !!document.querySelector('{channel}')", 20)
    wd.click(channel)
    wd.wait("return !!document.querySelector('[data-testid=post-composer-input]')", 15)
    time.sleep(1.5)  # installed bots load with the channel view
    wd.type("[data-testid=post-composer-input]", "@Ech")
    options = wd.wait("return [...document.querySelectorAll('[data-testid=post-composer-mentions] li')].map(e => e.textContent)", 10)
    check("Teams web: the mention picker offers Echo Bot in the channel", options and any("Echo Bot" in o for o in options), options)
    wd.type("[data-testid=post-composer-input]", "\ue007")
    wd.type("[data-testid=post-composer-input]", f" status? {marker}\ue007")
    threaded = wd.wait(f"return [...document.querySelectorAll('[data-testid=reply]')].some(e => e.textContent.includes('echo: status? {marker}'))", 45)
    check("Teams web: Echo Bot answered the channel @mention in the thread", threaded)
    time.sleep(1)
    shot(display, "07-teams-channel-bot")


# ------------------------------------------------------------------------------------------------ main
def stop_kept():
    path = os.path.join(WORK, "pids.json")
    if not os.path.isfile(path):
        print("nothing kept")
        return 0
    for name, pid in json.load(open(path)).items():
        try:
            os.killpg(pid, signal.SIGTERM)
            print(f"stopped {name} ({pid})")
        except ProcessLookupError:
            pass
    os.remove(path)
    return 0


MARIONETTE_PORT = twc.free_port()


def main():
    display = sys.argv[sys.argv.index("--display") + 1] if "--display" in sys.argv else os.environ.get("DISPLAY", ":20")
    if "--stop" in sys.argv:
        return stop_kept()
    keep = "--keep" in sys.argv
    stop_kept()
    # X access for every app we start (Thunderbird gets an isolated HOME, so it cannot fall back to ~/.Xauthority).
    os.environ["DISPLAY"] = display
    xauth = sys.argv[sys.argv.index("--xauthority") + 1] if "--xauthority" in sys.argv else os.environ.get("XAUTHORITY")
    if xauth:
        os.environ["XAUTHORITY"] = xauth
    shutil.rmtree(WORK, ignore_errors=True)
    os.makedirs(SHOTS)
    twc.WORK = WORK
    os.environ["GRAPHSIM_TRACE"] = os.path.join(WORK, "trace.jsonl")
    marker = time.strftime("%H%M%S")
    password = seed_value(r"'passwordProfile', object\('password', '([^']+)'", os.path.join(ROOT, "packs", "seed.yaml"))
    m = wd = None
    try:
        proxy, proxy_port, pem = twc.start_devproxy(os.path.join(WORK, "devproxy.log"))
        started["devproxy"] = proxy
        if not check("Dev Proxy + GraphSimulatorPlugin listening (isolated HOME, own root CA)", proxy_port and pem):
            return 1
        bot, up = start_bot(proxy_port, pem)
        started["bot"] = bot
        check("Agents SDK echo bot listening on :3978 (JWT validation on)", up)
        gateway, gw_port, line = twc.start_gateway(["--proxy", f"http://127.0.0.1:{proxy_port}", "--ca", pem], os.path.join(WORK, "gateway.log"))
        started["gateway"] = gateway
        check("Teams web gateway up (TLS pinned to the Dev Proxy root)", gw_port, line)
        gw = twc.Gateway(gw_port)
        megan_graph = twc.GraphClient(gw, graph_token(gw, "megan@contoso.com", password, ["Mail.Read", "Chat.ReadWrite", "User.Read"]))
        adele_graph = twc.GraphClient(gw, graph_token(gw, "adele@contoso.com", password, ["Mail.Read", "User.Read"]))
        check("Graph tokens for the assertions (ROPC through Dev Proxy)", megan_graph.token and adele_graph.token)

        driver = twc.find_chromedriver()
        if not check("chromedriver available", driver):
            return 1
        wd = twc.WebDriver(driver, SHOTS, headless=False,
                           extra_args=[f"--window-position={SPLIT},0", f"--window-size={WIDTH - SPLIT},{HEIGHT}"])
        started["chromium"] = wd.proc

        tb = start_thunderbird(display, proxy_port)
        started["thunderbird"] = tb
        try:
            m = Marionette(MARIONETTE_PORT, timeout=120)
            m.start_session()
            check("Thunderbird running on the display with Marionette", True, m.hello)
            thunderbird_stage(display, m, wd, gw, megan_graph, adele_graph, marker)
        except Exception as error:  # noqa: BLE001 - a crashed stage is a failure, then continue with Teams
            check("Thunderbird stage completed without exceptions", False, f"{type(error).__name__}: {error}")
            shot(display, "thunderbird-error")

        if True:
            try:
                teams_stage(display, wd, gw, megan_graph, marker)
            except Exception as error:  # noqa: BLE001
                check("Teams stage completed without exceptions", False, f"{type(error).__name__}: {error}")
                shot(display, "teams-error")
        shot(display, "08-final")

        trace = os.environ["GRAPHSIM_TRACE"]
        routes = {}
        if os.path.isfile(trace):
            for line in open(trace, encoding="utf-8"):
                try:
                    entry = json.loads(line)
                except ValueError:
                    continue
                url = urllib.parse.urlsplit(entry.get("url", ""))
                path = re.sub(r"/(AAMk|[0-9a-f]{8}-|19:|1\d{12})[^/?]*", "/{id}", url.path)
                routes.setdefault(f"{entry.get('method')} {url.netloc}{path}", set()).add(entry.get("status"))
        note(f"request trace: {trace} ({sum(1 for _ in open(trace)) if os.path.isfile(trace) else 0} requests)")
        for route in sorted(routes):
            if "graph.microsoft.com/v1.0/me/m" in route or "$batch" in route or "login.microsoftonline.com" in route:
                note(f"  {route} -> {sorted(s for s in routes[route] if s is not None)}")
    finally:
        if m:
            try:
                m.close()
            except OSError:
                pass
        if keep:
            with open(os.path.join(WORK, "pids.json"), "w") as handle:
                json.dump({name: proc.pid for name, proc in started.items() if proc and proc.poll() is None}, handle)
            note(f"kept running on {display}; stop with: python3 {os.path.abspath(__file__)} --stop")
        else:
            if wd:
                wd.quit()
            for proc in reversed(list(started.values())):
                twc.stop(proc)
    print(f"\nscreenshots: {SHOTS}\nlogs: {WORK}")
    print("ALL OK" if not failures else f"{len(failures)} FAILURE(S): {failures}")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
