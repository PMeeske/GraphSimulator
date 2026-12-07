#!/usr/bin/env python3
"""Cross-feature Graph e2e suite runner.

usage: python3 tests/e2e/run.py [--devproxy] [--only f1,f2] [--list] [--work DIR]
  default   graphsim serve (loopback HTTP, fresh state)
  --devproxy the real Dev Proxy + GraphSimulatorPlugin (isolated HOME, TLS pinned to its exported root)
Each run starts from a fresh simulator, runs every feature module in features/ (or --only), then asserts suite-wide
invariants: no 5xx anywhere, and a clean simulator/Dev Proxy log. Report: <work>/report.json. Prints ALL OK or failures.
"""
import importlib
import json
import os
import pkgutil
import shutil
import socket
import subprocess
import sys
import time
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "..", ".tools"))
import harness  # noqa: E402

ROOT = harness.ROOT
DOTNET_ROOT = os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
CLI = os.path.join(ROOT, "src", "GraphSimulator.Cli", "bin", "Debug", "net11.0", "graphsim.dll")


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def stop(proc):
    import signal
    if proc and proc.poll() is None:
        try:
            os.killpg(proc.pid, signal.SIGTERM)
            proc.wait(timeout=15)
        except (ProcessLookupError, subprocess.TimeoutExpired):
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass


def start_serve(work):
    port = free_port()
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(DOTNET_ROOT=DOTNET_ROOT, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
    log = os.path.join(work, "graphsim.log")
    proc = subprocess.Popen([f"{DOTNET_ROOT}/dotnet", CLI, "serve", "--port", str(port), "--manifest", os.path.join(ROOT, "packs", "simulator.yaml")],
                            cwd=ROOT, env=env, stdin=subprocess.DEVNULL, stdout=open(log, "w"), stderr=subprocess.STDOUT, start_new_session=True)
    deadline = time.time() + 120
    while time.time() < deadline and proc.poll() is None:
        try:
            with socket.create_connection(("localhost", port), timeout=1):
                return proc, harness.DirectTransport(port), log
        except OSError:
            time.sleep(0.3)
    return proc, None, log


def start_devproxy(work):
    import teams_web_check as twc  # shared launcher: isolated HOME, asSystemProxy false, root cert export
    twc.WORK = work
    log = os.path.join(work, "devproxy.log")
    proc, port, pem = twc.start_devproxy(log)
    return proc, (harness.ProxyTransport(port, pem) if port and pem else None), log


def features():
    package = os.path.join(HERE, "features")
    names = sorted(m.name for m in pkgutil.iter_modules([package]) if not m.name.startswith("_"))
    order = ["identity", "directory", "mail", "calendar", "contacts", "files", "sites", "tasks", "teams", "search", "copilot",
             "workiq", "odata", "azure"]
    names.sort(key=lambda n: (order.index(n) if n in order else len(order), n))
    return names


def main():
    sys.path.insert(0, os.path.join(HERE, "features"))
    if "--list" in sys.argv:
        for name in features():
            module = importlib.import_module(name)
            print(f"{name:10} {getattr(module, 'TITLE', '')}")
        return 0
    devproxy = "--devproxy" in sys.argv
    only = [n for n in (arg("--only") or "").split(",") if n]
    work = arg("--work") or os.path.join(os.environ.get("TMPDIR", "/tmp"), f"graph-e2e-{'devproxy' if devproxy else 'direct'}" +
                                         (f"-{'-'.join(only)}" if only else ""))
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    proc, transport, log = (start_devproxy if devproxy else start_serve)(work)
    ctx = harness.Ctx(transport) if transport else None
    started = time.time()
    try:
        if not transport:
            print(f"FAIL backend did not start (log: {log})")
            return 1
        print(f"note mode={transport.mode} work={work}", flush=True)
        for name in features():
            if only and name not in only:
                continue
            module = importlib.import_module(name)
            ctx.feature = name
            print(f"\n=== {name}: {getattr(module, 'TITLE', '')}", flush=True)
            t0 = time.time()
            try:
                module.run(ctx)
            except Exception as error:  # noqa: BLE001 - a crashed scenario is one failure; continue with the next feature
                ctx.check("scenario completed without exceptions", False, f"{type(error).__name__}: {error}\n{traceback.format_exc()[-1500:]}")
            ctx.note(f"{time.time() - t0:.1f}s")

        ctx.feature = "suite"
        server_errors = [(m, u, s) for m, u, s in transport.log if s >= 500]
        ctx.check("no 5xx responses across the run", not server_errors, server_errors[:10])
        time.sleep(0.5)
        text = open(log, encoding="utf-8", errors="replace").read() if os.path.isfile(log) else ""
        bad = [line for line in text.splitlines() if ("Unhandled" in line or "Exception" in line or " fail:" in line.lower())]
        ctx.check(f"{'Dev Proxy' if devproxy else 'graphsim'} log has no exceptions", not bad, bad[:5])
        if devproxy:
            ctx.check("Dev Proxy log shows the plugin loaded", "GraphSimulator" in text, log)
    finally:
        stop(proc)
    results = ctx.results
    failed = [r for r in results if not r[2]]
    per = {}
    for feature, _, ok, _ in results:
        p = per.setdefault(feature, [0, 0])
        p[0 if ok else 1] += 1
    with open(os.path.join(work, "report.json"), "w", encoding="utf-8") as handle:
        json.dump({"mode": transport.mode, "seconds": round(time.time() - started, 1), "requests": len(transport.log),
                   "features": {f: {"passed": p, "failed": q} for f, (p, q) in per.items()},
                   "failures": [{"feature": f, "check": n, "detail": d} for f, n, ok, d in failed],
                   "gaps": [{"feature": f, "gap": g} for f, g in ctx.gaps]}, handle, indent=2)
    print(f"\n{'feature':10} passed failed")
    for feature, (p, q) in per.items():
        print(f"{feature:10} {p:6} {q:6}")
    print(f"\nmode={transport.mode} requests={len(transport.log)} gaps={len(ctx.gaps)} report={work}/report.json")
    print("ALL OK" if not failed else f"{len(failed)} FAILURE(S): {[f'{f}: {n}' for f, n, _, _ in failed][:40]}")
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
