"""Scaffold the GraphSimulator solution with the exact CLI commands documented in README.md."""
import os, subprocess, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
env = dict(os.environ)
env.update({
    "DOTNET_ROOT": os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")),
    "PATH": os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet")) + ":" + env.get("PATH", ""),
    "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
    "DOTNET_NOLOGO": "1",
    "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
})

COMMANDS = [
    "dotnet new globaljson --sdk-version 11.0.100 --roll-forward latestFeature --force",
    "dotnet new sln -n GraphSimulator",
    "dotnet new classlib -n GraphSimulator.Core -o src/GraphSimulator.Core -f net11.0",
    "dotnet new classlib -n GraphSimulator.DevProxyPlugin -o src/GraphSimulator.DevProxyPlugin -f net11.0",
    "dotnet new console -n GraphSimulator.Agent -o samples/GraphSimulator.Agent -f net11.0",
    "dotnet new xunit -n GraphSimulator.Tests -o tests/GraphSimulator.Tests -f net11.0",
    "dotnet sln add src/GraphSimulator.Core src/GraphSimulator.DevProxyPlugin samples/GraphSimulator.Agent tests/GraphSimulator.Tests",
    "dotnet reference add src/GraphSimulator.Core --project src/GraphSimulator.DevProxyPlugin",
    "dotnet reference add src/GraphSimulator.Core --project tests/GraphSimulator.Tests",
    "dotnet package add DevProxy.Abstractions --version 4.1.0-beta.2 --project src/GraphSimulator.DevProxyPlugin",
    "dotnet package add Microsoft.Agents.AI.OpenAI --version 1.28.0 --project samples/GraphSimulator.Agent",
    "dotnet package add Microsoft.Graph --version 6.12.0 --project samples/GraphSimulator.Agent",
]

for cmd in COMMANDS:
    print(f"$ {cmd}", flush=True)
    r = subprocess.run(cmd.split(), cwd=ROOT, env=env, capture_output=True, text=True, timeout=600)
    out = (r.stdout + r.stderr).strip()
    print(out[-1500:])
    print(f"-> exit {r.returncode}\n", flush=True)
    if r.returncode != 0:
        sys.exit(r.returncode)

for d in ["src/GraphSimulator.Core", "src/GraphSimulator.DevProxyPlugin", "samples/GraphSimulator.Agent", "tests/GraphSimulator.Tests"]:
    for f in sorted(os.listdir(os.path.join(ROOT, d))):
        print(d, f)
print(open(os.path.join(ROOT, "tests/GraphSimulator.Tests/GraphSimulator.Tests.csproj")).read())
print(open(os.path.join(ROOT, "global.json")).read())
