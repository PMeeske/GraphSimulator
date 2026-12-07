#!/usr/bin/env python3
"""Run the GraphSimulator CLI (built by build.py) with the repo's .NET 11 SDK: graphsim.py <args...>"""
import os
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DOTNET_ROOT = os.environ.get("DOTNET_ROOT", os.path.expanduser("~/.dotnet"))
env = dict(os.environ, DOTNET_ROOT=DOTNET_ROOT, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
dll = os.path.join(ROOT, "src/GraphSimulator.Cli/bin/Debug/net11.0/graphsim.dll")
sys.exit(subprocess.run([f"{DOTNET_ROOT}/dotnet", dll, *sys.argv[1:]], cwd=ROOT, env=env, timeout=600).returncode)
