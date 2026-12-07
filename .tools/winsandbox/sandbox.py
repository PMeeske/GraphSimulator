"""Per-persona Windows sandboxes backed by the golden dockur/windows image.

Host side responsibilities:
- clone the golden storage sparsely (reflink when available);
- start a dockur/windows container on an internal network;
- stage the Dev Proxy root cert into the guest and apply proxy / trust settings;
- run commands as the sandbox's Windows user through a one-shot scheduled task inside the guest; the account's
  password reaches the guest as a file over the agent's file channel, never as command text;
- copy files in/out over the QEMU guest agent socket.

The guest itself never needs inbound networking for control.
"""
import base64
import hashlib
import json
import os
import secrets
import shutil
import subprocess
import sys
import time

import daemon
import downloads
import golden
from qga import QgaClient, _clean_clixml

HERE = os.path.dirname(os.path.abspath(__file__))
STATE = daemon.STATE
ROOT = os.path.join(STATE, "sandboxes")
PIN = json.load(open(os.path.join(HERE, "pins.json")))
IMAGE = PIN["images"]["windows"]["ref"]
GUEST_ROOT = r"C:\ProgramData\WinSandbox"
POWERSHELL = r"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"


def _safe_name(name):
    if not name or any(c not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_" for c in name):
        raise ValueError(f"bad sandbox name: {name!r}")
    return name


def _log(msg):
    print(f"[winsandbox] {msg}", flush=True)


def _ensure_dir(path):
    os.makedirs(path, exist_ok=True)
    return path


def _copy_sparse(src, dst):
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    if os.path.exists(dst):
        os.remove(dst)
    try:
        subprocess.run(["cp", "--reflink=auto", "--sparse=always", src, dst], check=True)
    except Exception:
        shutil.copy2(src, dst)


def _rand_pw(length=24):
    alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"
    return "".join(secrets.choice(alphabet) for _ in range(length - 2)) + secrets.choice("-_.") + secrets.choice("89")


def _docker(*args, check=False, timeout=600):
    return daemon.docker(*args, check=check, timeout=timeout)


def _state_dir(name):
    return _ensure_dir(os.path.join(ROOT, _safe_name(name)))


def _load_golden():
    info_path = os.path.join(golden.GOLDEN, "golden.json")
    if not os.path.isfile(info_path):
        return golden.build()
    return json.load(open(info_path))


def _find_disk(storage_dir):
    entries = sorted(n for n in os.listdir(storage_dir) if n.startswith("data."))
    if not entries:
        raise RuntimeError(f"no data.* file in {storage_dir}")
    return entries[0]


def _make_network(net_name):
    if _docker("network", "inspect", net_name).returncode == 0:
        return net_name
    _docker("network", "create", "--driver", "bridge", "--internal", net_name, check=True)
    return net_name


def _sandbox_paths(name):
    base = _state_dir(name)
    return {
        "base": base,
        "storage": _ensure_dir(os.path.join(base, "storage")),
        "job": _ensure_dir(os.path.join(base, "jobs")),
        "secrets": _ensure_dir(os.path.join(base, "secrets")),
        "logs": _ensure_dir(os.path.join(base, "logs")),
    }


class WindowsSandbox:
    def __init__(self, name, persona=None, role="user", proxy_url="http://10.0.2.2:3128", root_cert_path=None):
        self.name = _safe_name(name)
        self.persona = persona or {"user": name.lower(), "display": name, "role": role}
        if isinstance(self.persona, str):
            self.persona = {"user": self.persona, "display": self.persona, "role": role}
        self.role = role
        self.proxy_url = proxy_url
        self.root_cert_path = root_cert_path
        self.paths = _sandbox_paths(self.name)
        self.container = f"wsbx-{self.name}"
        self.network = f"wsbx-{self.name}-int"
        self.password_file = os.path.join(self.paths["secrets"], "windows-password.json")
        self.result_file = os.path.join(self.paths["secrets"], "persona.json")
        self.qga = None
        self.disk_file = None
        self._info = None
        self._scripts_pushed = False

    # ---------------------------------------------------------- lifecycle
    def start(self, timeout=3600):
        daemon.start()
        _load_golden()
        if os.path.isfile(self.password_file):
            secret = json.load(open(self.password_file))
        else:
            secret = {"user": self.persona["user"], "password": _rand_pw(), "role": self.role}
            json.dump(secret, open(self.password_file, "w"), indent=2)
            os.chmod(self.password_file, 0o600)
        info = _load_golden()
        golden_storage = golden.STORAGE
        disk = _find_disk(golden_storage)
        self.disk_file = os.path.join(self.paths["storage"], disk)
        for name in os.listdir(golden_storage):
            if name in {"qga.sock", "qga.sock.lock"}:
                continue
            src = os.path.join(golden_storage, name)
            dst = os.path.join(self.paths["storage"], name)
            if os.path.isfile(src) and not os.path.exists(dst):
                _copy_sparse(src, dst)
        _make_network(self.network)
        inspect = _docker("inspect", "--format", "{{.State.Running}}", self.container)
        if inspect.returncode == 0 and inspect.stdout.strip() == 'true':
            pass
        else:
            if _docker("inspect", self.container).returncode == 0:
                _docker("rm", "-f", self.container)
            root_cert = self._ensure_root_cert()
            env_file = os.path.join(self.paths["secrets"], "dockur.env")
            with open(env_file, "w") as handle:
                handle.write(f"USERNAME={secret['user']}\nPASSWORD={secret['password']}\n")
            os.chmod(env_file, 0o600)
            args = ["run", "-d", "--name", self.container, "--network", self.network,
                    "--device", "/dev/kvm", "--device", "/dev/net/tun", "--cap-add", "NET_ADMIN",
                    "--stop-timeout", "180",
                    "-v", f"{self.paths['storage']}:/storage", "-v", f"{env_file}:/run/winsbx.env:ro",
                    "-e", "VERSION=11e", "-e", "LANGUAGE=en-US", "-e", "REGION=de-DE", "-e", "KEYBOARD=de-DE",
                    "-e", "RAM_SIZE=8G", "-e", "CPU_CORES=4", "-e", "DISK_SIZE=64G", "-e", "QGA=/storage/qga.sock",
                    "-e", "MONITOR=/storage/monitor.sock", "-e", "DNSMASQ_OPTS=--no-resolv", "-e", "SAMBA=N",
                    "-e", "HOST=WSBX", "-e", "LOG=Y", "-e", "REMOVE=Y", IMAGE]
            _docker(*args, check=True)
            os.remove(env_file)
            self.qga = QgaClient(os.path.join(self.paths["storage"], "qga.sock"))
            deadline = time.time() + timeout
            while time.time() < deadline:
                if not self.qga.ping(timeout=5):
                    time.sleep(10)
                    continue
                if self._bootstrapped():
                    break
                time.sleep(20)
            else:
                raise RuntimeError("sandbox did not bootstrap in time")
            self._info = self._bootstrap_persona(root_cert, secret)
            if not self._info.get("signed_in"):
                self._sign_in(secret["user"])
            self._wait_console()
        return self

    def stop(self):
        try:
            _docker("stop", "-t", "60", self.container)
        except Exception:
            pass
        return True

    def destroy(self):
        self.stop()
        try:
            _docker("rm", "-f", self.container)
        except Exception:
            pass
        shutil.rmtree(self.paths["base"], ignore_errors=True)
        return True

    def status(self):
        return {
            "name": self.name,
            "container": self.container,
            "running": _docker("inspect", "--format", "{{.State.Running}}", self.container).stdout.strip() == 'true',
            "paths": self.paths,
            "disk": self.disk_file,
        }

    # ---------------------------------------------------------- control channel
    def _ensure_root_cert(self):
        if self.root_cert_path and os.path.isfile(self.root_cert_path):
            return self.root_cert_path
        raise FileNotFoundError('WINSANDBOX root cert missing; export the Dev Proxy root per sandbox start')

    def _client(self):
        if not self.qga:
            self.qga = QgaClient(os.path.join(self.paths["storage"], "qga.sock"))
        return self.qga

    def _push_guest_scripts(self):
        """The guest scripts that run are the host's: the copies in the golden image may be older."""
        if self._scripts_pushed:
            return
        for name in ("agent.ps1", "sbx.ps1", "pcview.ps1"):
            with open(os.path.join(HERE, "guest", name), "rb") as handle:
                self._client().write_file(rf"{GUEST_ROOT}\bin\{name}", handle.read())
        self._scripts_pushed = True

    def _secret_file(self, kind, payload):
        """What a guest script needs and nobody else should see (the account's password) travels as a file over the
        agent's file channel, never as command text. The directory is for SYSTEM and Administrators only, and the
        script removes the file before it does anything else."""
        path = rf"{GUEST_ROOT}\secrets\{kind}-{secrets.token_hex(8)}.json"
        self._client().write_file(path, json.dumps(payload).encode("utf-8"))
        return path

    def _bootstrap_persona(self, root_cert, secret):
        self._push_guest_scripts()
        guest_cert = rf"{GUEST_ROOT}\devproxy-root.pem"  # public material, readable for the sandbox user
        self.put(root_cert, guest_cert)
        secret_file = self._secret_file("account", {"user": secret["user"], "password": secret["password"]})
        cmd = ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", rf"{GUEST_ROOT}\bin\sbx.ps1",
               "-SecretFile", secret_file, "-ProxyUrl", self.proxy_url,
               "-RootCertFile", guest_cert, "-Role", self.role, "-Persona", self.name]
        code, out, err = self._powershell_file(cmd, 600, secret)
        if code != 0:
            raise RuntimeError(f"sandbox bootstrap failed: {out[-1000:]} {err[-1000:]}")
        try:
            signed_in = bool(json.loads(out.strip().splitlines()[-1]).get("signedIn"))
        except (ValueError, IndexError, AttributeError):
            signed_in = False
        return {"stdout": out, "stderr": err, "code": code, "signed_in": signed_in}

    def _signed_in(self, user):
        code, out, _ = self._client().powershell(
            "if (Get-Process explorer -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -like '*\\%s' }) { 'yes' } else { 'no' }" % user,
            timeout=60)
        return code == 0 and out.strip().endswith("yes")

    def _wait_console(self, timeout=90):
        """The PC console (pcview.ps1) shows only what is written after it started: wait for it before the first job."""
        deadline = time.time() + timeout
        while time.time() < deadline:
            code, out, _ = self._client().powershell(
                "if (Get-CimInstance Win32_Process -Filter \"Name='powershell.exe'\" | Where-Object { $_.CommandLine -like '*pcview.ps1*' }) { 'yes' } else { 'no' }",
                timeout=60)
            if code == 0 and out.strip().endswith("yes"):
                time.sleep(3)
                return True
            time.sleep(3)
        _log(f"{self.name}: the PC console did not start within {timeout}s (the jobs run all the same)")
        return False

    def _sign_in(self, user, timeout=900):
        """sbx.ps1 set up the automatic sign-in of the persona; it takes effect when Windows starts. Restart once and wait
        for the person's desktop, so the screen shows their session (and the PC console) instead of the sign-in screen."""
        started = time.time()
        client = self._client()
        client.shutdown("reboot")
        deadline = time.time() + timeout
        while time.time() < deadline and client.ping(timeout=3):  # still going down
            time.sleep(3)
        while time.time() < deadline:
            if client.ping(timeout=5) and self._signed_in(user):
                _log(f"{self.name}: {user} signed in after a restart ({time.time() - started:.0f}s)")
                return True
            time.sleep(5)
        raise RuntimeError(f"{self.name}: {user} was not signed in {timeout}s after the restart")

    def _powershell_file(self, args, timeout, secret):
        """A guest script as LocalSystem; what it printed comes back as text, without the account's password."""
        code, out, err = self._client().exec(POWERSHELL, args, timeout=timeout)
        out, err = out.decode("utf-8", "replace"), _clean_clixml(err.decode("utf-8", "replace"))
        return code, out.replace(secret["password"], "***"), err.replace(secret["password"], "***")

    def _bootstrapped(self):
        if not self.qga or not os.path.exists(self.qga.path):
            return False
        try:
            return self.qga.ping(timeout=5)
        except Exception:
            return False

    def run(self, command, user=None, timeout=600, shell="cmd", cwd=r"C:\Users\Public"):
        """One command line as the sandbox's Windows user (a one-shot scheduled task in the guest, see guest/agent.ps1).
        Returns exit_code, stdout, stderr; `agent_error` instead when the job could not run at all."""
        self._push_guest_scripts()
        secret = json.load(open(self.password_file))
        user = user or secret["user"]
        job_file = self._secret_file("job", {"id": f"{int(time.time() * 1000)}-{secrets.token_hex(4)}", "user": user,
                                             "password": secret["password"], "command": command, "shell": shell,
                                             "timeout": int(timeout), "cwd": cwd})
        args = ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", rf"{GUEST_ROOT}\bin\agent.ps1",
                "-JobFile", job_file]
        code, out, err = self._powershell_file(args, max(30, timeout + 120), secret)
        try:
            payload = json.loads(out.strip().splitlines()[-1]) if out.strip() else {}
        except Exception:
            payload = {"raw_stdout": out, "raw_stderr": err, "exit_code": code}
        if not payload:
            # No answer at all: the agent failed before the job ran. Say why instead of an empty result.
            payload = {"exit_code": code, "agent_error": err.strip()[-1500:] or "the agent printed nothing"}
        payload.setdefault("exit_code", code)
        payload.setdefault("stdout", payload.get("stdout", ""))
        payload.setdefault("stderr", payload.get("stderr", ""))
        payload["agent_stdout"] = out
        payload["agent_stderr"] = err
        return payload

    def put(self, local, remote):
        if not self.qga:
            self.qga = QgaClient(os.path.join(self.paths["storage"], "qga.sock"))
        with open(local, "rb") as handle:
            self.qga.write_stream(remote, handle)
        return remote

    def get(self, remote, local):
        if not self.qga:
            self.qga = QgaClient(os.path.join(self.paths["storage"], "qga.sock"))
        data = self.qga.read_file(remote)
        os.makedirs(os.path.dirname(local), exist_ok=True)
        with open(local, "wb") as handle:
            handle.write(data)
        return local

    def info(self):
        if self._info:
            return self._info
        info_path = os.path.join(self.paths["storage"], "C:\\ProgramData\\WinSandbox\\golden.json")
        return {"name": self.name, "info": info_path}


class WindowsSandboxManager:
    def build_golden(self, **kwargs):
        return golden.build(**kwargs)

    def create(self, name, persona=None, role="user", proxy_url="http://10.0.2.2:3128", root_cert_path=None):
        return WindowsSandbox(name, persona=persona, role=role, proxy_url=proxy_url, root_cert_path=root_cert_path).start()

    def list(self):
        if not os.path.isdir(ROOT):
            return []
        return [n for n in sorted(os.listdir(ROOT)) if os.path.isdir(os.path.join(ROOT, n))]


def _main():
    import argparse
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    sub.add_parser("golden")
    c = sub.add_parser("create")
    c.add_argument("name")
    c.add_argument("--user")
    c.add_argument("--role", default="user")
    c.add_argument("--proxy", default="http://10.0.2.2:3128")
    c.add_argument("--root-cert")
    e = sub.add_parser("exec")
    e.add_argument("name")
    e.add_argument("command")
    e.add_argument("--user")
    e.add_argument("--shell", default="cmd")
    g = sub.add_parser("put")
    g.add_argument("name")
    g.add_argument("local")
    g.add_argument("remote")
    r = sub.add_parser("get")
    r.add_argument("name")
    r.add_argument("remote")
    r.add_argument("local")
    for n in ("stop", "destroy", "status"):
        s = sub.add_parser(n)
        s.add_argument("name")
    args = p.parse_args()
    if args.cmd == "golden":
        print(json.dumps(golden.build(), indent=2))
        return
    sbox = WindowsSandbox(args.name, persona=getattr(args, "user", None) or args.name, role=getattr(args, "role", "user"), proxy_url=getattr(args, "proxy", "http://10.0.2.2:3128"), root_cert_path=getattr(args, "root_cert", None))
    if args.cmd == "create":
        print(json.dumps(sbox.start().status(), indent=2))
    elif args.cmd == "exec":
        result = sbox.run(args.command, user=args.user, shell=args.shell)
        print(json.dumps({k: v for k, v in result.items() if not k.startswith("agent_std")}, indent=2))
        # The command's exit code is this command's; a job that could not run at all is 125, never 0.
        code = result.get("exit_code")
        sys.exit(125 if "agent_error" in result or not isinstance(code, int) else code & 0xFF or (1 if code else 0))
    elif args.cmd == "put":
        print(sbox.put(args.local, args.remote))
    elif args.cmd == "get":
        print(sbox.get(args.remote, args.local))
    elif args.cmd == "stop":
        print(json.dumps({"stopped": sbox.stop()}, indent=2))
    elif args.cmd == "destroy":
        print(json.dumps({"destroyed": sbox.destroy()}, indent=2))
    elif args.cmd == "status":
        print(json.dumps(sbox.status(), indent=2))


if __name__ == "__main__":
    _main()
