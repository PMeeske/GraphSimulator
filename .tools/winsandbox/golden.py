"""Golden image: an unattended Windows 11 Enterprise Evaluation install by dockur/windows, provisioned offline.

Network: the golden VM sits on its own docker --internal network with no egress sidecar at all, and the ISO comes from
the host (pre-downloaded + sha256-verified, bind-mounted read-only as /custom.iso), so neither the container nor the VM
can reach anything outside the host during the install. dnsmasq in the container gets --no-resolv (no upstream DNS).

    build(): stage /oem -> docker run (dockur) -> wait for C:\\ProgramData\\WinSandbox\\golden.done over the QEMU guest
             agent -> verify tools from the host -> power off -> record golden.json (versions, sizes, digests).
"""
import json
import os
import secrets
import shutil
import string
import subprocess
import time

import daemon
import downloads
from qga import QgaClient, QgaError

HERE = os.path.dirname(os.path.abspath(__file__))
PINS = json.load(open(os.path.join(HERE, "pins.json")))
IMAGE = PINS["images"]["windows"]["ref"]
STATE = daemon.STATE
GOLDEN = os.path.join(STATE, "golden")
STORAGE = os.path.join(GOLDEN, "storage")
OEM = os.path.join(GOLDEN, "oem")
SECRETS = os.path.join(GOLDEN, "secrets.json")
INFO = os.path.join(GOLDEN, "golden.json")
CONTAINER = "wsbx-golden"
NETWORK = "wsbx-golden-int"
ADMIN = "winsbx"
# role -> (pins.json name, expected Authenticode signer or None)
PAYLOAD = {"qemu_ga": ("qemu_ga", None), "node": ("node_msi", "OpenJS Foundation"), "az": ("az_msi", "Microsoft Corporation"),
           "innosetup": ("innosetup", "Pyrsys B.V."), "bundle_node": ("bundle_node_zip", None), "bundle_az": ("bundle_az_zip", None)}


def log(text):
    print(f"[golden {time.strftime('%H:%M:%S')}] {text}", flush=True)


def new_password(length=24):
    alphabet = string.ascii_letters + string.digits
    while True:
        pw = "".join(secrets.choice(alphabet) for _ in range(length - 2)) + secrets.choice("-_.") + secrets.choice(string.digits)
        if any(c.islower() for c in pw) and any(c.isupper() for c in pw):
            return pw


def write_secret(path, data):
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as handle:
        json.dump(data, handle)
    os.chmod(path, 0o600)


def read_secret(path):
    return json.load(open(path))


def crlf(src, dst):
    data = open(src, "rb").read().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
    open(dst, "wb").write(data)


def stage_oem():
    """C:\\OEM = install.bat + setup.ps1 + guest scripts + verified installers + manifest.json (host sha256 + signer)."""
    shutil.rmtree(OEM, ignore_errors=True)
    os.makedirs(OEM)
    crlf(os.path.join(HERE, "oem", "install.bat"), os.path.join(OEM, "install.bat"))
    for name in ("setup.ps1",):
        crlf(os.path.join(HERE, "oem", name), os.path.join(OEM, name))
    for name in ("agent.ps1", "sbx.ps1"):
        crlf(os.path.join(HERE, "guest", name), os.path.join(OEM, name))
    files = []
    for role, (pin, signer) in PAYLOAD.items():
        src = downloads.fetch(pin, quiet=True)
        ok, digest = downloads.verify(pin)
        if not ok:
            raise RuntimeError(f"{pin}: {digest}")
        name = PINS["files"][pin]["file"]
        os.link(src, os.path.join(OEM, name)) if os.stat(src).st_dev == os.stat(OEM).st_dev else shutil.copy2(src, os.path.join(OEM, name))
        files.append({"role": role, "file": name, "sha256": digest.split()[0], "signer": signer, "version": PINS["files"][pin]["version"]})
    json.dump({"files": files}, open(os.path.join(OEM, "manifest.json"), "w"), indent=2)
    return files


def container_state(name):
    out = daemon.docker("inspect", "--format", "{{.State.Status}} {{.State.ExitCode}}", name)
    return out.stdout.strip() if out.returncode == 0 else "absent"


def ensure_network(name, internal=True, subnet=None):
    if daemon.docker("network", "inspect", name).returncode == 0:
        return
    args = ["network", "create", "--driver", "bridge"]
    if internal:
        args.append("--internal")
    if subnet:
        args += ["--subnet", subnet]
    daemon.docker(*args, name, check=True)


def build(ram="8G", cores=8, disk="64G", timeout=7200, keep_container=False):
    daemon.start()
    if os.path.isfile(INFO):
        log(f"golden image already built: {INFO} (delete {GOLDEN} to rebuild)")
        return json.load(open(INFO))
    started = time.time()
    iso = downloads.fetch("windows_iso", quiet=True)
    ok, digest = downloads.verify("windows_iso")
    if not ok:
        raise RuntimeError(f"Windows ISO fails verification: {digest}")
    log(f"ISO verified: {os.path.basename(iso)} sha256={digest}")
    files = stage_oem()
    log(f"OEM folder staged: {[f['file'] for f in files]}")
    os.makedirs(STORAGE, exist_ok=True)
    if not os.path.isfile(SECRETS):
        write_secret(SECRETS, {"admin_user": ADMIN, "admin_password": new_password()})
    secret = read_secret(SECRETS)
    env_file = os.path.join(GOLDEN, "dockur.env")
    fd = os.open(env_file, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as handle:
        handle.write(f"USERNAME={secret['admin_user']}\nPASSWORD={secret['admin_password']}\n")
    ensure_network(NETWORK, internal=True)
    state = container_state(CONTAINER)
    if state.startswith("running"):
        log("golden container already running; waiting for it")
    else:
        if state != "absent":
            daemon.docker("rm", "-f", CONTAINER)
        args = ["run", "-d", "--name", CONTAINER, "--network", NETWORK, "--device", "/dev/kvm", "--device", "/dev/net/tun",
                "--cap-add", "NET_ADMIN", "--stop-timeout", "180",
                "-v", f"{STORAGE}:/storage", "-v", f"{OEM}:/oem:ro", "-v", f"{iso}:/custom.iso:ro",
                "--env-file", env_file,
                "-e", "VERSION=11e", "-e", "LANGUAGE=en-US", "-e", "REGION=de-DE", "-e", "KEYBOARD=de-DE",
                "-e", f"RAM_SIZE={ram}", "-e", f"CPU_CORES={cores}", "-e", f"DISK_SIZE={disk}",
                "-e", "QGA=/storage/qga.sock", "-e", "MONITOR=/storage/monitor.sock", "-e", "DNSMASQ_OPTS=--no-resolv",
                "-e", "SAMBA=N", "-e", "HOST=WSBX-GOLDEN", "-e", "LOG=Y", "-e", "REMOVE=Y",
                IMAGE]
        daemon.docker(*args, check=True)
        log(f"started {CONTAINER} (RAM {ram}, {cores} cores, disk {disk}) on --internal network {NETWORK}")
    os.remove(env_file)  # the container has it; the password stays only in the 0600 secrets file
    qga = QgaClient(os.path.join(STORAGE, "qga.sock"))
    deadline = started + timeout
    last_log = ""
    while time.time() < deadline:
        state = container_state(CONTAINER)
        if not state.startswith("running"):
            raise RuntimeError(f"golden container stopped ({state}); docker logs:\n" + daemon.docker("logs", "--tail", "60", CONTAINER).stdout[-4000:])
        logs = daemon.docker("logs", "--tail", "3", CONTAINER)
        tail = (logs.stdout + logs.stderr).strip().splitlines()[-1:] if logs.returncode == 0 else []
        if tail and tail[-1] != last_log:
            last_log = tail[-1]
            log(f"dockur: {last_log[:160]}")
        if os.path.exists(qga.path) and qga.ping(timeout=5):
            done = qga.try_read(r"C:\ProgramData\WinSandbox\golden.done")
            failed = qga.try_read(r"C:\ProgramData\WinSandbox\golden.failed")
            if failed:
                raise RuntimeError("golden setup.ps1 failed: " + failed.decode("utf-8", "replace")[-3000:])
            if done:
                log("golden.done seen")
                break
        time.sleep(20)
    else:
        raise RuntimeError(f"golden build did not finish within {timeout}s")

    info = json.loads(qga.read_file(r"C:\ProgramData\WinSandbox\golden.json").decode("utf-8-sig"))
    checks = verify_tools(qga)
    info["host_checks"] = checks
    log(f"verified from the host: {checks}")
    # Power off cleanly; dockur exits when QEMU exits.
    qga.shutdown("powerdown")
    for _ in range(120):
        if not container_state(CONTAINER).startswith("running"):
            break
        time.sleep(5)
    else:
        daemon.docker("stop", "-t", "180", CONTAINER)
    if not keep_container:
        daemon.docker("rm", "-f", CONTAINER)
    # Leftover install media in storage (dockur's rebuilt ISO) is not part of the golden disk.
    for name in os.listdir(STORAGE):
        if name.lower().endswith(".iso"):
            os.remove(os.path.join(STORAGE, name))
    disk_files = [n for n in os.listdir(STORAGE) if n.startswith("data.")]
    info["host"] = {
        "image": IMAGE, "iso": PINS["files"]["windows_iso"], "built": time.strftime("%Y-%m-%dT%H:%M:%S%z"), "minutes": round((time.time() - started) / 60, 1),
        "ram": ram, "cores": cores, "disk_files": disk_files,
        "files": {n: {"apparent": os.path.getsize(os.path.join(STORAGE, n)), "allocated": os.stat(os.path.join(STORAGE, n)).st_blocks * 512}
                  for n in sorted(os.listdir(STORAGE)) if os.path.isfile(os.path.join(STORAGE, n))},
        "payload": files,
    }
    json.dump(info, open(INFO, "w"), indent=2)
    log(f"golden image ready in {info['host']['minutes']} min: {INFO}")
    return info


def verify_tools(qga):
    script = r"""
$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine')
$o = [ordered]@{}
$o.node = (& node.exe --version).Trim()
$o.az = ((& az.cmd version --output json 2>$null | Out-String) | ConvertFrom-Json).'azure-cli'
$o.iscc = Test-Path "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
$o.qga = (Get-Service QEMU-GA).Status.ToString()
$o.uac = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System').EnableLUA
$o.wuauserv = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\wuauserv').Start
$o | ConvertTo-Json -Compress
"""
    code, out, err = qga.powershell(script, timeout=300)
    try:
        return json.loads(out.strip().splitlines()[-1])
    except (ValueError, IndexError):
        return {"error": f"exit {code}: {out[-500:]} {err[-500:]}"}


if __name__ == "__main__":
    import sys
    print(json.dumps(build(), indent=2) if len(sys.argv) < 2 or sys.argv[1] == "build" else __doc__)
