#!/usr/bin/env python3
"""Capped build/test driver for GraphSimulator.

usage: build.py build|test|restore <project-or-sln> [max_errors] [extra dotnet args...]

Runs dotnet inside a transient systemd scope (MemoryMax=4G, no swap, TasksMax=256),
single node, no shared compiler server, then prints a de-duplicated error summary.
Full log: $TMPDIR/graphsim-<verb>.log
"""
import collections
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DOTNET_ROOT = os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))


def main() -> int:
    verb = sys.argv[1] if len(sys.argv) > 1 else "build"
    target = sys.argv[2] if len(sys.argv) > 2 else "GraphSimulator.slnx"
    max_errors = int(sys.argv[3]) if len(sys.argv) > 3 else 60
    extra = sys.argv[4:]

    env = dict(os.environ)
    env.update(
        DOTNET_ROOT=DOTNET_ROOT,
        PATH=f"{DOTNET_ROOT}:{env.get('PATH', '')}",
        DOTNET_CLI_TELEMETRY_OPTOUT="1",
        DOTNET_NOLOGO="1",
        MSBUILDDISABLENODEREUSE="1",
        DOTNET_gcServer="0",
    )
    cmd = [
        "systemd-run", "--user", "--scope", "-q",
        "-p", "MemoryMax=4G", "-p", "MemorySwapMax=0", "-p", "TasksMax=256",
        f"{DOTNET_ROOT}/dotnet", verb, target,
    ]
    if verb in ("build", "test"):
        cmd += ["-m:1", "/p:UseSharedCompilation=false", "/nodeReuse:false"]
    cmd += extra

    log_path = os.path.join(os.environ.get("TMPDIR", "/tmp"), f"graphsim-{verb}.log")
    scope = [
        "systemd-run", "--user", "--scope", "-q",
        "-p", "MemoryMax=4G", "-p", "MemorySwapMax=0", "-p", "TasksMax=256",
    ]
    output = ""
    if verb == "test":
        # Microsoft.Testing.Platform `dotnet test` takes no MSBuild node switches: build capped first, then run --no-build.
        build = subprocess.run(
            scope + [f"{DOTNET_ROOT}/dotnet", "build", target, "-m:1", "/p:UseSharedCompilation=false", "/nodeReuse:false"],
            cwd=ROOT, env=env, capture_output=True, text=True)
        output = build.stdout + build.stderr
        if build.returncode == 0:
            cmd = scope + [f"{DOTNET_ROOT}/dotnet", "test", "--project", target, "--no-build"] + extra
            proc = subprocess.run(cmd, cwd=ROOT, env=env, capture_output=True, text=True)
            output += proc.stdout + proc.stderr
        else:
            proc = build
    else:
        proc = subprocess.run(cmd, cwd=ROOT, env=env, capture_output=True, text=True)
        output = proc.stdout + proc.stderr
    with open(log_path, "w", encoding="utf-8") as handle:
        handle.write(output)

    diag = re.compile(r"^(?P<file>[^(\s][^(]*)\((?P<line>\d+),(?P<col>\d+)\): (?P<kind>error|warning) (?P<code>[A-Z]+\d+): (?P<msg>.*?)(?: \[[^\]]+\])?$")
    seen = set()
    rows = []
    for line in output.splitlines():
        match = diag.match(line.strip())
        if not match:
            continue
        key = (match["file"], match["line"], match["code"], match["msg"])
        if key in seen:
            continue
        seen.add(key)
        rows.append(match)

    counts = collections.Counter(f"{m['kind']} {m['code']}" for m in rows)
    print(f"exit={proc.returncode} diagnostics={len(rows)} log={log_path}")
    for code, count in counts.most_common():
        print(f"  {count:4d} {code}")
    for match in rows[:max_errors]:
        file = match["file"].replace(ROOT + "/", "")
        file = re.sub(r"^src/GraphSimulator\.Core/", "", file)
        print(f"{file}:{match['line']} {match['code']} {match['msg'][:220]}")

    if verb == "test" or (proc.returncode != 0 and not rows):
        tail = [l for l in output.splitlines() if l.strip()][-40:]
        print("--- tail ---")
        print("\n".join(tail))
    return proc.returncode


if __name__ == "__main__":
    sys.exit(main())
