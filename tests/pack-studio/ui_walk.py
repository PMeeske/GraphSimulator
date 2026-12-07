#!/usr/bin/env python3
"""Pack Studio in a real browser, on a COPY of the packs: every view renders, nothing overflows sideways, the search
palette finds things, and an edit goes through save (engine-validated, with a backup), undo and a second save.

usage: ui_walk.py [--headed] [--work DIR] [--width 1440]
  --headed   visible window on $DISPLAY (for a screen recording) instead of headless
Prints ok/FAIL lines and ALL OK; exit 1 on a failure. The repository's packs/ are never written (hash checked).
"""
import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.request

GS = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(GS, ".tools"))
import teams_web_check as twc  # noqa: E402  (its stdlib WebDriver client)

VIEWS = ["map", "routes", "logic", "types", "perms", "config", "files", "problems", "changes"]
TABLE_VIEWS = {"map", "routes", "logic", "types", "perms"}
failures = []


def check(name, condition, detail=""):
    print(f"{'ok  ' if condition else 'FAIL'} {name}" + (f"  [{detail}]" if detail and not condition else ""), flush=True)
    if not condition:
        failures.append(name)
    return bool(condition)


def tree_hash(root):
    digest = hashlib.sha256()
    count = 0
    for folder, _, names in sorted(os.walk(root)):
        for name in sorted(names):
            path = os.path.join(folder, name)
            digest.update(os.path.relpath(path, root).encode() + b"\0" + open(path, "rb").read() + b"\0")
            count += 1
    return count, digest.hexdigest()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--headed", action="store_true")
    parser.add_argument("--work", default=os.path.join(os.environ.get("TMPDIR", "/tmp"), "pack-studio-ui-walk"))
    parser.add_argument("--width", type=int, default=1440)
    parser.add_argument("--pause", type=float, default=0.0, help="seconds to rest on every view (for a recording)")
    args = parser.parse_args()
    work = os.path.abspath(args.work)
    shutil.rmtree(work, ignore_errors=True)
    shots = os.path.join(work, "screenshots")
    os.makedirs(shots)
    real = os.path.join(GS, "packs")
    copy = os.path.join(work, "packs")
    shutil.copytree(real, copy)
    before = tree_hash(real)
    port = twc.free_port()
    base = f"http://127.0.0.1:{port}"
    server = subprocess.Popen([sys.executable, os.path.join(GS, ".tools", "pack_studio.py"), "--packs", copy, "--port", str(port)],
                              stdin=subprocess.DEVNULL, stdout=open(os.path.join(work, "server.log"), "w"), stderr=subprocess.STDOUT, start_new_session=True)
    wd = None
    try:
        info = None
        for _ in range(100):
            try:
                info = json.load(urllib.request.urlopen(base + "/api/info", timeout=2))
                break
            except OSError:
                time.sleep(0.2)
        if not check("Pack Studio serves the copy of the packs", info and os.path.samefile(info.get("packs", "/"), copy), str(info)[:200]):
            return 1
        driver = twc.find_chromedriver()
        if not check("chromedriver available", driver):
            return 1
        size = [f"--window-size={args.width},788", "--window-position=0,112"]
        wd = twc.WebDriver(driver, shots, headless=not args.headed, extra_args=size if args.headed else [f"--window-size={args.width},900"])
        wd.go(base + "/#view=map")
        check("the app loads the packs", wd.wait("return !document.querySelector('.boot') && !!document.querySelector('.main')", 30))

        measure = ("const m = document.querySelector('.main'), d = document.documentElement;"
                   "return {page: d.scrollWidth - d.clientWidth, main: m ? m.scrollWidth - m.clientWidth : -1,"
                   " rows: document.querySelectorAll('.main table tr').length, head: (document.querySelector('.main h1') || {}).innerText || ''};")
        for view in VIEWS:
            wd.go(f"{base}/#view={view}")
            wd.wait(f"return new URLSearchParams(location.hash.slice(1)).get('view') === '{view}' && !!document.querySelector('.main h1, .main table, .main svg')", 15)
            time.sleep(0.6 + args.pause)
            m = wd.js(measure) or {}
            wide = m.get("page", 1) <= 0 and (view == "map" or m.get("main", 1) <= 0)
            filled = m.get("rows", 0) > 1 if view in TABLE_VIEWS else True
            check(f"view {view}: renders, no sideways overflow" + (f", {m.get('rows')} table rows" if view in TABLE_VIEWS else ""), wide and filled, str(m))
            wd.screenshot(f"{VIEWS.index(view) + 1:02d}-{view}")

        # Search palette (Ctrl+K): a term from the packs gives hits, Enter opens the first one.
        wd.go(base + "/#view=map")
        time.sleep(0.5)
        wd.js("document.dispatchEvent(new KeyboardEvent('keydown', {key: 'k', ctrlKey: true, bubbles: true})); window.dispatchEvent(new KeyboardEvent('keydown', {key: 'k', ctrlKey: true, bubbles: true}));")
        opened = wd.wait("const p = document.querySelector('.palette'); return !!p && !p.hidden", 5)
        check("Ctrl+K opens the search palette", opened)
        if opened:
            wd.type(".palette-in", "chat message")
            hits = wd.wait("return document.querySelectorAll('.palette-list li:not(.none)').length", 5)
            check("the palette finds 'chat message'", hits and hits > 0, str(hits))
            time.sleep(0.8 + args.pause)
            wd.screenshot("10-palette")
            wd.type(".palette-in", "\ue007")
            check("Enter opens the hit and closes the palette", wd.wait("return document.querySelector('.palette').hidden && location.hash.length > 6", 5), wd.js("return location.hash"))
            time.sleep(0.5 + args.pause)

        # Edit the tenant name, save, undo, save again.
        manifest = os.path.join(copy, "simulator.yaml")
        original = open(manifest, encoding="utf-8").read()
        wd.go(base + "/#view=config")
        found = wd.wait("const i = [...document.querySelectorAll('.main input')].find(x => x.value === 'Contoso'); if (i) { i.id = 'walk-tenant'; i.scrollIntoView({block: 'center'}); } return !!i", 10)
        if check("Tenant & settings shows displayName 'Contoso' in a field", found):
            wd.type("#walk-tenant", " GmbH\ue004")
            time.sleep(0.5 + args.pause)
            wd.go(base + "/#view=changes")
            dirty = wd.wait("return document.querySelectorAll('.diff-file').length", 10)
            check("Changes shows one file with a diff", dirty == 1, str(dirty))
            check("the diff shows the new name", "Contoso GmbH" in (wd.js("return document.querySelector('.main').innerText") or ""))
            wd.screenshot("11-diff")
            time.sleep(args.pause)
            wd.click(".bar button.primary")
            saved = wd.wait("const r = document.querySelector('.result'); return r ? r.className + ' | ' + r.innerText : null", 90) or ""
            check("save: validated by the engine and written with a backup", "good" in saved and "backup" in saved, saved[:300])
            check("the copy on disk has the new name", "Contoso GmbH" in open(manifest, encoding="utf-8").read())
            backups = os.path.join(work, ".pack-studio-backups")
            check("a backup of the previous version exists", os.path.isdir(backups) and any(name.startswith("simulator.yaml.") for name in os.listdir(backups)))
            wd.screenshot("12-saved")
            time.sleep(args.pause)
            undone = wd.js("const b = [...document.querySelectorAll('button')].find(x => x.innerText.trim() === 'Undo last edit'); if (b && !b.disabled) { b.click(); return true; } return false;")
            check("Undo last edit is offered after the save", undone)
            time.sleep(0.6)
            wd.click(".bar button.primary")
            wd.wait("const r = document.querySelector('.result'); return r && /backup/.test(r.innerText) && document.querySelectorAll('.diff-file').length === 0", 90)
            time.sleep(0.5 + args.pause)
            check("after undo and a second save the copy equals the original again", open(manifest, encoding="utf-8").read() == original)
            wd.screenshot("13-restored")

        severe = [entry.get("message", "")[:200] for entry in wd.logs() if entry.get("level") == "SEVERE" and "favicon" not in entry.get("message", "")]
        check("no error in the browser console", not severe, str(severe[:3]))
        check("the copy of the packs equals the repository's packs again", tree_hash(copy) == before)
    except Exception as error:  # noqa: BLE001 - a crashed walk is a failure, not a traceback
        check("the walk ran without an exception", False, f"{type(error).__name__}: {error}")
    finally:
        if wd:
            wd.quit()
        twc.stop(server)
    check("the repository's packs/ are untouched", tree_hash(real) == before)
    print(f"\nscreenshots: {shots}")
    print("ALL OK" if not failures else f"{len(failures)} FAILURE(S): {failures}")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
