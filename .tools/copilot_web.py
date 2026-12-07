#!/usr/bin/env python3
"""Copilot agent chat gateway: serves ui/copilot-web/ and forwards simulated Microsoft cloud traffic.

The same gateway as .tools/teams_web.py (same origin for the browser, loopback only, no CORS, TLS pinned to the Dev
Proxy root in --proxy mode) with the hosts the agent chat talks to:
  login.microsoftonline.com                    sign-in (authorization code + PKCE, public client)
  api.powerplatform.com                        the environments the person can use
  <org>.crm*.dynamics.com                      the agents in an environment (Dataverse: bots)
  <env>.environment.api.powerplatform.com      the conversation with an agent (Copilot Studio)
  api.powerapps.com, *.consent.azure-apim.net  "Connect": the person's own connection for a tool
  graph.microsoft.com                          the signed-in person

usage: copilot_web.py (--target URL | --proxy URL --ca PEM) [--port 5491] [--timeout 180] [--verbose]
       python3 .tools/graphsim.py serve --port 5480 &   then   python3 .tools/copilot_web.py --target http://localhost:5480
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import teams_web  # noqa: E402

UI = os.path.join(teams_web.ROOT, "ui", "copilot-web")
HOSTS = ["api.powerplatform.com", "*.environment.api.powerplatform.com", "*.dynamics.com", "api.powerapps.com", "*.consent.azure-apim.net"]


def arguments(argv):
    out = list(argv)
    if "--root" not in out:
        out += ["--root", UI]
    if "--port" not in out:
        out += ["--port", "5491"]
    if "--timeout" not in out:
        out += ["--timeout", "180"]   # a turn waits for the person's PC: up to 90 s in the agent's flow
    for host in HOSTS:
        out += ["--allow-host", host]
    return out


if __name__ == "__main__":
    teams_web.__doc__ = __doc__
    sys.argv = [sys.argv[0], *arguments(sys.argv[1:])]
    sys.exit(teams_web.main(name="copilot-web"))
