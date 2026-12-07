#!/usr/bin/env python3
"""Every end-to-end lane, one after the other, each recorded as a video, with one report page at the end.

A private X display (:21, .tools/x_display.py) shows a console page (lane list, live output, and the screens of the
Windows sandboxes while they run); lanes with a user interface (Thunderbird, Teams web, Pack Studio) open their windows
on the same display. ffmpeg records the display once per lane.

usage: record_e2e.py [--out DIR] [--only a,b] [--skip a,b] [--list] [--fps 8] [--findings-ok]
result: <out>/index.html (table, videos, logs, screenshots), <out>/overview.mp4 (all lanes; UI lanes 2x, console lanes 8x), <out>/results.json
exit:   0 = every lane passed, 1 = a lane failed, 2 = no lane failed, but some reported findings about the app under
        test (its APP: checks). Since the app's known findings are fixed, a finding is news, not a pass; --findings-ok
        counts such lanes as passed again (for an app version that still has known findings).
"""
import argparse
import glob
import html
import http.server
import json
import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import threading
import time
import zlib

GS = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TOOLS = os.path.join(GS, ".tools")
sys.path.insert(0, TOOLS)
sys.path.insert(0, os.path.join(TOOLS, "winsandbox"))
import teams_web_check as twc  # noqa: E402  (stdlib WebDriver client, free_port, stop)

PY = sys.executable
NODE = os.environ.get("NODE") or shutil.which("node") or "node"
FFMPEG = os.environ.get("FFMPEG") or shutil.which("ffmpeg") or "ffmpeg"
BEHAVE_PY = os.path.join(TOOLS, "bdd-venv", "bin", "python")
SANDBOXES = os.path.join(os.environ.get("WINSANDBOX_STATE", os.path.expanduser("~/.local/share/graphsim-winsandbox")), "sandboxes")
DISPLAY_N = "21"
WIDTH, HEIGHT = 1440, 900
SUMMARY = re.compile(r"ALL OK|FAILURE|^\s*total: \d+|^\s*failed: \d+|scenarios? passed|steps? passed|requests=\d+ gaps=\d+|^lane +passed|findings|^exit=|clean|Passed!|Failed!")


def lanes(out):
    work = os.path.join(out, "work")
    w = lambda name: os.path.join(work, name)  # noqa: E731
    pem = os.path.join(w("graph-e2e"), "devproxy-root.pem")  # the graph-e2e lane's Dev Proxy (tests/e2e/run.py)
    return [
        dict(id="unit", title="Build everything (.NET), then the unit tests", cmds=[[PY, f"{TOOLS}/build.py", "build", "GraphSimulator.slnx", "40"], [PY, f"{TOOLS}/build.py", "test", "tests/GraphSimulator.Tests", "40"]], timeout=900,
             tail=os.path.join(os.environ.get("TMPDIR", "/tmp"), "graphsim-test.log")),
        dict(id="packs", title="Packs: engine validation and Pack Studio self-check", timeout=600,
             cmds=[[PY, f"{TOOLS}/graphsim.py", "validate", "packs/simulator.yaml"], [NODE, "tests/pack-studio/selfcheck.mjs", "packs", "--edits"]]),
        dict(id="graph-e2e", title="Simulator end to end through Dev Proxy (all features)", timeout=2400,
             cmds=[[PY, "tests/e2e/run.py", "--devproxy", "--work", w("graph-e2e")]]),
        dict(id="devproxy", title="Dev Proxy integration: curl scenario, agent sample, Teams bot", timeout=1200, cmds=[[PY, f"{TOOLS}/devproxy_e2e.py"]]),
        dict(id="win-smoke", title="Windows sandbox smoke (clone, both shells, toolchain, network fence)", timeout=2400, windows=True,
             env={"WINSANDBOX_DEVPROXY_PEM": pem}, needs=pem, cmds=[[PY, "tests/winsandbox/smoke.py"]]),
        dict(id="teams-bot", title="Teams bot against the simulated Bot Connector", timeout=600, cmds=[[PY, f"{TOOLS}/teams_bot_smoke.py"]]),
        dict(id="teams-web", title="Teams web client in a browser", timeout=900, ui=True,
             cmds=[[PY, f"{TOOLS}/teams_web_check.py", "--headed", "--shots", os.path.join(out, "shots", "teams-web")]],
             shots=os.path.join(out, "shots", "teams-web")),
        dict(id="screen", title="Thunderbird and Teams on a desktop", timeout=1500, ui=True,
             cmds=[[PY, f"{TOOLS}/screen_e2e.py", "--display", f":{DISPLAY_N}", "--xauthority", "{XAUTH}"]],
             shots=os.path.join(os.environ.get("TMPDIR", "/tmp"), "screen-e2e", "screenshots")),
        dict(id="pack-studio", title="Pack Studio in a browser (views, search, edit, save, undo)", timeout=600, ui=True,
             cmds=[[PY, "tests/pack-studio/ui_walk.py", "--headed", "--pause", "1.5", "--work", w("pack-studio")]],
             shots=os.path.join(w("pack-studio"), "screenshots")),
        dict(id="trace-rescan", title="Credential scan of every simulator trace of this run", timeout=600, cmds=[[PY, f"{TOOLS}/trace_rescan.py", work]]),
    ]


# ------------------------------------------------------------------------------------------------ console page
PAGE = r"""<!doctype html><meta charset="utf-8"><title>e2e recording</title>
<style>
*{box-sizing:border-box}html,body{margin:0;height:100%;background:#0f1419;color:#d7dde4;font:14px/1.4 system-ui,sans-serif;overflow:hidden}
header{height:56px;display:flex;align-items:center;gap:16px;padding:0 18px;background:#182029;border-bottom:1px solid #2a3542}
header b{font-size:18px}header .n{color:#8b98a8}header .t{margin-left:auto;font:16px ui-monospace,monospace;color:#8b98a8}
.badge{padding:3px 10px;border-radius:10px;font-weight:600;font-size:13px}.running{background:#1d4ed8;color:#fff}.passed{background:#15803d;color:#fff}
.failed{background:#b91c1c;color:#fff}.waiting{background:#2a3542;color:#8b98a8}.findings{background:#a16207;color:#fff}.skipped{background:#2a3542;color:#8b98a8}
main{display:flex;height:calc(100% - 56px)}
aside{width:300px;border-right:1px solid #2a3542;padding:10px 0;overflow:hidden;flex:none}
aside div{display:flex;gap:8px;align-items:center;padding:5px 14px;font-size:13px}aside div.on{background:#182029}
aside i{width:10px;height:10px;border-radius:50%;flex:none;background:#2a3542}aside i.running{background:#3b82f6}aside i.passed{background:#22c55e}
aside i.failed{background:#ef4444}aside i.findings{background:#eab308}aside span{flex:1;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
aside em{font-style:normal;color:#8b98a8;font-size:12px}
pre{flex:1;margin:0;padding:10px 14px;overflow:hidden;font:12.5px/1.45 ui-monospace,Menlo,monospace;white-space:pre-wrap;word-break:break-all;display:flex;flex-direction:column;justify-content:flex-end}
pre div.ok{color:#86efac}pre div.bad{color:#fca5a5;font-weight:600}pre div.hl{color:#fde68a;font-weight:600}
#right{flex:1;display:flex;flex-direction:column-reverse;min-width:0;min-height:0}#screens{display:none}#screens.on{display:flex;flex:none;gap:10px;padding:10px 14px;border-bottom:1px solid #2a3542}
#screens figure{margin:0;flex:1;min-width:0;max-width:760px}#screens img{width:100%;display:block;border:1px solid #2a3542;background:#000}#screens figcaption{font-size:12px;color:#8b98a8;padding:2px 0}
</style>
<header><b id=title>starting</b><span class=n id=n></span><span class="badge waiting" id=st>waiting</span><span id=sum class=n></span><span class=t id=t></span></header>
<main><aside id=list></aside><section id=right><pre id=log></pre><div id=screens></div></section></main>
<script>
let lane = null, pos = 0;
const log = document.getElementById('log'), fmt = s => Math.floor(s / 60) + ':' + String(Math.floor(s % 60)).padStart(2, '0');
function cls(l){ if (/^\s*(FAIL|Failing|✖|not ok)|FAILURE|Traceback|\bfailed: [1-9]|Assertion Failed/.test(l)) return 'bad';
  if (/ALL OK|scenarios passed|steps passed|requests=\d+ gaps=|total: \d|^exit=|^lane +passed|Passed!/.test(l)) return 'hl';
  if (/^\s*(ok\b|✔|PASS)|\bpassed\b|# steps\//.test(l)) return 'ok'; return ''; }
async function tick(){
  try {
    const s = await (await fetch('/state')).json();
    if (s.lane !== lane) { lane = s.lane; pos = 0; log.replaceChildren(); }
    title.textContent = s.title; n.textContent = s.index ? `lane ${s.index} of ${s.total}` : ''; st.textContent = s.status; st.className = 'badge ' + s.status;
    sum.textContent = s.summary || ''; t.textContent = fmt(s.elapsed) + '  ·  total ' + fmt(s.total_elapsed);
    list.replaceChildren(...s.lanes.map(x => { const d = document.createElement('div'); if (x.id === s.lane) d.className = 'on';
      d.innerHTML = `<i class="${x.status}"></i><span></span><em>${x.seconds != null ? fmt(x.seconds) : ''}</em>`; d.children[1].textContent = x.title; return d; }));
    const sc = document.getElementById('screens'); sc.className = s.screens.length ? 'on' : '';
    for (const name of s.screens) { let f = document.getElementById('scr-' + name);
      if (!f) { f = document.createElement('figure'); f.id = 'scr-' + name; f.innerHTML = '<figcaption></figcaption><img>'; f.firstChild.textContent = 'Windows sandbox: ' + name; sc.append(f); }
      f.lastChild.src = '/screen/' + name + '.png?' + Date.now(); }
    for (const f of [...sc.children]) if (!s.screens.includes(f.id.slice(4))) f.remove();
    const r = await (await fetch('/log?pos=' + pos)).json(); pos = r.pos;
    for (const line of r.lines) { const d = document.createElement('div'); d.className = cls(line); d.textContent = line || ' '; log.append(d); }
    while (log.childElementCount > 400) log.firstChild.remove();
  } catch (e) {}
  setTimeout(tick, 400);
}
tick();
</script>"""


class State:
    def __init__(self, all_lanes, out):
        self.lock = threading.Lock()
        self.out = out
        self.lanes = [dict(id=l["id"], title=l["title"], status="waiting", seconds=None) for l in all_lanes]
        self.lane, self.title, self.status, self.summary = "", "Preparing", "waiting", ""
        self.index, self.started, self.t0, self.log_path, self.screens = 0, time.time(), time.time(), None, []

    def snapshot(self):
        with self.lock:
            return dict(lane=self.lane, title=self.title, status=self.status, summary=self.summary, index=self.index, total=len(self.lanes),
                        elapsed=time.time() - self.started, total_elapsed=time.time() - self.t0, lanes=self.lanes, screens=list(self.screens))


def serve(state):
    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def send(self, body, kind):
            self.send_response(200)
            self.send_header("Content-Type", kind)
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            path, _, query = self.path.partition("?")
            if path == "/":
                return self.send(PAGE.encode(), "text/html; charset=utf-8")
            if path == "/state":
                return self.send(json.dumps(state.snapshot()).encode(), "application/json")
            if path == "/log":
                pos = int(re.sub(r"\D", "", query) or 0)
                lines, new = [], pos
                if state.log_path and os.path.exists(state.log_path):
                    with open(state.log_path, "rb") as handle:
                        handle.seek(pos)
                        data = handle.read(200_000)
                    cut = data.rfind(b"\n") + 1
                    lines = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", data[:cut].decode("utf-8", "replace")).splitlines()
                    lines = [line[:400] for line in lines][-400:]
                    new = pos + cut
                return self.send(json.dumps(dict(pos=new, lines=lines)).encode(), "application/json")
            if path.startswith("/screen/"):
                name = re.sub(r"[^A-Za-z0-9_-]", "", path[8:].split(".")[0])
                try:
                    return self.send(open(os.path.join(state.out, "live", name + ".png"), "rb").read(), "image/png")
                except OSError:
                    pass
            self.send_response(404)
            self.end_headers()

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


# ------------------------------------------------------------------------------------------------ Windows screens
def ppm_to_png(ppm):
    """A P6 image (what QEMU's screendump writes) as PNG bytes; stdlib only."""
    # Only a complete image: QEMU may still be writing the file, and an empty or cut-off one must not hang the caller.
    header = re.match(rb"P6\s+(?:#[^\n]*\n\s*)*(\d+)\s+(?:#[^\n]*\n\s*)*(\d+)\s+(?:#[^\n]*\n\s*)*255\s", ppm)
    if not header:
        raise ValueError("not a complete 8-bit P6 header")
    width, height, at = int(header.group(1)), int(header.group(2)), header.end()
    stride = width * 3
    if len(ppm) < at + stride * height:
        raise ValueError("the image is not complete yet")
    pixels = ppm[at:at + stride * height]
    raw = b"".join(b"\0" + pixels[row * stride:(row + 1) * stride] for row in range(height))
    chunk = lambda kind, data: struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))  # noqa: E731
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw, 1)) + chunk(b"IEND", b"")


def watch_windows(state, stop_event):
    """Every few seconds: a screenshot of each running sandbox VM (QEMU monitor socket in its storage folder) for the console page."""
    import socket
    live = os.path.join(state.out, "live")
    os.makedirs(live, exist_ok=True)
    shot = 0
    while not stop_event.wait(2.5):
        names = []
        for monitor in sorted(glob.glob(os.path.join(SANDBOXES, "*", "storage", "monitor.sock"))):
            storage = os.path.dirname(monitor)
            name = os.path.basename(os.path.dirname(storage))
            shot += 1
            dump = os.path.join(storage, f".screen-{shot}.ppm")
            try:
                with socket.socket(socket.AF_UNIX) as conn:
                    conn.settimeout(4)
                    conn.connect(monitor)
                    conn.recv(4096)  # banner and prompt
                    conn.sendall(f"screendump /storage/{os.path.basename(dump)}\n".encode())
                    deadline, seen = time.time() + 4, b""
                    while time.time() < deadline and not seen.rstrip().endswith(b"(qemu)"):
                        seen += conn.recv(4096)
                # One file per shot, read once it is complete: QEMU may still be writing it after the prompt came back.
                png, deadline = None, time.time() + 6
                while png is None and time.time() < deadline:
                    try:
                        png = ppm_to_png(open(dump, "rb").read())
                    except (OSError, ValueError):
                        time.sleep(0.2)
                if png is None:
                    continue
                with open(os.path.join(live, name + ".png.tmp"), "wb") as handle:
                    handle.write(png)
                os.replace(os.path.join(live, name + ".png.tmp"), os.path.join(live, name + ".png"))
                names.append(name)
            except Exception:  # noqa: BLE001 - a stopped VM leaves a dead socket; a booting one has no screen yet
                continue
            finally:
                if os.path.exists(dump):
                    os.remove(dump)
        with state.lock:
            state.screens = names


# ------------------------------------------------------------------------------------------------ run
def run_lane(lane, state, out, env, fps):
    log_path = os.path.join(out, "logs", lane["id"] + ".log")
    video = os.path.join(out, "video", lane["id"] + ".mp4")
    entry = next(x for x in state.lanes if x["id"] == lane["id"])
    with state.lock:
        state.lane, state.title, state.status, state.summary = lane["id"], lane["title"], "running", ""
        state.index, state.started, state.log_path = state.lanes.index(entry) + 1, time.time(), log_path
        entry["status"] = "running"
    open(log_path, "w").close()
    time.sleep(1.2)
    recorder = subprocess.Popen([FFMPEG, "-loglevel", "error", "-y", "-f", "x11grab", "-draw_mouse", "0", "-framerate", str(fps), "-video_size", f"{WIDTH}x{HEIGHT}",
                                 "-i", f":{DISPLAY_N}", "-c:v", "libx264", "-preset", "veryfast", "-crf", "30", "-pix_fmt", "yuv420p", "-g", str(fps * 4),
                                 "-movflags", "+faststart", video], stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=open(os.path.join(out, "logs", lane["id"] + ".ffmpeg.log"), "w"), env=env)
    stop_event, watcher = threading.Event(), None
    if lane.get("windows"):
        watcher = threading.Thread(target=watch_windows, args=(state, stop_event), daemon=True)
        watcher.start()
    code, started = 0, time.time()
    lane_env = {**env, **lane.get("env", {})}
    with open(log_path, "ab", buffering=0) as log:
        if lane.get("needs") and not os.path.exists(lane["needs"]):
            # Run alone (--only): the Dev Proxy root certificate of the newest earlier run will do.
            earlier = sorted(glob.glob(os.path.join(os.environ.get("TMPDIR", "/tmp"), "*", "work", "graph-e2e", os.path.basename(lane["needs"])))
                             + glob.glob(os.path.join(os.environ.get("TMPDIR", "/tmp"), "graph-e2e-*", os.path.basename(lane["needs"]))), key=os.path.getmtime)
            if earlier:
                lane_env = {**lane_env, **{key: earlier[-1] for key, value in lane.get("env", {}).items() if value == lane["needs"]}}
            else:
                log.write(f"missing input of an earlier lane: {lane['needs']}\n".encode())
                code = 1
        for cmd in ([] if code else lane["cmds"]):
            cmd = [part.replace("{XAUTH}", env["XAUTHORITY"]) for part in cmd]
            shown = ["python3" if p in (PY, BEHAVE_PY) else "node" if p == NODE else os.path.relpath(p, GS) if p.startswith(GS + "/") else p for p in cmd]
            log.write(("$ " + " ".join(shown) + "\n").encode())
            proc = subprocess.Popen(cmd, cwd=GS, env=lane_env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
            try:
                code = proc.wait(timeout=max(1, lane["timeout"] - (time.time() - started)))
            except subprocess.TimeoutExpired:
                os.killpg(proc.pid, signal.SIGTERM)
                try:
                    proc.wait(timeout=30)
                except subprocess.TimeoutExpired:
                    os.killpg(proc.pid, signal.SIGKILL)
                log.write(f"\nTIMEOUT after {lane['timeout']} s\n".encode())
                code = 124
            if lane.get("tail") and os.path.exists(lane["tail"]):
                log.write(b"\n" + b"\n".join(open(lane["tail"], "rb").read().splitlines()[-25:]) + b"\n")
            log.write(f"exit={code}\n".encode())
            if code not in lane.get("ok_codes", (0,)):
                break
    seconds = time.time() - started
    text = open(log_path, encoding="utf-8", errors="replace").read()
    summary = [line.strip()[:200] for line in text.splitlines() if SUMMARY.search(line)][-4:]
    status = "passed" if code == 0 else "findings" if code in lane.get("ok_codes", (0,)) else "failed"
    with state.lock:
        state.status, state.summary = status, (summary[-2] if len(summary) > 1 else "")[:110]
        entry["status"], entry["seconds"] = status, seconds
    time.sleep(4)  # the video ends on the result
    stop_event.set()
    try:
        recorder.communicate(b"q", timeout=30)
    except subprocess.TimeoutExpired:
        recorder.terminate()
    with state.lock:
        state.screens = []
    shots = []
    if lane.get("shots") and os.path.isdir(lane["shots"]):
        target = os.path.join(out, "shots", lane["id"])
        if os.path.abspath(lane["shots"]) != target:
            shutil.copytree(lane["shots"], target, dirs_exist_ok=True)
        shots = sorted(os.path.join("shots", lane["id"], name) for name in os.listdir(target) if name.endswith(".png"))
    return dict(id=lane["id"], title=lane["title"], status=status, exit=code, seconds=round(seconds, 1), summary=summary,
                video=os.path.join("video", lane["id"] + ".mp4") if os.path.exists(video) and os.path.getsize(video) > 2000 else None,
                log=os.path.join("logs", lane["id"] + ".log"), shots=shots)


def report(out, results, total_seconds, findings_ok=False):
    fmt = lambda s: f"{int(s // 60)}:{int(s % 60):02d}"  # noqa: E731
    label = {"passed": "passed", "failed": "FAILED", "findings": "passed, app findings" if findings_ok else "APP FINDINGS", "skipped": "not run"}
    rows, sections = [], []
    for r in results:
        rows.append(f"<tr class='{r['status']}'><td><a href='#{r['id']}'>{html.escape(r['title'])}</a></td><td><b>{label[r['status']]}</b></td>"
                    f"<td>{fmt(r['seconds'])}</td><td>{html.escape(' · '.join(r['summary'][-2:]))}</td></tr>")
        video = f"<video controls preload='metadata' src='{r['video']}'></video>" if r["video"] else "<p>no video</p>"
        shots = "".join(f"<a href='{s}'><img loading='lazy' src='{s}' title='{html.escape(os.path.basename(s))}'></a>" for s in r["shots"])
        tail = html.escape("\n".join(open(os.path.join(out, r["log"]), encoding="utf-8", errors="replace").read().splitlines()[-14:]))
        sections.append(f"<section id='{r['id']}'><h2>{html.escape(r['title'])} <span class='{r['status']}'>{label[r['status']]}</span></h2>{video}"
                        f"<p><a href='{r['log']}'>full output</a> · exit code {r['exit']} · {fmt(r['seconds'])}</p><pre>{tail}</pre>"
                        + (f"<div class='shots'>{shots}</div>" if shots else "") + "</section>")
    failed = [r for r in results if r["status"] == "failed"]
    findings = [r for r in results if r["status"] == "findings"]
    passed = len(results) - len(failed) - (0 if findings_ok else len(findings))
    head = (f"{passed} of {len(results)} lanes passed" + (f", {len(findings)} with app findings" if findings else "")
            + (f", {len(failed)} FAILED" if failed else ""))
    page = f"""<!doctype html><meta charset="utf-8"><title>GraphSimulator end-to-end run</title>
<style>body{{font:15px/1.5 system-ui,sans-serif;max-width:1180px;margin:24px auto;padding:0 16px;color:#1b2430}}h1{{margin-bottom:4px}}
table{{border-collapse:collapse;width:100%}}td,th{{text-align:left;padding:6px 10px;border-bottom:1px solid #d9dee5;vertical-align:top}}
tr.failed td b,span.failed{{color:#b91c1c}}tr.passed td b,span.passed{{color:#15803d}}tr.findings td b,span.findings{{color:#a16207}}
h2{{margin-top:40px}}h2 span{{font-size:15px}}video{{width:100%;background:#000;border:1px solid #d9dee5}}pre{{background:#f3f5f8;padding:10px;overflow:auto;font-size:12.5px}}
.shots{{display:flex;flex-wrap:wrap;gap:8px}}.shots img{{height:150px;border:1px solid #d9dee5}}</style>
<h1>GraphSimulator end-to-end run</h1><p>{time.strftime('%Y-%m-%d %H:%M')} · {head} · {fmt(total_seconds)} in total</p>
<h2>All lanes in one video (user-interface lanes at 2x, console lanes at 8x)</h2><video controls preload="metadata" src="overview.mp4"></video>
<h2>Results</h2><table><tr><th>Lane</th><th>Result</th><th>Time</th><th>Last summary lines</th></tr>{''.join(rows)}</table>{''.join(sections)}"""
    with open(os.path.join(out, "index.html"), "w", encoding="utf-8") as handle:
        handle.write(page)


def overview(out, results, ui_ids):
    """All lanes in one video: lanes with a user interface at 2x, console lanes at 8x."""
    parts = []
    for r in results:
        if not r["video"]:
            continue
        speed = 2 if r["id"] in ui_ids else 8
        part = os.path.join(out, "video", f".part-{r['id']}.mp4")
        done = subprocess.run([FFMPEG, "-loglevel", "error", "-y", "-i", os.path.join(out, r["video"]), "-vf", f"setpts=PTS/{speed}", "-r", "24", "-an",
                               "-c:v", "libx264", "-preset", "veryfast", "-crf", "30", "-pix_fmt", "yuv420p", part], stdin=subprocess.DEVNULL, timeout=900)
        if done.returncode == 0:
            parts.append(part)
    if not parts:
        return
    listing = os.path.join(out, "video", "list.txt")
    with open(listing, "w") as handle:
        handle.write("".join(f"file '{part}'\n" for part in parts))
    subprocess.run([FFMPEG, "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listing, "-c", "copy", "-movflags", "+faststart",
                    os.path.join(out, "overview.mp4")], stdin=subprocess.DEVNULL, timeout=900)
    for part in parts + [listing]:
        os.remove(part)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", default=os.path.join(os.environ.get("TMPDIR", "/tmp"), "e2e-recorded-" + time.strftime("%m%d-%H%M")))
    parser.add_argument("--only", default="")
    parser.add_argument("--skip", default="")
    parser.add_argument("--fps", type=int, default=8)
    parser.add_argument("--list", action="store_true")
    parser.add_argument("--findings-ok", action="store_true", help="lanes that end with app findings only (exit 2) count as passed")
    args = parser.parse_args()
    out = os.path.abspath(args.out)
    chosen = [l for l in lanes(out) if (not args.only or l["id"] in args.only.split(",")) and l["id"] not in args.skip.split(",")]
    if args.list:
        print("\n".join(f"{l['id']:18} {l['title']}" for l in lanes(out)))
        return 0
    for sub in ("logs", "video", "work", "shots", "live"):
        os.makedirs(os.path.join(out, sub), exist_ok=True)
    base = os.path.join(os.environ.get("TMPDIR", "/tmp"), "x-display-" + DISPLAY_N)
    xauth = os.path.join(base, "Xauthority")
    env = {**os.environ, "DISPLAY": f":{DISPLAY_N}", "XAUTHORITY": xauth, "PYTHONUNBUFFERED": "1"}
    state = State(chosen, out)
    display = console = None
    results, t0 = [], time.time()
    try:
        display = subprocess.Popen([PY, f"{TOOLS}/x_display.py", DISPLAY_N], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, start_new_session=True)
        for _ in range(100):
            if os.path.exists(f"/tmp/.X11-unix/X{DISPLAY_N}") or display.poll() is not None:
                break
            time.sleep(0.1)
        if display.poll() is not None:
            sys.exit(f"display :{DISPLAY_N} did not start: {display.stderr.read().decode()[:300]}")
        time.sleep(1)
        os.environ.update(DISPLAY=env["DISPLAY"], XAUTHORITY=xauth)
        server = serve(state)
        console = twc.WebDriver(twc.find_chromedriver(), os.path.join(out, "shots"), headless=False,
                                extra_args=["--window-position=0,0", f"--window-size={WIDTH},{HEIGHT}", "--kiosk", "--hide-scrollbars"])
        console.go(f"http://127.0.0.1:{server.server_address[1]}/")
        print(f"recording to {out}; display :{DISPLAY_N}; {len(chosen)} lane(s)", flush=True)
        for lane in chosen:
            result = run_lane(lane, state, out, env, args.fps)
            results.append(result)
            print(f"{result['status']:9} {lane['id']:18} {result['seconds']:7.0f} s  {' | '.join(result['summary'][-2:])}", flush=True)
            with open(os.path.join(out, "results.json"), "w") as handle:
                json.dump(results, handle, indent=1)
    finally:
        if console:
            console.quit()
        if display and display.poll() is None:
            subprocess.run([PY, f"{TOOLS}/x_display.py", DISPLAY_N, "--stop"], capture_output=True)
        if any(l.get("windows") for l in chosen):
            import daemon
            if os.path.exists(daemon.SOCKET):
                for name in ("adele", "leeg"):
                    subprocess.run([PY, f"{TOOLS}/winsandbox/sandbox.py", "stop", name], capture_output=True, timeout=300)
                subprocess.run([PY, f"{TOOLS}/winsandbox/daemon.py", "stop"], capture_output=True, timeout=300)
    overview(out, results, {l["id"] for l in chosen if l.get("ui")})
    report(out, results, time.time() - t0, args.findings_ok)
    failed = [r["id"] for r in results if r["status"] == "failed"]
    findings = [r["id"] for r in results if r["status"] == "findings"]
    print(f"\nreport: {os.path.join(out, 'index.html')}")
    if failed:
        print(f"{len(failed)} LANE(S) FAILED: {failed}" + (f"; app findings in {findings}" if findings else ""))
        return 1
    if findings and not args.findings_ok:
        print(f"{len(findings)} LANE(S) WITH APP FINDINGS: {findings} (no lane failed; --findings-ok counts them as passed)")
        return 2
    print("ALL LANES PASSED" + (f" (app findings in {findings}, counted as passed: --findings-ok)" if findings else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
