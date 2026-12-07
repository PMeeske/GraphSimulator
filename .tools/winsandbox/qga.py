"""QEMU Guest Agent client (stdlib only) over the virtio-serial UNIX socket that dockur exposes with QGA=/storage/qga.sock.

The socket lives in the sandbox's storage directory, which is bind-mounted from the host, so the host talks to the
agent directly: no network path into the VM exists or is needed. QEMU's chardev accepts one client at a time, so every
transaction holds an exclusive flock on <socket>.lock (several host processes may drive the same sandbox).

Primitives used by the sandbox layer: ping, exec (+status polling, captured stdout/stderr/exit code, runs as
LocalSystem), file read/write (chunked base64), set-user-password, shutdown/reboot, osinfo.
"""
import base64
import contextlib
import fcntl
import json
import os
import random
import socket
import time


class QgaError(RuntimeError):
    pass


class QgaClient:
    def __init__(self, sock_path, timeout=30, patience=180):
        self.path = sock_path
        self.timeout = timeout
        self.patience = patience

    # ------------------------------------------------------------------ transport
    @contextlib.contextmanager
    def session(self, timeout=None, patience=None):
        """One exclusive conversation with the agent. The handshake asks nothing of the guest, so it is repeated for up
        to `patience` seconds while the guest does not answer: a Windows guest under load (Defender, servicing after
        the first boot) leaves the agent silent for tens of seconds. A command is never repeated."""
        lock = open(self.path + ".lock", "a+")
        fcntl.flock(lock, fcntl.LOCK_EX)
        conn = None
        try:
            deadline = time.time() + (self.patience if patience is None else patience)
            while True:
                conn = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                conn.settimeout(min(timeout or self.timeout, 15))
                try:
                    conn.connect(self.path)
                    session = _Session(conn)
                    session.sync()
                    break
                except (OSError, QgaError):
                    conn.close()
                    conn = None
                    if time.time() >= deadline:
                        raise
                    time.sleep(1)
            conn.settimeout(timeout or self.timeout)
            yield session
        finally:
            if conn is not None:
                conn.close()
            fcntl.flock(lock, fcntl.LOCK_UN)
            lock.close()

    def call(self, command, arguments=None, timeout=None, patience=None):
        with self.session(timeout, patience) as s:
            return s.call(command, arguments)

    # ------------------------------------------------------------------ high level
    def ping(self, timeout=5):
        try:
            self.call("guest-ping", timeout=timeout, patience=0)
            return True
        except (OSError, QgaError, ValueError):
            return False

    def wait(self, seconds, interval=5):
        deadline = time.time() + seconds
        while time.time() < deadline:
            if os.path.exists(self.path) and self.ping():
                return True
            time.sleep(interval)
        return False

    def info(self):
        return {"osinfo": self.call("guest-get-osinfo"), "hostname": self.call("guest-get-host-name").get("host-name"),
                "agent": self.call("guest-info").get("version")}

    def exec_start(self, path, args=(), env=None, input_data=None, capture=True):
        arguments = {"path": path, "arg": list(args), "capture-output": capture}
        if env:
            arguments["env"] = [f"{k}={v}" for k, v in env.items()]
        if input_data is not None:
            arguments["input-data"] = base64.b64encode(input_data if isinstance(input_data, bytes) else input_data.encode()).decode()
        return self.call("guest-exec", arguments)["pid"]

    def exec_status(self, pid):
        return self.call("guest-exec-status", {"pid": pid})

    def exec(self, path, args=(), timeout=600, env=None, input_data=None, poll=0.5):
        """Run a program as LocalSystem; returns (exit_code, stdout bytes, stderr bytes). exit -9 on host-side timeout."""
        pid = self.exec_start(path, args, env, input_data)
        deadline = time.time() + timeout
        delay = 0.1
        while True:
            status = self.exec_status(pid)
            if status.get("exited"):
                out = base64.b64decode(status.get("out-data", "")) if status.get("out-data") else b""
                err = base64.b64decode(status.get("err-data", "")) if status.get("err-data") else b""
                code = status.get("exitcode")
                if code is None:
                    code = -status.get("signal", 1)
                return code, out, err
            if time.time() > deadline:
                return -9, b"", f"host-side timeout after {timeout}s (guest pid {pid} left running)".encode()
            time.sleep(delay)
            delay = min(poll, delay * 2)

    def powershell(self, script, timeout=600, env=None):
        """Run a PowerShell script text as LocalSystem (encoded, so no quoting issues). Returns (code, out str, err str)."""
        wrapped = ("$ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); "
                   "$ErrorActionPreference='Stop'\n" + script)
        encoded = base64.b64encode(wrapped.encode("utf-16-le")).decode()
        code, out, err = self.exec("C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe",
                                   ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
                                   timeout=timeout, env=env)
        return code, out.decode("utf-8", "replace"), _clean_clixml(err.decode("utf-8", "replace"))

    def write_file(self, path, data, chunk=1 << 20, mode="wb"):
        with self.session(timeout=120) as s:
            handle = s.call("guest-file-open", {"path": path, "mode": mode})
            try:
                for offset in range(0, len(data), chunk) if data else [0]:
                    part = data[offset:offset + chunk]
                    s.call("guest-file-write", {"handle": handle, "buf-b64": base64.b64encode(part).decode()})
            finally:
                s.call("guest-file-close", {"handle": handle})

    def write_stream(self, path, stream, chunk=4 << 20, progress=None):
        """Copy a host file object into the guest in chunks; returns bytes written."""
        total = 0
        with self.session(timeout=300) as s:
            handle = s.call("guest-file-open", {"path": path, "mode": "wb"})
            try:
                while True:
                    part = stream.read(chunk)
                    if not part:
                        break
                    s.call("guest-file-write", {"handle": handle, "buf-b64": base64.b64encode(part).decode()})
                    total += len(part)
                    if progress:
                        progress(total)
            finally:
                s.call("guest-file-close", {"handle": handle})
        return total

    def read_file(self, path, chunk=4 << 20, sink=None):
        """Read a guest file; returns bytes (or writes to sink and returns the byte count)."""
        parts, total = [], 0
        with self.session(timeout=300) as s:
            handle = s.call("guest-file-open", {"path": path, "mode": "rb"})
            try:
                while True:
                    result = s.call("guest-file-read", {"handle": handle, "count": chunk})
                    data = base64.b64decode(result.get("buf-b64", ""))
                    if data:
                        total += len(data)
                        if sink:
                            sink.write(data)
                        else:
                            parts.append(data)
                    if result.get("eof") or not data:
                        break
            finally:
                s.call("guest-file-close", {"handle": handle})
        return total if sink else b"".join(parts)

    def try_read(self, path):
        try:
            return self.read_file(path)
        except QgaError:
            return None

    def set_user_password(self, user, password):
        """guest-set-user-password: the password travels over the virtio-serial channel only (never a command line)."""
        self.call("guest-set-user-password", {"username": user, "password": base64.b64encode(password.encode()).decode(), "crypted": False})

    def shutdown(self, mode="powerdown"):
        """mode: powerdown | reboot. The agent does not answer this command, so a closed connection is success."""
        try:
            with self.session(timeout=10) as s:
                s.send({"execute": "guest-shutdown", "arguments": {"mode": mode}})
                time.sleep(1)
        except (OSError, QgaError):
            pass


class _Session:
    def __init__(self, conn):
        self.conn = conn
        self.buffer = b""

    def send(self, message):
        self.conn.sendall(json.dumps(message).encode() + b"\n")

    def _line(self):
        while b"\n" not in self.buffer:
            data = self.conn.recv(1 << 20)
            if not data:
                raise QgaError("guest agent closed the connection")
            self.buffer += data
        line, self.buffer = self.buffer.split(b"\n", 1)
        return line

    def sync(self):
        token = random.randint(1, 2 ** 31 - 1)
        self.conn.sendall(b"\xff")  # resets the agent's JSON parser after a half-written request from a dead client
        self.send({"execute": "guest-sync-delimited", "arguments": {"id": token}})
        while True:
            # The reply is preceded by 0xFF; skip anything stale before it.
            while b"\xff" not in self.buffer:
                data = self.conn.recv(1 << 16)
                if not data:
                    raise QgaError("guest agent closed the connection during sync")
                self.buffer += data
            self.buffer = self.buffer.split(b"\xff", 1)[1]
            line = self._line()
            try:
                reply = json.loads(line)
            except ValueError:
                continue
            if reply.get("return") == token:
                return

    def call(self, command, arguments=None):
        message = {"execute": command}
        if arguments is not None:
            message["arguments"] = arguments
        self.send(message)
        while True:
            line = self._line().strip()
            if not line:
                continue
            reply = json.loads(line)
            if "error" in reply:
                error = reply["error"]
                raise QgaError(f"{command}: {error.get('class')}: {error.get('desc')}")
            if "return" in reply:
                return reply["return"]


def _clean_clixml(text):
    """Windows PowerShell writes errors to stderr as CLIXML when not attached to a console; make them readable."""
    if not text.lstrip().startswith("#< CLIXML"):
        return text
    import re
    out = []
    for match in re.finditer(r'<S S="(?:Error|Warning)">(.*?)</S>', text, re.S):
        out.append(match.group(1).replace("_x000D__x000A_", "\n").replace("&lt;", "<").replace("&gt;", ">").replace("&amp;", "&")
                   .replace("&quot;", '"').replace("&apos;", "'"))
    return "".join(out) or text
