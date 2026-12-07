#!/usr/bin/env python3
"""Pack Studio: a local UI and JSON API over the GraphSimulator YAML packs.

    python3 .tools/pack_studio.py [--packs DIR] [--port 8790] [--read-only] [--no-engine] [--verbose]

Serves ui/pack-studio and a small API on 127.0.0.1 only. A save is written only after the real engine has loaded the
model from a temporary copy of the whole packs directory with the candidate file(s) swapped in
(`graphsim validate <copy>/simulator.yaml`). Writes are atomic (temp file + os.replace), refuse a file that changed
on disk since it was loaded (sha256 precondition), and keep the previous version under <packs>/../.pack-studio-backups/.

Python has no YAML parser in the standard library, so the engine is the YAML check. With --no-engine (or when the CLI
is not built) saves are refused unless --no-engine was given explicitly; they are then reported as "unvalidated".
"""
import argparse
import datetime
import hashlib
import http.server
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from urllib.parse import parse_qs, unquote, urlsplit

TOOLS = Path(__file__).resolve().parent
REPO = TOOLS.parent
UI_ROOT = REPO / "ui" / "pack-studio"
CLI = TOOLS / "graphsim.py"
CLI_DLL = REPO / "src" / "GraphSimulator.Cli" / "bin" / "Debug" / "net11.0" / "graphsim.dll"

MAX_FILE = 2 * 1024 * 1024
MAX_BODY = 16 * 1024 * 1024
ENGINE_TIMEOUT = 120
SEGMENT = re.compile(r"^[A-Za-z0-9_][A-Za-z0-9._-]*$")
REGISTER = re.compile(r'(\w+)?\s*\.Register\(\s*"([A-Za-z_][\w.]*)"')
OK_LINE = re.compile(r"OK: (\d+) file\(s\), (\d+) service\(s\), (\d+) type\(s\), (\d+) seeded collection\(s\)")
STATIC_TYPES = {
    ".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".mjs": "text/javascript; charset=utf-8",
    ".css": "text/css; charset=utf-8", ".svg": "image/svg+xml", ".json": "application/json", ".png": "image/png",
    ".ico": "image/x-icon",
}
SECURITY_HEADERS = {
    "Content-Security-Policy": "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; "
                               "connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
    "X-Content-Type-Options": "nosniff",
    "X-Frame-Options": "DENY",
    "Referrer-Policy": "no-referrer",
    "Cross-Origin-Resource-Policy": "same-origin",
    "Cache-Control": "no-store",
}


class Refused(Exception):
    """A request the server will not serve: HTTP status plus a JSON error body."""

    def __init__(self, status, error, **detail):
        super().__init__(error)
        self.status = status
        self.body = {"error": error, **detail}


def sha256(data):
    return hashlib.sha256(data).hexdigest()


class Studio:
    def __init__(self, packs, manifest, read_only, use_engine):
        self.root = Path(os.path.realpath(packs))
        self.manifest = manifest
        self.read_only = read_only
        self.use_engine = use_engine
        self.backups = self.root.parent / ".pack-studio-backups"
        self.lock = threading.Lock()
        self.vocabulary = self.scrape_vocabulary()

    @staticmethod
    def scrape_vocabulary():
        """Step and function names registered by the engine source, so the UI's DSL vocabulary follows the code."""
        steps, functions = set(), set()
        source = REPO / "src"
        for path in source.rglob("*.cs") if source.is_dir() else []:
            try:
                text = path.read_text(encoding="utf-8", errors="replace")
            except OSError:
                continue
            receiver = ""
            for named, name in REGISTER.findall(text):
                receiver = named or receiver   # a chained .Register(...) belongs to the receiver the chain started on
                (steps if receiver.lower() in ("steps", "registry") else functions).add(name)
        return {"steps": sorted(steps), "functions": sorted(functions)}

    # --- paths -------------------------------------------------------------------------------------------------------

    def pack_path(self, relative):
        """Maps an API path to a *.yaml file under the packs root; anything else is refused."""
        if not isinstance(relative, str) or not relative or len(relative) > 240:
            raise Refused(400, "bad-path", message="A relative pack path is required.")
        if "\\" in relative or relative.startswith("/") or "\x00" in relative:
            raise Refused(400, "bad-path", message="The path must be relative to the packs directory.")
        if any(not SEGMENT.match(part) for part in relative.split("/")):
            raise Refused(400, "bad-path", message="The path may not contain '..', hidden or empty segments.")
        if not relative.endswith(".yaml"):
            raise Refused(400, "not-yaml", message="Only *.yaml files under the packs directory are served.")
        real = Path(os.path.realpath(self.root / relative))
        if real != self.root and self.root not in real.parents:
            raise Refused(403, "outside-packs", message="The path resolves outside the packs directory.")
        return real

    def existing(self, relative):
        path = self.pack_path(relative)
        if not path.is_file():
            raise Refused(404, "not-found", message=f"No such pack file: {relative}")
        return path

    def describe(self, path, data=None):
        data = path.read_bytes() if data is None else data
        stat = path.stat()
        return {"path": path.relative_to(self.root).as_posix(), "size": len(data), "mtime": stat.st_mtime, "sha256": sha256(data)}

    def list_files(self):
        found = []
        for directory, names, files in os.walk(self.root):
            names[:] = sorted(name for name in names if SEGMENT.match(name))
            for name in sorted(files):
                path = Path(directory) / name
                if name.endswith(".yaml") and SEGMENT.match(name) and path.is_file() and self.root in Path(os.path.realpath(path)).parents:
                    found.append(self.describe(path))
        return found

    # --- engine ------------------------------------------------------------------------------------------------------

    def engine_state(self):
        if not self.use_engine:
            return "disabled"
        return "available" if CLI.is_file() and CLI_DLL.is_file() else "missing"

    def run_engine(self, manifest_path, shown_root):
        """Runs `graphsim validate` and returns (ok, output, counts) with the temporary directory hidden."""
        started = time.monotonic()
        try:
            done = subprocess.run([sys.executable, str(CLI), "validate", str(manifest_path)], capture_output=True, text=True,
                                  timeout=ENGINE_TIMEOUT, stdin=subprocess.DEVNULL)
            output, ok = (done.stdout + done.stderr).strip(), done.returncode == 0
        except subprocess.TimeoutExpired:
            output, ok = f"The engine did not answer within {ENGINE_TIMEOUT} s.", False
        output = output.replace(str(shown_root), "<packs>")
        match = OK_LINE.search(output)
        counts = dict(zip(("files", "services", "types", "seededCollections"), map(int, match.groups()))) if match else None
        return ok, output, counts, round(time.monotonic() - started, 2)

    def validate(self, candidates):
        """Loads the model from a temp copy of the packs with `candidates` ({relative: text}) swapped in."""
        state = self.engine_state()
        if state != "available":
            return {"ok": state == "disabled", "validation": "unvalidated", "engine": state,
                    "output": "Engine validation is switched off (--no-engine)." if state == "disabled"
                    else "The graphsim CLI is not built right now (it may be rebuilding); retry in about 30 s."}
        with tempfile.TemporaryDirectory(prefix="pack-studio-validate-") as temp:
            copy = Path(temp) / "packs"
            shutil.copytree(self.root, copy)
            for relative, text in candidates.items():
                (copy / relative).write_bytes(text.encode("utf-8"))
            ok, output, counts, seconds = self.run_engine(copy / self.manifest, copy)
        return {"ok": ok, "validation": "engine", "engine": state, "output": output, "counts": counts, "seconds": seconds}

    def engine_info(self):
        state = self.engine_state()
        if state != "available":
            return {"engine": state, "ok": None, "output": "", "counts": None}
        ok, output, counts, seconds = self.run_engine(self.root / self.manifest, self.root)
        return {"engine": state, "ok": ok, "output": output, "counts": counts, "seconds": seconds}

    # --- saving ------------------------------------------------------------------------------------------------------

    def check_candidates(self, files):
        if not isinstance(files, list) or not files or len(files) > 64:
            raise Refused(400, "bad-request", message="Expected a non-empty 'files' list.")
        candidates = {}
        for entry in files:
            if not isinstance(entry, dict) or not isinstance(entry.get("text"), str):
                raise Refused(400, "bad-request", message="Each file needs 'path' and 'text'.")
            path = self.existing(entry.get("path"))
            text = entry["text"]
            if len(text.encode("utf-8")) > MAX_FILE or "\x00" in text:
                raise Refused(413, "too-large", message="A pack file is limited to 2 MiB of text.")
            candidates[path.relative_to(self.root).as_posix()] = text
        return candidates

    def stale(self, files):
        for entry in files:
            current = sha256(self.existing(entry["path"]).read_bytes())
            if entry.get("sha256") != current:
                raise Refused(409, "stale", path=entry["path"], sha256=current,
                              message=f"{entry['path']} changed on disk since it was loaded; reload it before saving.")

    def save(self, files):
        if self.read_only:
            raise Refused(403, "read-only", message="The server was started with --read-only.")
        with self.lock:
            candidates = self.check_candidates(files)
            self.stale(files)
            result = self.validate(candidates)
            if not result["ok"]:
                status = 503 if result["engine"] == "missing" else 422
                raise Refused(status, "engine-unavailable" if status == 503 else "invalid", **result)
            self.stale(files)   # validation takes a moment; the file may have moved on meanwhile
            stamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%S.%fZ")
            written, saved = [], []
            try:
                for relative, text in candidates.items():
                    target = self.root / relative
                    data = text.encode("utf-8")
                    if target.read_bytes() == data:   # nothing to write, so nothing to back up
                        saved.append({**self.describe(target), "backup": None, "unchanged": True})
                        continue
                    backup = self.backups / f"{relative.replace('/', '__')}.{stamp}.yaml"
                    self.backups.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(target, backup)
                    self.atomic_write(target, data)
                    written.append((target, backup))
                    saved.append({**self.describe(target), "backup": str(backup)})
            except OSError as error:
                for target, backup in written:   # roll the batch back so the packs stay a set that was validated
                    self.atomic_write(target, backup.read_bytes())
                raise Refused(500, "write-failed", message=str(error)) from error
            return {"ok": True, "files": saved, "validation": result["validation"], "output": result["output"], "counts": result.get("counts")}

    @staticmethod
    def atomic_write(target, data):
        handle, temp = tempfile.mkstemp(dir=target.parent, prefix=".pack-studio-", suffix=".tmp")
        try:
            with os.fdopen(handle, "wb") as stream:
                stream.write(data)
                stream.flush()
                os.fsync(stream.fileno())
            os.chmod(temp, target.stat().st_mode & 0o777)
            os.replace(temp, target)
        except BaseException:
            if os.path.exists(temp):
                os.unlink(temp)
            raise


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "PackStudio"
    sys_version = ""

    def log_message(self, fmt, *args):
        if self.server.verbose:
            sys.stderr.write("[pack-studio] " + fmt % args + "\n")

    # --- plumbing ----------------------------------------------------------------------------------------------------

    def send(self, status, body, content_type="application/json"):
        data = body if isinstance(body, bytes) else json.dumps(body).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        for name, value in SECURITY_HEADERS.items():
            self.send_header(name, value)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(data)

    def guard(self, mutating):
        """Only this origin may talk to the server: defeats DNS rebinding and cross-site requests."""
        hosts = self.server.allowed_hosts
        if self.headers.get("Host", "") not in hosts:
            raise Refused(403, "foreign-host", message="Requests must address 127.0.0.1 or localhost on the server's port.")
        origin = self.headers.get("Origin")
        if origin is not None and origin not in {f"http://{host}" for host in hosts}:
            raise Refused(403, "foreign-origin", message="Cross-origin requests are refused.")
        if self.headers.get("Sec-Fetch-Site", "same-origin") not in ("same-origin", "none"):
            raise Refused(403, "foreign-origin", message="Cross-site requests are refused.")
        if mutating:
            if self.headers.get("X-Pack-Studio") != "1":
                raise Refused(403, "missing-header", message="Mutating requests need the X-Pack-Studio header.")
            if self.headers.get("Content-Type", "").split(";")[0].strip().lower() != "application/json":
                raise Refused(415, "bad-content-type", message="Send application/json.")

    def body(self):
        if self.headers.get("Transfer-Encoding"):
            raise Refused(411, "length-required", message="Send a Content-Length.")
        try:
            length = int(self.headers.get("Content-Length", ""))
        except ValueError:
            raise Refused(411, "length-required", message="Send a Content-Length.") from None
        if length < 0 or length > MAX_BODY:
            raise Refused(413, "too-large", message="The request body is too large.")
        try:
            parsed = json.loads(self.rfile.read(length).decode("utf-8"))
        except (ValueError, UnicodeDecodeError):
            raise Refused(400, "bad-json", message="The body is not valid UTF-8 JSON.") from None
        if not isinstance(parsed, dict):
            raise Refused(400, "bad-json", message="The body must be a JSON object.")
        return parsed

    def handle_request(self, mutating):
        try:
            self.guard(mutating)
            url = urlsplit(self.path)
            query = {key: values[0] for key, values in parse_qs(url.query).items()}
            self.route(url.path, query)
        except Refused as refusal:
            if mutating or self.command not in ("GET", "HEAD"):
                self.close_connection = True   # an unread request body must not be parsed as the next request
            self.send(refusal.status, refusal.body)
        except (BrokenPipeError, ConnectionResetError):
            pass
        except Exception as error:   # noqa: BLE001 - last resort: never leak a traceback to the client
            sys.stderr.write(f"[pack-studio] {self.command} {self.path}: {error!r}\n")
            self.close_connection = True
            self.send(500, {"error": "internal", "message": "Unexpected server error; see the server log."})

    def do_GET(self):
        self.handle_request(False)

    do_HEAD = do_GET

    def do_PUT(self):
        self.handle_request(True)

    do_POST = do_PUT

    # --- routes ------------------------------------------------------------------------------------------------------

    def route(self, path, query):
        studio = self.server.studio
        if not path.startswith("/api/"):
            if self.command not in ("GET", "HEAD"):
                raise Refused(405, "method-not-allowed")
            return self.static(path)
        route = (self.command, path)
        if route == ("GET", "/api/info"):
            return self.send(200, {"packs": str(studio.root), "manifest": studio.manifest, "readOnly": studio.read_only,
                                   "engine": studio.engine_state(), "backups": str(studio.backups), "dsl": studio.vocabulary})
        if route == ("GET", "/api/files"):
            return self.send(200, {"files": studio.list_files()})
        if route == ("GET", "/api/file"):
            target = studio.existing(query.get("path"))
            data = target.read_bytes()
            try:
                text = data.decode("utf-8")
            except UnicodeDecodeError:
                raise Refused(422, "not-utf8", message="The file is not valid UTF-8.") from None
            return self.send(200, {**studio.describe(target, data), "text": text})
        if route == ("GET", "/api/engine"):
            return self.send(200, studio.engine_info())
        if route == ("POST", "/api/validate"):
            return self.send(200, studio.validate(studio.check_candidates(self.body().get("files"))))
        if route == ("PUT", "/api/file"):
            body = self.body()
            return self.send(200, studio.save([{"path": query.get("path"), "sha256": body.get("sha256"), "text": body.get("text")}]))
        if route == ("POST", "/api/save"):
            return self.send(200, studio.save(self.body().get("files")))
        raise Refused(404 if self.command in ("GET", "HEAD") else 405, "no-such-route")

    def static(self, path):
        relative = "index.html" if path == "/" else unquote(path).lstrip("/")
        parts = relative.split("/")
        if any(not SEGMENT.match(part) for part in parts):
            raise Refused(404, "not-found")
        target = Path(os.path.realpath(UI_ROOT.joinpath(*parts)))
        content_type = "text/plain; charset=utf-8" if target.name == "LICENSE" else STATIC_TYPES.get(target.suffix)
        if content_type is None or not target.is_file() or Path(os.path.realpath(UI_ROOT)) not in target.parents:
            raise Refused(404, "not-found")
        self.send(200, target.read_bytes(), content_type)


def main():
    parser = argparse.ArgumentParser(description="Pack Studio: UI and safe-save API for the GraphSimulator YAML packs.")
    parser.add_argument("--packs", default=str(REPO / "packs"), help="packs directory (default: the repository's packs/)")
    parser.add_argument("--manifest", default="simulator.yaml", help="root manifest inside the packs directory")
    parser.add_argument("--port", type=int, default=8790)
    parser.add_argument("--read-only", action="store_true", help="refuse every write")
    parser.add_argument("--no-engine", action="store_true", help="save without engine validation (reported as unvalidated)")
    parser.add_argument("--verbose", action="store_true", help="log every request")
    args = parser.parse_args()

    if not Path(args.packs).is_dir():
        parser.error(f"packs directory not found: {args.packs}")
    if not (UI_ROOT / "index.html").is_file():
        parser.error(f"UI not found: {UI_ROOT}")
    studio = Studio(args.packs, args.manifest, args.read_only, not args.no_engine)
    try:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    except OSError as error:
        sys.exit(f"pack-studio: cannot listen on 127.0.0.1:{args.port}: {error.strerror or error}")
    server.daemon_threads = True
    server.studio = studio
    server.verbose = args.verbose
    server.allowed_hosts = {f"127.0.0.1:{args.port}", f"localhost:{args.port}"}
    mode = "read-only" if args.read_only else f"engine {studio.engine_state()}"
    print(f"Pack Studio: http://127.0.0.1:{args.port}/  packs={studio.root}  ({mode})", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
