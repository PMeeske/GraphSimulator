"""Rootless Docker for the Windows sandboxes, run as a plain user process (no systemd unit, no docker group, no sudo).

The daemon is the stock /usr/bin/dockerd-rootless.sh (RootlessKit + dockerd) with:
  * its own XDG_RUNTIME_DIR  (/run/user/<uid>/graphsim-winsandbox): socket, RootlessKit state, containerd, exec root;
  * its own data root        (~/.local/share/graphsim-winsandbox/docker) and daemon.json;
  * network driver gvisor-tap-vsock (slirp4netns/pasta are not installed) with the builtin port driver;
  * host loopback reachable from containers through the RootlessKit gateway (10.0.2.2), because the egress sidecar
    must reach Dev Proxy, which keeps listening on 127.0.0.1 only. Sandboxes themselves sit on --internal networks
    and cannot reach that gateway.
The system (rootful) Docker daemon is never contacted: every call goes to DOCKER_HOST=unix://<our socket>.

    python3 daemon.py start|stop|status|smoke
"""
import json
import os
import signal
import subprocess
import sys
import time

UID = os.getuid()
STATE = os.environ.get("WINSANDBOX_STATE", os.path.expanduser("~/.local/share/graphsim-winsandbox"))
RUNTIME = os.environ.get("WINSANDBOX_RUNTIME", f"/run/user/{UID}/graphsim-winsandbox")
DATA_ROOT = os.path.join(STATE, "docker")
DAEMON_DIR = os.path.join(STATE, "daemon")
SOCKET = os.path.join(RUNTIME, "docker.sock")
DOCKER_HOST = f"unix://{SOCKET}"
PIDFILE = os.path.join(DAEMON_DIR, "rootlesskit.pid")
LOG = os.path.join(DAEMON_DIR, "dockerd.log")
CONFIG = os.path.join(DAEMON_DIR, "daemon.json")
# Address pool for our networks: away from RootlessKit (10.0.2.0/24), dockur's VM NAT (20.20.20.0/24) and the host LANs.
POOL = {"base": "10.231.0.0/16", "size": 24}
GATEWAY = "10.0.2.2"  # RootlessKit's view of the host loopback (DISABLE_HOST_LOOPBACK=false)


def docker_env():
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy") and k not in ("DOCKER_CONTEXT", "DOCKER_CONFIG")}
    env["DOCKER_HOST"] = DOCKER_HOST
    env["DOCKER_CONFIG"] = os.path.join(DAEMON_DIR, "client")  # never the user's ~/.docker (no stray credentials/contexts)
    return env


def docker(*args, check=False, timeout=600, capture=True, input=None):
    """Run the docker CLI against OUR daemon. Returns CompletedProcess (text)."""
    proc = subprocess.run(["docker", *args], env=docker_env(), capture_output=capture, text=True, timeout=timeout, input=input)
    if check and proc.returncode != 0:
        raise RuntimeError(f"docker {' '.join(args[:3])} failed ({proc.returncode}): {(proc.stderr or proc.stdout or '').strip()[-800:]}")
    return proc


def _pid():
    try:
        pid = int(open(PIDFILE).read().strip())
        os.kill(pid, 0)
        cmdline = open(f"/proc/{pid}/cmdline", "rb").read().decode(errors="replace")
        return pid if "rootlesskit" in cmdline or "dockerd-rootless" in cmdline else None
    except (OSError, ValueError):
        return None


def running():
    if not _pid() or not os.path.exists(SOCKET):
        return False
    try:
        return docker("version", "--format", "{{.Server.Version}}", timeout=20).returncode == 0
    except subprocess.TimeoutExpired:
        return False


def start(wait=120):
    if running():
        return True
    os.makedirs(DATA_ROOT, exist_ok=True)
    os.makedirs(DAEMON_DIR, exist_ok=True)
    os.makedirs(os.path.join(DAEMON_DIR, "client"), exist_ok=True)
    os.makedirs(RUNTIME, mode=0o700, exist_ok=True)
    os.chmod(RUNTIME, 0o700)
    with open(CONFIG, "w") as handle:
        json.dump({
            "data-root": DATA_ROOT,
            "exec-root": os.path.join(RUNTIME, "exec"),
            "pidfile": os.path.join(RUNTIME, "dockerd.pid"),
            "hosts": [DOCKER_HOST],
            "default-address-pools": [POOL],
            "log-driver": "json-file",
            "log-opts": {"max-size": "20m", "max-file": "3"},
            "features": {"buildkit": True},
            "ip-forward": True,
            "iptables": True,
            # br_netfilter is not loaded on this host (loading it needs root), so the userland proxy stays on. Network
            # isolation of --internal networks is routed-traffic filtering and does not depend on br_netfilter.
        }, handle, indent=2)
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(
        XDG_RUNTIME_DIR=RUNTIME,
        DOCKERD_ROOTLESS_ROOTLESSKIT_NET="gvisor-tap-vsock",
        DOCKERD_ROOTLESS_ROOTLESSKIT_PORT_DRIVER="builtin",
        DOCKERD_ROOTLESS_ROOTLESSKIT_DISABLE_HOST_LOOPBACK="false",
        DOCKERD_ROOTLESS_ROOTLESSKIT_STATE_DIR=os.path.join(RUNTIME, "rootlesskit"),
    )
    env.pop("DOCKER_HOST", None)
    log = open(LOG, "a")
    log.write(f"\n==== start {time.strftime('%Y-%m-%d %H:%M:%S')} ====\n")
    log.flush()
    proc = subprocess.Popen(["/usr/bin/dockerd-rootless.sh", "--config-file", CONFIG], env=env, stdin=subprocess.DEVNULL,
                            stdout=log, stderr=subprocess.STDOUT, start_new_session=True, cwd=DAEMON_DIR)
    with open(PIDFILE, "w") as handle:
        handle.write(str(proc.pid))
    deadline = time.time() + wait
    while time.time() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"rootless dockerd exited with {proc.returncode}; see {LOG}:\n" + tail(LOG, 40))
        if os.path.exists(SOCKET) and running():
            return True
        time.sleep(1)
    raise RuntimeError(f"rootless dockerd did not come up within {wait}s; see {LOG}:\n" + tail(LOG, 40))


def stop(timeout=60):
    pid = _pid()
    if not pid:
        return True
    try:
        os.kill(pid, signal.SIGTERM)
    except ProcessLookupError:
        return True
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            os.kill(pid, 0)
        except ProcessLookupError:
            break
        time.sleep(0.5)
    else:
        try:
            os.killpg(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    try:
        os.remove(PIDFILE)
    except OSError:
        pass
    return True


def tail(path, lines=30):
    try:
        return "".join(open(path, errors="replace").readlines()[-lines:])
    except OSError:
        return ""


def status():
    info = {"running": running(), "pid": _pid(), "docker_host": DOCKER_HOST, "data_root": DATA_ROOT, "log": LOG}
    if info["running"]:
        out = docker("info", "--format", "{{json .}}", timeout=30)
        try:
            data = json.loads(out.stdout)
            info.update(server=data.get("ServerVersion"), rootless="rootless" in json.dumps(data.get("SecurityOptions", [])),
                        cgroup=data.get("CgroupVersion"), driver=data.get("Driver"), containers=data.get("Containers"),
                        images=data.get("Images"))
        except ValueError:
            pass
    return info


def smoke(image):
    """docker run --rm <tiny pinned image>: proves pull + run + rm on the rootless daemon."""
    start()
    out = docker("run", "--rm", "--network", "none", image, timeout=300)
    return out.returncode, (out.stdout + out.stderr).strip()


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) > 1 else "status"
    if cmd == "start":
        start()
        print(json.dumps(status(), indent=2))
    elif cmd == "stop":
        stop()
        print(json.dumps(status(), indent=2))
    elif cmd == "status":
        print(json.dumps(status(), indent=2))
    elif cmd == "smoke":
        image = os.environ.get("WINSANDBOX_SMOKE_IMAGE", "hello-world@sha256:1e4c05b897a751332ce85c7e9449da2d93514ea2dea6dbb0e2753c9e949b2bfa")
        code, text = smoke(image)
        print(json.dumps({"code": code, "output": text, "image": image}, indent=2))
    else:
        print(__doc__)
        sys.exit(2)
