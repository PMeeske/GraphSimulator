"""End-to-end smoke for the Windows sandbox backend (.tools/winsandbox).

A real executable smoke, not a stub: it makes sure the golden image exists, clones one sandbox from it, checks the
installed toolchain (Node 22, Azure CLI 2.94), runs jobs in both shells (cmd and PowerShell) and checks the hard fence from inside Windows: no public address is
reachable and public names do not resolve. It prints one JSON document; a failed check raises (exit 1).

The simulator leg (az sign-in inside the guest through Dev Proxy + GraphSimulator) is not part of this smoke: it needs
a simulator the guest can reach and per-guest routing to it.

usage: WINSANDBOX_DEVPROXY_PEM=<a Dev Proxy root .pem> python3 tests/winsandbox/smoke.py
env:   WINSANDBOX_SMOKE_NAME (smoke), WINSANDBOX_PERSONA (smoke), WINSANDBOX_ROLE (user),
       WINSANDBOX_PROXY_URL (http://10.0.2.2:3128), WINSANDBOX_KEEP=1 keeps the sandbox (default: destroyed again)
"""
from __future__ import annotations

import json
import os
import sys
import tempfile

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(REPO, ".tools", "winsandbox"))

import sandbox  # noqa: E402

GUEST_SCRIPT = r"C:\Users\Public\winsandbox-smoke-fence.ps1"

# Runs as a file in the guest (a job travels as a file, never as command text). `$host` is reserved in PowerShell, so
# the loop variable has another name; the innermost exception says why a connection failed.
FENCE_PS1 = r"""$ErrorActionPreference = 'Continue'
foreach ($target in '1.1.1.1', '8.8.8.8') {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $client.Connect($target, 443)
        Write-Output ('CONNECTED ' + $target)
    } catch {
        $inner = $_.Exception
        while ($inner.InnerException) { $inner = $inner.InnerException }
        Write-Output ('BLOCKED ' + $target + ' ' + $inner.GetType().Name)
    } finally {
        $client.Close()
    }
}
try {
    Resolve-DnsName graph.microsoft.com -DnsOnly -ErrorAction Stop | Out-Null
    Write-Output 'DNS_OK'
} catch {
    Write-Output ('DNSBLOCKED ' + $_.Exception.GetType().Name)
}
"""


def text_of(result):
    return result.get("stdout") or result.get("raw_stdout") or ""


def public(result):
    """A job result without the agent's own transcript."""
    return {key: value for key, value in result.items() if key not in ("agent_stdout", "agent_stderr")}


def run():
    out = {"steps": [], "warnings": []}
    sandbox.golden.build(timeout=7200)
    out["steps"].append("golden-built")

    name = os.environ.get("WINSANDBOX_SMOKE_NAME", "smoke")
    role = os.environ.get("WINSANDBOX_ROLE", "user")
    persona = os.environ.get("WINSANDBOX_PERSONA", "smoke")
    sbox = sandbox.WindowsSandbox(name, persona={"user": persona, "display": persona, "role": role}, role=role,
                                  proxy_url=os.environ.get("WINSANDBOX_PROXY_URL", "http://10.0.2.2:3128"),
                                  root_cert_path=os.environ.get("WINSANDBOX_DEVPROXY_PEM"))
    try:
        sbox.start(timeout=5400)
        out["steps"].append(f"sandbox-started:{name}")

        # Toolchain.
        node = sbox.run(r"node --version", timeout=180)
        az = sbox.run(r"az version --output json", timeout=300)
        out["node"] = public(node)
        try:
            out["az"] = json.loads(text_of(az) or "{}")
        except ValueError:
            out["az"] = {}
        if node["exit_code"] != 0:
            raise RuntimeError(f"node check failed: {public(node)}")
        if not text_of(node).strip().startswith("v22."):
            raise RuntimeError(f"unexpected node version: {text_of(node)!r}")
        azure_cli = out["az"].get("azure-cli")
        if not str(azure_cli).startswith("2.94."):
            raise RuntimeError(f"unexpected az version: {azure_cli!r} ({public(az)})")
        out["steps"].append("toolchain-ok")

        # Both job shells: output, error output and the exit code come back, also when the command ends the shell
        # itself ('exit 7') or throws.
        checks = [
            ("cmd", "echo out-line& echo err-line 1>&2& exit /b 3", 3, "out-line", "err-line"),
            ("powershell", "Write-Output ('user=' + [Environment]::UserName); [Console]::Error.WriteLine('err-line'); exit 7",
             7, f"user={persona}", "err-line"),
            ("powershell", "Write-Output 'before'; throw 'boom'", 1, "before", "boom"),
            ("powershell", "Write-Output 'Übersicht'", 0, "Übersicht", ""),
        ]
        out["shells"] = []
        for shell, command, code, in_stdout, in_stderr in checks:
            result = sbox.run(command, timeout=180, shell=shell)
            if (result.get("exit_code") != code or in_stdout not in result.get("stdout", "")
                    or in_stderr not in result.get("stderr", "") or "agent_error" in result):
                raise RuntimeError(f"{shell} job {command!r}: expected exit {code}, {in_stdout!r} on stdout and "
                                   f"{in_stderr!r} on stderr, got {public(result)}")
            out["shells"].append(f"{shell} exit {code}")
        out["steps"].append("shells-ok")

        # The fence, seen from inside Windows.
        with tempfile.NamedTemporaryFile("w", suffix=".ps1", delete=False, encoding="utf-8", newline="\r\n") as handle:
            handle.write(FENCE_PS1)
        try:
            sbox.put(handle.name, GUEST_SCRIPT)
        finally:
            os.remove(handle.name)
        fence = sbox.run(rf"powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {GUEST_SCRIPT}",
                         timeout=300, shell="cmd")
        seen = [line.strip() for line in text_of(fence).splitlines() if line.strip()]
        out["fence"] = seen
        blocked = [line for line in seen if line.startswith("BLOCKED ")]
        if any(line.startswith("CONNECTED") for line in seen) or len(blocked) != 2:
            raise RuntimeError(f"fence: a public address is reachable from the guest, or the probe did not run: {public(fence)}")
        if not all(line.endswith("SocketException") for line in blocked):
            raise RuntimeError(f"fence: the probe failed for another reason than the network: {seen}")
        if "DNS_OK" in seen or not any(line.startswith("DNSBLOCKED") for line in seen):
            raise RuntimeError(f"fence: a public name resolves inside the guest: {seen}")
        out["steps"].append("fence-ok")
    finally:
        if os.environ.get("WINSANDBOX_KEEP") == "1":
            out["warnings"].append(f"sandbox {name} kept (WINSANDBOX_KEEP=1)")
        else:
            sbox.destroy()
            out["steps"].append("sandbox-destroyed")
    return out


if __name__ == "__main__":
    print(json.dumps(run(), indent=2))
