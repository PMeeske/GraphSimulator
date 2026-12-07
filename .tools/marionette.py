#!/usr/bin/env python3
"""Minimal Marionette client (stdlib only) for driving Thunderbird/Firefox chrome code from tests.

Wire format: each message is `<length>:<json>`. The server greets with {"applicationType", "marionetteProtocol"};
commands are [0, id, name, params] and responses [1, id, error, result]. Start the app with `--marionette`
(and `--remote-allow-system-access` for chrome-context scripts); the port comes from the `marionette.port` pref.
"""
import json
import socket
import time


class MarionetteError(RuntimeError):
    pass


class Marionette:
    def __init__(self, port, timeout=90):
        deadline = time.time() + timeout
        while True:
            try:
                self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
                break
            except OSError:
                if time.time() > deadline:
                    raise
                time.sleep(0.5)
        self.sock.settimeout(300)
        self.hello = self._read()
        self.next_id = 0

    def _read(self):
        prefix = b""
        while not prefix.endswith(b":"):
            chunk = self.sock.recv(1)
            if not chunk:
                raise MarionetteError("connection closed")
            prefix += chunk
        size = int(prefix[:-1])
        data = b""
        while len(data) < size:
            chunk = self.sock.recv(size - len(data))
            if not chunk:
                raise MarionetteError("connection closed")
            data += chunk
        return json.loads(data)

    def command(self, name, params=None):
        self.next_id += 1
        payload = json.dumps([0, self.next_id, name, params or {}]).encode()
        self.sock.sendall(str(len(payload)).encode() + b":" + payload)
        while True:
            message = self._read()
            if message[0] == 1 and message[1] == self.next_id:
                if message[2]:
                    error = message[2]
                    raise MarionetteError(f"{name}: {error.get('error')}: {error.get('message')}\n{error.get('stacktrace', '')[:1500]}")
                return message[3]

    def start_session(self):
        result = self.command("WebDriver:NewSession", {"capabilities": {"alwaysMatch": {"timeouts": {"script": 120000}}}})
        self.command("Marionette:SetContext", {"value": "chrome"})
        return result

    def js(self, script, *args):
        """Runs `script` as a function body in chrome context; a returned Promise is awaited."""
        result = self.command("WebDriver:ExecuteScript", {"script": script, "args": list(args)})
        return result.get("value") if isinstance(result, dict) else result

    def wait(self, script, timeout=60, interval=0.5, *args):
        deadline = time.time() + timeout
        value = None
        while time.time() < deadline:
            value = self.js(script, *args)
            if value:
                return value
            time.sleep(interval)
        return value

    def close(self):
        try:
            self.command("WebDriver:DeleteSession")
        except (OSError, MarionetteError):
            pass
        self.sock.close()
